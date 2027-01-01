using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.DynamicLibrary.Configuration;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DynamicLibrary.Services;

/// <summary>
/// Gets the subtitles that were released together with the video from the stremhu-subtitles helper. They are
/// timed for exactly this file, unlike those found by title on OpenSubtitles.
/// </summary>
public partial class TorrentSubtitleService
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(3);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<TorrentSubtitleService> _logger;

    public TorrentSubtitleService(IHttpClientFactory httpClientFactory, ILogger<TorrentSubtitleService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    private static PluginConfiguration Config => DynamicLibraryPlugin.Instance?.Configuration ?? new PluginConfiguration();

    [GeneratedRegex("^t[0-9a-f]{16}$")]
    private static partial Regex CodeRegex();

    /// <summary>
    /// Gets the subtitle streams for a source in the configured languages; empty when there are none or the helper
    /// does not run. Waits up to the given time for a subtitle that is still being downloaded.
    /// </summary>
    public async Task<List<MediaStream>> GetStreamsAsync(Guid itemId, string itemName, string streamUrl, TimeSpan wait, CancellationToken cancellationToken)
    {
        var streams = new List<MediaStream>();
        if (string.IsNullOrWhiteSpace(Config.TorrentSubtitlesUrl) || !Uri.TryCreate(streamUrl, UriKind.Absolute, out var url))
        {
            return streams;
        }

        try
        {
            var address = $"{Config.TorrentSubtitlesUrl.Trim().TrimEnd('/')}/subtitles/{url.Segments[^1].Trim('/')}";
            var waited = System.Diagnostics.Stopwatch.StartNew();
            var answer = await AskAsync(address, cancellationToken);
            while (answer is { Pending: true, Subtitles.Count: 0 } && waited.Elapsed < wait)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                answer = await AskAsync(address, cancellationToken);
            }

            var languages = (Config.SubtitleLanguages ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(SubtitleConverter.NormalizeLanguageCode)
                .ToList();
            foreach (var subtitle in (answer?.Subtitles ?? new()).Where(s => s.Language != null && s.Vtt != null && languages.Contains(s.Language))
                .OrderBy(s => languages.IndexOf(s.Language!)))
            {
                var code = "t" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(subtitle.Vtt!)))[..16].ToLowerInvariant();
                var path = GetPath(itemId, code);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, subtitle.Vtt, cancellationToken);

                var number = streams.Count(s => s.Language == subtitle.Language) + 1;
                streams.Add(new MediaStream
                {
                    Type = MediaStreamType.Subtitle,
                    Codec = "webvtt",
                    Language = subtitle.Language,
                    Title = $"{LanguageName(subtitle.Language!)} ({(subtitle.Source == "ncore" ? "nCore" : subtitle.Source)})" + (number > 1 ? $" {number}" : string.Empty),
                    IsExternal = true,
                    SupportsExternalStream = true,
                    DeliveryMethod = SubtitleDeliveryMethod.External,
                    DeliveryUrl = $"/DynamicLibrary/Subtitles/{itemId}/{code}.vtt"
                });
            }

            _logger.LogInformation(
                "[DynamicLibrary] {Name}: {Count} subtitle(s) from the torrent{Pending}",
                itemName,
                streams.Count,
                answer?.Pending == true ? ", another has not been downloaded yet" : string.Empty);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Without the helper the OpenSubtitles ones are still there
            _logger.LogInformation("[DynamicLibrary] {Name}: no subtitles from the torrent: {Error}", itemName, ex.Message);
        }
        catch (OperationCanceledException)
        {
            // The client left
        }

        return streams;
    }

    /// <summary>
    /// Gets the content of a subtitle handed out by <see cref="GetStreamsAsync"/>, or null when the code is not one of those.
    /// </summary>
    public static async Task<string?> ReadAsync(Guid itemId, string code, CancellationToken cancellationToken)
    {
        if (!CodeRegex().IsMatch(code))
        {
            return null;
        }

        var path = GetPath(itemId, code);
        return File.Exists(path) ? await File.ReadAllTextAsync(path, cancellationToken) : null;
    }

    private static string GetPath(Guid itemId, string code) =>
        Path.Combine(string.IsNullOrEmpty(Config.SubtitleCachePath) ? "/tmp/jellyfin-dynamiclibrary-subtitles" : Config.SubtitleCachePath, $"{itemId}_{code}.vtt");

    private static string LanguageName(string code)
    {
        var culture = CultureInfo.GetCultureInfo(code);
        return culture.TextInfo.ToTitleCase(culture.NativeName);
    }

    private async Task<Answer?> AskAsync(string address, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        return await _httpClientFactory.CreateClient().GetFromJsonAsync<Answer>(address, timeout.Token);
    }

    private sealed class Answer
    {
        [JsonPropertyName("subtitles")]
        public List<Subtitle> Subtitles { get; set; } = new();

        [JsonPropertyName("pending")]
        public bool Pending { get; set; }
    }

    private sealed class Subtitle
    {
        [JsonPropertyName("language")]
        public string? Language { get; set; }

        [JsonPropertyName("source")]
        public string? Source { get; set; }

        [JsonPropertyName("vtt")]
        public string? Vtt { get; set; }
    }
}
