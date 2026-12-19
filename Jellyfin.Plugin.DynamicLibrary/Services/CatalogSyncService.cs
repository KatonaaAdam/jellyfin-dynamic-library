using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.DynamicLibrary.Configuration;
using Jellyfin.Plugin.DynamicLibrary.Providers;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DynamicLibrary.Services;

/// <summary>
/// Copies the catalogs of the configured Stremio addon into the persistent library folder.
/// The .strm files come from <see cref="PersistenceService"/>; this class decides what to add,
/// update and remove, and writes .nfo files with the addon's own titles and posters.
/// </summary>
public class CatalogSyncService
{
    private const string StateFileName = ".catalog-sync.json";

    // New episodes are looked up at most this often per series
    private static readonly TimeSpan EpisodeRefreshInterval = TimeSpan.FromHours(20);

    // Files that may be deleted together with an entry: ours, plus artwork saved by Jellyfin
    private static readonly HashSet<string> RemovableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".strm", ".nfo", ".jpg", ".jpeg", ".png", ".webp", ".svg"
    };

    private readonly StremioCatalogProvider _provider;
    private readonly PersistenceService _persistence;
    private readonly DynamicItemCache _itemCache;
    private readonly ILogger<CatalogSyncService> _logger;

    public CatalogSyncService(
        StremioCatalogProvider provider,
        PersistenceService persistence,
        DynamicItemCache itemCache,
        ILogger<CatalogSyncService> logger)
    {
        _provider = provider;
        _persistence = persistence;
        _itemCache = itemCache;
        _logger = logger;
    }

    private enum Outcome
    {
        Unchanged,
        Added,
        Updated,
        Skipped
    }

    private static PluginConfiguration Config => DynamicLibraryPlugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>
    /// Runs one full sync. Throws when the addon cannot be read, so the task shows as failed
    /// in the dashboard; nothing is removed in that case.
    /// </summary>
    public async Task SyncAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var config = Config;
        if (!config.Enabled || !config.EnableCatalogSync || config.CatalogProvider != CatalogProvider.StremioAddon)
        {
            _logger.LogInformation("[CatalogSync] Catalog sync is turned off");
            return;
        }

        if (!_provider.IsConfigured)
        {
            throw new InvalidOperationException("Catalog sync is on, but no Stremio addon URL is set.");
        }

        var wanted = await ReadCatalogsAsync(cancellationToken);
        progress.Report(20);

        var root = Path.GetFullPath(config.PersistentLibraryPath);
        Directory.CreateDirectory(Path.Combine(root, "movies"));
        Directory.CreateDirectory(Path.Combine(root, "tv"));

        var statePath = Path.Combine(root, StateFileName);
        var state = await LoadStateAsync(statePath, cancellationToken);
        int added = 0, updated = 0, removed = 0, skipped = 0, failed = 0, done = 0;

        try
        {
            foreach (var (key, entry) in wanted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    switch (await SyncEntryAsync(key, entry, state, root, cancellationToken))
                    {
                        case Outcome.Added: added++; break;
                        case Outcome.Updated: updated++; break;
                        case Outcome.Skipped: skipped++; break;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed++;
                    _logger.LogError(ex, "[CatalogSync] Could not write {Name} ({Id})", entry.Item.Name, key);
                }

                progress.Report(20 + (75.0 * ++done / wanted.Count));
            }

            // An empty answer is far more likely an addon problem than a catalog that lost everything
            if (wanted.Count == 0)
            {
                _logger.LogWarning("[CatalogSync] The addon returned no items; existing entries are kept");
            }
            else
            {
                foreach (var key in state.Keys.Where(k => !wanted.ContainsKey(k)).ToList())
                {
                    try
                    {
                        if (RemoveEntry(state[key].Folder, root))
                        {
                            removed++;
                        }

                        state.Remove(key);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Stays in the state, so the next run tries again
                        failed++;
                        _logger.LogError(ex, "[CatalogSync] Could not remove {Folder}", state[key].Folder);
                    }
                }
            }
        }
        finally
        {
            // Also saved on cancellation, so folders already created stay known to the next run
            await SaveStateAsync(statePath, state);
        }

        _logger.LogInformation(
            "[CatalogSync] Done: {Total} titles in catalogs, {Added} added, {Updated} updated, {Removed} removed, {Skipped} skipped (unreleased or already in library), {Failed} failed",
            wanted.Count,
            added,
            updated,
            removed,
            skipped,
            failed);

        if (added + updated + removed > 0)
        {
            _persistence.TriggerLibraryScan();
        }

        progress.Report(100);
    }

    private async Task<Dictionary<string, WantedEntry>> ReadCatalogsAsync(CancellationToken cancellationToken)
    {
        var manifest = await _provider.GetManifestAsync(cancellationToken);
        var catalogs = manifest.Catalogs
            .Where(c => c.Type is "movie" or "series" && c.IsBrowsable)
            .ToList();
        _logger.LogInformation("[CatalogSync] {Addon} {Version}: {Count} catalogs to read", manifest.Name, manifest.Version, catalogs.Count);

        var wanted = new Dictionary<string, WantedEntry>(StringComparer.Ordinal);
        foreach (var catalog in catalogs)
        {
            var label = string.IsNullOrWhiteSpace(catalog.Name) ? catalog.Id : catalog.Name;
            var items = await _provider.BrowseCatalogAsync(catalog, cancellationToken);
            var withoutId = 0;
            foreach (var item in items)
            {
                if (item.ImdbId is not { Length: > 2 } imdbId || !imdbId.Skip(2).All(char.IsAsciiDigit))
                {
                    withoutId++;
                    continue;
                }

                var key = $"{catalog.Type}:{imdbId}";
                if (!wanted.TryGetValue(key, out var entry))
                {
                    wanted[key] = entry = new WantedEntry(item);
                }

                entry.Tags.Add(label);
            }

            _logger.LogInformation("[CatalogSync] Catalog {Name} ({Type}): {Count} items", label, catalog.Type, items.Count);
            if (withoutId > 0)
            {
                _logger.LogWarning("[CatalogSync] Catalog {Name}: {Count} items have no IMDb ID and are left out", label, withoutId);
            }
        }

        return wanted;
    }

    private async Task<Outcome> SyncEntryAsync(
        string key,
        WantedEntry entry,
        Dictionary<string, SyncedEntry> state,
        string root,
        CancellationToken cancellationToken)
    {
        var item = entry.Item;
        var imdbId = item.ImdbId!;
        var isMovie = item.Type == CatalogContentType.Movie;
        var known = state.TryGetValue(key, out var synced) && Directory.Exists(Path.Combine(root, synced.Folder));
        var result = known ? Outcome.Unchanged : Outcome.Added;

        if (!known)
        {
            if (_persistence.ItemExistsInLibrary("Imdb", imdbId))
            {
                return Outcome.Skipped;
            }

            // Name and year are stored so the folder stays the same if the addon renames the title
            synced = new SyncedEntry { Name = item.Name, Year = item.Year };
        }

        var dto = new BaseItemDto
        {
            Id = StableGuid("catalogsync:" + key),
            Type = isMovie ? BaseItemKind.Movie : BaseItemKind.Series,
            Name = synced!.Name,
            ProductionYear = synced.Year,
            PremiereDate = item.Year is > 0 and < 9999
                ? new DateTime(item.Year.Value, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                : DateTime.UnixEpoch,
            ProviderIds = new Dictionary<string, string> { ["Imdb"] = imdbId }
        };

        if (isMovie)
        {
            if (!known)
            {
                var folder = await _persistence.PersistMovieAsync(dto, cancellationToken);
                if (folder == null)
                {
                    return Outcome.Skipped;
                }

                synced.Folder = Path.GetRelativePath(root, folder);
            }
        }
        else
        {
            // A series without known episodes is still listed, so the folder is always created
            var folder = _persistence.GetSeriesFolderPath(dto);
            Directory.CreateDirectory(folder);
            synced.Folder = Path.GetRelativePath(root, folder);

            if (DateTime.UtcNow - synced.EpisodesChecked > EpisodeRefreshInterval
                && await SyncEpisodesAsync(dto, imdbId, synced, cancellationToken)
                && known)
            {
                result = Outcome.Updated;
            }
        }

        state[key] = synced;

        if (await WriteNfoAsync(entry, synced, root, cancellationToken) && known)
        {
            result = Outcome.Updated;
        }

        return result;
    }

    /// <returns>True if episodes were added.</returns>
    private async Task<bool> SyncEpisodesAsync(BaseItemDto series, string imdbId, SyncedEntry synced, CancellationToken cancellationToken)
    {
        var details = await _provider.GetSeriesDetailsAsync(imdbId, cancellationToken);
        if (details == null)
        {
            return false;
        }

        var episodes = details.Episodes.Select(e => new BaseItemDto
        {
            Id = StableGuid($"{series.Id}:{e.SeasonNumber}:{e.EpisodeNumber}"),
            Type = BaseItemKind.Episode,
            SeriesId = series.Id,
            Name = e.Name,
            ParentIndexNumber = e.SeasonNumber,
            IndexNumber = e.EpisodeNumber,
            PremiereDate = e.AirDate
        }).ToList();
        _itemCache.StoreEpisodesForSeries(series.Id, episodes);

        var added = await _persistence.UpdateSeriesAsync(series, cancellationToken);
        synced.EpisodesChecked = DateTime.UtcNow;
        return added > 0;
    }

    /// <summary>
    /// Writes the addon's own data as .nfo. Fields the addon does not supply are left out, so
    /// Jellyfin's metadata providers fill them in the library's language.
    /// </summary>
    /// <returns>True if the file was created or changed.</returns>
    private static async Task<bool> WriteNfoAsync(WantedEntry entry, SyncedEntry synced, string root, CancellationToken cancellationToken)
    {
        var item = entry.Item;
        var isMovie = item.Type == CatalogContentType.Movie;
        var xml = new XElement(isMovie ? "movie" : "tvshow");

        void Add(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                xml.Add(new XElement(name, new string(value.Where(XmlConvert.IsXmlChar).ToArray())));
            }
        }

        Add("title", item.Name);
        Add("plot", item.Overview);
        Add("year", item.Year?.ToString(CultureInfo.InvariantCulture));
        Add("rating", item.Rating?.ToString(CultureInfo.InvariantCulture));
        foreach (var genre in item.Genres)
        {
            Add("genre", genre);
        }

        foreach (var tag in entry.Tags)
        {
            Add("tag", tag);
        }

        xml.Add(new XElement("uniqueid", new XAttribute("type", "imdb"), new XAttribute("default", "true"), item.ImdbId));
        if (IsHttpUrl(item.PosterUrl))
        {
            xml.Add(new XElement("thumb", new XAttribute("aspect", "poster"), item.PosterUrl));
        }

        if (IsHttpUrl(item.BackdropUrl))
        {
            xml.Add(new XElement("fanart", new XElement("thumb", item.BackdropUrl)));
        }

        var path = Path.Combine(root, synced.Folder, isMovie ? "movie.nfo" : "tvshow.nfo");
        var content = "<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>\n" + xml;

        // Compared by hash instead of file content: Jellyfin rewrites the file if its NFO saver is on
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        if (synced.NfoHash == hash && File.Exists(path))
        {
            return false;
        }

        await File.WriteAllTextAsync(path, content, cancellationToken);
        synced.NfoHash = hash;
        return true;
    }

    private static bool IsHttpUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    private static Guid StableGuid(string value) => new(MD5.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>
    /// Deletes a synced folder, unless it holds files that neither this plugin nor Jellyfin put there.
    /// </summary>
    private bool RemoveEntry(string relativeFolder, string root)
    {
        // Only "movies/x" and "tv/x" are ever deleted, whatever the state file says
        var folder = Path.GetFullPath(Path.Combine(root, relativeFolder));
        var parent = Path.GetDirectoryName(folder);
        if ((parent != Path.Combine(root, "movies") && parent != Path.Combine(root, "tv")) || !Directory.Exists(folder))
        {
            return false;
        }

        if (Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Any(f => !RemovableExtensions.Contains(Path.GetExtension(f))))
        {
            _logger.LogWarning("[CatalogSync] Left the catalog but kept, because it contains other files: {Folder}", folder);
            return false;
        }

        Directory.Delete(folder, recursive: true);
        return true;
    }

    private static async Task<Dictionary<string, SyncedEntry>> LoadStateAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return new Dictionary<string, SyncedEntry>();
        }

        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<Dictionary<string, SyncedEntry>>(stream, cancellationToken: cancellationToken)
            ?? new Dictionary<string, SyncedEntry>();
    }

    private static async Task SaveStateAsync(string path, Dictionary<string, SyncedEntry> state)
    {
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(state));
        File.Move(temp, path, overwrite: true);
    }

    private sealed record WantedEntry(CatalogItem Item)
    {
        /// <summary>
        /// Gets the names of the catalogs the title is in. They become Jellyfin tags.
        /// </summary>
        public SortedSet<string> Tags { get; } = new(StringComparer.Ordinal);
    }

    private sealed class SyncedEntry
    {
        public string Folder { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public int? Year { get; set; }

        public string? NfoHash { get; set; }

        public DateTime EpisodesChecked { get; set; }
    }
}
