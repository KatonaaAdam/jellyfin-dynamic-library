using Jellyfin.Data.Enums;
using Jellyfin.Plugin.DynamicLibrary.Api;
using Jellyfin.Plugin.DynamicLibrary.Configuration;
using Jellyfin.Plugin.DynamicLibrary.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DynamicLibrary.Services;

/// <summary>
/// While an episode plays, gets the start and the index of the next one from the same release, so that it starts
/// without waiting for the torrent. Only runs once the current episode no longer needs the connection.
/// </summary>
public sealed class NextEpisodePreloader : IHostedService, IDisposable
{
    private readonly ISessionManager _sessionManager;
    private readonly ITranscodeManager _transcodeManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IAIOStreamsClient _streamsClient;
    private readonly DynamicItemCache _itemCache;
    private readonly StreamPreparationService _preparation;
    private readonly ILogger<NextEpisodePreloader> _logger;
    private readonly CancellationTokenSource _stopping = new();

    // The episode and release last handled, so each is tried once; progress is reported every few seconds
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _handled = new();

    public NextEpisodePreloader(
        ISessionManager sessionManager,
        ITranscodeManager transcodeManager,
        ILibraryManager libraryManager,
        IAIOStreamsClient streamsClient,
        DynamicItemCache itemCache,
        StreamPreparationService preparation,
        ILogger<NextEpisodePreloader> logger)
    {
        _sessionManager = sessionManager;
        _transcodeManager = transcodeManager;
        _libraryManager = libraryManager;
        _streamsClient = streamsClient;
        _itemCache = itemCache;
        _preparation = preparation;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackProgress += OnProgress;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackProgress -= OnProgress;
        _stopping.Cancel();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose() => _stopping.Dispose();

    private void OnProgress(object? sender, PlaybackProgressEventArgs e)
    {
        try
        {
            if (e.Item is not Episode episode
                || DynamicLibraryPlugin.Instance?.Configuration.StreamProvider != StreamProvider.AIOStreams
                || _preparation.GetRelease(episode.Id) is not { } release
                || !CurrentIsSafe(episode, e)
                || !_handled.TryAdd($"{episode.Id:N}/{release}", 0))
            {
                return;
            }

            _ = Task.Run(() => PreloadNextAsync(episode, release, _stopping.Token));
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[DynamicLibrary] Could not check whether to preload the next episode: {Error}", ex.Message);
        }
    }

    /// <summary>
    /// A conversion that has ended has read the whole episode. Without one, how far the player has read is unknown.
    /// </summary>
    private bool CurrentIsSafe(Episode episode, PlaybackProgressEventArgs e)
    {
        if (episode.RunTimeTicks is not > 0 || e.PlaybackPositionTicks is not { } position)
        {
            return false;
        }

        var played = (double)position / episode.RunTimeTicks.Value;
        var job = string.IsNullOrEmpty(e.PlaySessionId) ? null : _transcodeManager.GetTranscodingJob(e.PlaySessionId);
        return job == null ? played >= 0.8 : played >= 0.2 && job.HasExited;
    }

    private async Task PreloadNextAsync(Episode episode, string release, CancellationToken cancellationToken)
    {
        try
        {
            var next = Find(episode, episode.ParentIndexNumber, episode.IndexNumber + 1)
                ?? Find(episode, episode.ParentIndexNumber + 1, 1);
            var imdbId = _libraryManager.GetItemById(episode.SeriesId)?.GetProviderId(MetadataProvider.Imdb);
            if (next == null || string.IsNullOrEmpty(imdbId))
            {
                return;
            }

            var streams = await _streamsClient.GetEpisodeStreamsAsync(imdbId, next.ParentIndexNumber!.Value, next.IndexNumber!.Value, cancellationToken);
            var stream = streams?.Streams.FirstOrDefault(s => !string.IsNullOrEmpty(s.Url) && s.BehaviorHints?.BingeGroup == release);
            var container = StreamContainerHelper.DetectContainer(stream?.Url, stream?.BehaviorHints?.Filename);
            if (stream == null || container == "hls")
            {
                _logger.LogInformation("[DynamicLibrary] {Name} is not in the release being watched, not preloading it", next.Name);
                return;
            }

            var id = Guid.NewGuid().ToString("N");
            _itemCache.StoreAIOStreamsMapping(id, next.Id, stream.Url!, stream.BehaviorHints!.Filename, release);
            _logger.LogInformation("[DynamicLibrary] Preloading the start of {Name}", next.Name);
            var ready = await _preparation.PreloadAsync(next, new MediaSourceInfo { Id = id, Path = stream.Url, Container = container }, cancellationToken);
            _logger.LogInformation("[DynamicLibrary] Preloading {Name}: {Result}", next.Name, ready ? "ready to start" : "incomplete, it may start slowly");
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[DynamicLibrary] Could not preload the episode after {Name}: {Error}", episode.Name, ex.Message);
        }
    }

    private Episode? Find(Episode episode, int? season, int? number) =>
        season == null || number == null
            ? null
            : _libraryManager.GetItemList(new InternalItemsQuery
            {
                AncestorIds = new[] { episode.SeriesId },
                IncludeItemTypes = new[] { BaseItemKind.Episode },
                ParentIndexNumber = season,
                IndexNumber = number,
                Recursive = true,
                Limit = 1
            }).OfType<Episode>().FirstOrDefault();
}
