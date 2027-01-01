using System.Security.Claims;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.MediaEncoding.Keyframes;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DynamicLibrary.Services;

/// <summary>
/// Reads the real codecs of an addon stream before playback and lets Jellyfin's own rules decide
/// whether the client can play it directly or needs (part of) it converted.
/// </summary>
public class StreamPreparationService
{
    private const string CachePrefix = "prepared_stream:";

    // Must outlast a paused film: Jellyfin looks the source up again when it restarts a conversion
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(12);
    // A torrent nobody has watched lately can take minutes to deliver its first megabyte
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMinutes(3);

    // Clients give up on PlaybackInfo after about 30 s (the Android TV app does), so answer well before
    // The index is at the end of the file, which a slow torrent may not deliver soon; playback works without it
    private static readonly TimeSpan KeyframeTimeout = TimeSpan.FromSeconds(12);

    private static readonly TimeSpan ClientWait = TimeSpan.FromSeconds(20);

    // Running probes by source id: a retry joins the probe instead of starting over
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<PreparedStream?>> _probes = new();

    private readonly IMediaEncoder _mediaEncoder;
    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IServerApplicationHost _appHost;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly ILogger<StreamPreparationService> _logger;

    public StreamPreparationService(
        IMediaEncoder mediaEncoder,
        IUserManager userManager,
        ILibraryManager libraryManager,
        IServerApplicationHost appHost,
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        ILogger<StreamPreparationService> logger)
    {
        _mediaEncoder = mediaEncoder;
        _userManager = userManager;
        _libraryManager = libraryManager;
        _appHost = appHost;
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>
    /// Narrows the response to the first source and replaces its guessed codecs with the real ones.
    /// Returns the response unchanged when the stream cannot be probed.
    /// </summary>
    public async Task<PlaybackInfoResponse> PrepareAsync(ActionExecutingContext context, BaseItem? item, PlaybackInfoResponse response)
    {
        var source = response.MediaSources?.FirstOrDefault();
        if (item == null || source == null || string.IsNullOrEmpty(source.Path) || source.Container == "hls")
        {
            return response;
        }

        // While a probe runs the cache only holds the stream URL (for the redirect endpoint), no codecs
        var firstUse = !_cache.TryGetValue<PreparedStream>(CachePrefix + source.Id, out var stream)
            || stream == null || stream.MediaStreams.Count == 0;
        if (firstUse)
        {
            // Not tied to the request: when the client gives up, the probe goes on and the retry uses it
            var probe = _probes.GetOrAdd(source.Id, _ => ProbeAsync(item, source));
            try
            {
                await Task.WhenAny(probe, Task.Delay(ClientWait, context.HttpContext.RequestAborted));
            }
            catch (OperationCanceledException)
            {
                // The client left; the probe carries on
            }

            if (!probe.IsCompleted)
            {
                _logger.LogInformation(
                    "[DynamicLibrary] {Name}: the source is still starting, playing it unchecked while its codecs are read",
                    item.Name);
                return response;
            }

            stream = await probe;

            // In case the probe finished before it was registered
            _probes.TryRemove(new KeyValuePair<string, Task<PreparedStream?>>(source.Id, probe));
        }

        if (stream == null)
        {
            return response;
        }

        // Kept under the same key for GetSources and the redirect endpoint
        _cache.Set(CachePrefix + source.Id, stream, CacheDuration);
        var ids = _cache.GetOrCreate(CachePrefix + item.Id.ToString("N"), e =>
        {
            e.SlidingExpiration = CacheDuration;
            return new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();
        })!;
        ids[source.Id] = 0;

        // Jellyfin builds the seek bar and progress from the library item's runtime
        if (stream.RunTimeTicks > 0 && item.RunTimeTicks != stream.RunTimeTicks)
        {
            item.RunTimeTicks = stream.RunTimeTicks;
            await _libraryManager.UpdateItemAsync(item, item.GetParent(), ItemUpdateType.MetadataEdit, context.HttpContext.RequestAborted);
        }

        source.Container = stream.Container;
        source.RunTimeTicks = stream.RunTimeTicks ?? source.RunTimeTicks;
        source.Bitrate = stream.Bitrate ?? source.Bitrate;

        // Embedded subtitles are left out: extracting them would mean downloading the whole file first
        var nextIndex = stream.MediaStreams.Max(s => s.Index) + 1;
        var external = source.MediaStreams.Where(s => s.Type == MediaStreamType.Subtitle).ToList();
        var video = stream.MediaStreams.FirstOrDefault(s => s.Type == MediaStreamType.Video);
        var fps = video?.RealFrameRate ?? video?.AverageFrameRate;
        foreach (var subtitle in external)
        {
            subtitle.Index = nextIndex++;
            if (fps > 0 && subtitle.DeliveryUrl?.StartsWith("/DynamicLibrary/Subtitles/", StringComparison.Ordinal) == true)
            {
                // Lets the subtitle endpoint match the timing to this video
                subtitle.DeliveryUrl += FormattableString.Invariant($"?fps={fps}");
                if (stream.RunTimeTicks > 0)
                {
                    subtitle.DeliveryUrl += FormattableString.Invariant($"&length={stream.RunTimeTicks.Value / TimeSpan.TicksPerSecond}");
                }
            }
        }

        source.MediaStreams = stream.MediaStreams.Where(s => s.Type != MediaStreamType.Subtitle).Concat(external).ToList();
        source.DefaultAudioStreamIndex = source.GetDefaultAudioStream(null)?.Index;

        Decide(context, item, source, response.PlaySessionId ??= Guid.NewGuid().ToString("N"), firstUse);
        response.MediaSources = new[] { source };
        return response;
    }

    /// <summary>
    /// Gets the prepared sources of an item in the form ffmpeg should read them.
    /// </summary>
    public IEnumerable<MediaSourceInfo> GetSources(BaseItem item)
    {
        if (!_cache.TryGetValue<System.Collections.Concurrent.ConcurrentDictionary<string, byte>>(CachePrefix + item.Id.ToString("N"), out var ids) || ids == null)
        {
            yield break;
        }

        foreach (var id in ids.Keys)
        {
            if (_cache.TryGetValue<PreparedStream>(CachePrefix + id, out var stream) && stream != null)
            {
                yield return new MediaSourceInfo
                {
                    Id = id,
                    Name = item.Name,
                    // The addon URL holds the user's key and Jellyfin logs ffmpeg's input, so ffmpeg gets a redirect
                    // Jellyfin only asks for the keyframes of files named .mkv
                    Path = LocalUrl(id) + (stream.HasKeyframes ? ".mkv" : string.Empty),
                    Protocol = MediaProtocol.Http,
                    Container = stream.Container,
                    IsRemote = true,
                    SupportsDirectPlay = true,
                    SupportsDirectStream = true,
                    SupportsTranscoding = true,
                    SupportsProbing = false,
                    RunTimeTicks = stream.RunTimeTicks,
                    Bitrate = stream.Bitrate,
                    // Complete and in file order: ffmpeg's stream numbers are derived from the position in this list
                    MediaStreams = stream.MediaStreams
                };
            }
        }
    }

    /// <summary>
    /// Gets the addon URL behind a prepared source, or null when it is unknown.
    /// </summary>
    public string? GetStreamUrl(string mediaSourceId) =>
        _cache.TryGetValue<PreparedStream>(CachePrefix + mediaSourceId, out var stream) ? stream?.Url : null;

    private string LocalUrl(string id) =>
        $"{_appHost.GetApiUrlForLocalAccess(allowHttps: false).TrimEnd('/')}/DynamicLibrary/Source/{id}";

    private async Task<PreparedStream?> ProbeAsync(BaseItem item, MediaSourceInfo source)
    {
        var key = CachePrefix + source.Id;

        // Stored before probing, because ffprobe also goes through the redirect endpoint
        _cache.Set(key, new PreparedStream { Url = source.Path }, ProbeTimeout + ProbeTimeout);
        using var timeout = new CancellationTokenSource(ProbeTimeout);
        try
        {
            var info = await _mediaEncoder.GetMediaInfo(
                new MediaInfoRequest
                {
                    MediaType = DlnaProfileType.Video,
                    MediaSource = new MediaSourceInfo { Path = LocalUrl(source.Id), Protocol = MediaProtocol.Http, IsRemote = true }
                },
                timeout.Token);
            if (info.MediaStreams == null || info.MediaStreams.All(s => s.Type != MediaStreamType.Video))
            {
                throw new InvalidDataException("no video stream found");
            }

            _logger.LogInformation(
                "[DynamicLibrary] {Name}: {Container}, {Codecs}",
                item.Name,
                info.Container,
                string.Join(", ", info.MediaStreams.Where(s => s.Type is MediaStreamType.Video or MediaStreamType.Audio).Select(s => $"{s.Index}:{s.Codec}/{s.Language}")));
            var stream = new PreparedStream
            {
                Url = source.Path,
                Container = info.Container ?? source.Container,
                RunTimeTicks = info.RunTimeTicks,
                Bitrate = info.Bitrate,
                MediaStreams = info.MediaStreams,
                HasKeyframes = await ReadKeyframesAsync(item, source, info, timeout.Token)
            };

            // Cached here too, so a retry finds it when the client that started the probe has left
            _cache.Set(key, stream, CacheDuration);
            return stream;
        }
        catch (Exception ex)
        {
            _cache.Remove(key);
            _logger.LogWarning("[DynamicLibrary] Could not read the codecs of {Name}, playing it unchecked: {Error}", item.Name, ex.Message);
            return null;
        }
        finally
        {
            _probes.TryRemove(source.Id, out _);
        }
    }

    /// <summary>
    /// Reads the keyframes of an MKV stream for Jellyfin's playlists. Returns whether they are known.
    /// </summary>
    private async Task<bool> ReadKeyframesAsync(BaseItem item, MediaSourceInfo source, MediaInfo info, CancellationToken cancellationToken)
    {
        if (info.Container?.Contains("mkv", StringComparison.OrdinalIgnoreCase) != true || info.RunTimeTicks is not > 0)
        {
            return false;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(KeyframeTimeout);
        try
        {
            var keyframes = await MatroskaCueReader.ReadAsync(
                _httpClientFactory.CreateClient(StreamProxyService.HttpClientName),
                StreamProxyService.ForServer(source.Path),
                timeout.Token);
            _logger.LogInformation("[DynamicLibrary] {Name}: {Count} keyframes in the index", item.Name, keyframes.Count);
            if (keyframes.Count == 0)
            {
                return false;
            }

            // Kept longer than the prepared stream, whose lifetime restarts at every playback
            var data = new KeyframeData(Math.Max(info.RunTimeTicks.Value, keyframes[^1]), keyframes);
            StreamKeyframeRepository.Store(_cache, source.Id, data, TimeSpan.FromDays(7));
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "[DynamicLibrary] Could not read the keyframes of {Name}, subtitles may be off after resuming: {Error}",
                item.Name,
                ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Same steps as Jellyfin's MediaInfoHelper.SetDeviceSpecificData, which plugins cannot call.
    /// </summary>
    private void Decide(ActionExecutingContext context, BaseItem item, MediaSourceInfo source, string playSessionId, bool firstUse)
    {
        context.ActionArguments.TryGetValue("playbackInfoDto", out var dto);
        T? Request<T>(string name) => dto?.GetType().GetProperty(name)?.GetValue(dto) is T value ? value : default;

        var claims = context.HttpContext.User;
        if (Request<DeviceProfile>("DeviceProfile") is not { } profile
            || !Guid.TryParse(claims.FindFirstValue("Jellyfin-UserId"), out var userId)
            || _userManager.GetUserById(userId) is not { } user)
        {
            return;
        }

        var canConvert = Request<bool?>("EnableTranscoding") != false
            && (user.HasPermission(PermissionKind.EnableAudioPlaybackTranscoding)
                || user.HasPermission(PermissionKind.EnableVideoPlaybackTranscoding)
                || user.HasPermission(PermissionKind.EnablePlaybackRemuxing));
        source.SupportsDirectPlay = Request<bool?>("EnableDirectPlay") != false;
        source.SupportsTranscoding = canConvert;

        // The details page only knows a placeholder audio track, so its choice is ignored on first use
        var audioIndex = firstUse ? null : Request<int?>("AudioStreamIndex");
        if (source.MediaStreams.All(s => s.Type != MediaStreamType.Audio || s.Index != audioIndex))
        {
            audioIndex = source.DefaultAudioStreamIndex;
        }

        var info = new StreamBuilder(_mediaEncoder, _logger).GetOptimalVideoStream(new MediaOptions
        {
            MediaSources = new[] { source },
            MediaSourceId = source.Id,
            ItemId = item.Id,
            Context = EncodingContext.Streaming,
            DeviceId = claims.FindFirstValue("Jellyfin-DeviceId"),
            Profile = profile,
            MaxBitrate = Request<int?>("MaxStreamingBitrate"),
            MaxAudioChannels = Request<int?>("MaxAudioChannels"),
            AudioStreamIndex = audioIndex,
            SubtitleStreamIndex = -1,
            AllowAudioStreamCopy = Request<bool?>("AllowAudioStreamCopy") ?? true,
            AllowVideoStreamCopy = Request<bool?>("AllowVideoStreamCopy") ?? true,
            EnableDirectStream = false
        });
        if (info == null)
        {
            return;
        }

        source.SupportsDirectPlay = info.PlayMethod == PlayMethod.DirectPlay;
        source.SupportsDirectStream = false;
        source.DefaultAudioStreamIndex = info.AudioStreamIndex ?? audioIndex;
        if (!source.SupportsDirectPlay && canConvert)
        {
            info.PlayMethod = PlayMethod.Transcode;
            info.PlaySessionId = playSessionId;
            info.StartPositionTicks = Request<long?>("StartTimeTicks") ?? 0;
            source.TranscodingUrl = info.ToUrl(null, claims.FindFirstValue("Jellyfin-Token"), null);
            source.TranscodingContainer = info.Container;
            source.TranscodingSubProtocol = info.SubProtocol;
        }

        _logger.LogInformation("[DynamicLibrary] {Name}: {Method} ({Reasons})", item.Name, info.PlayMethod, info.TranscodeReasons);
    }

    private sealed class PreparedStream
    {
        public string Url { get; init; } = string.Empty;

        public string? Container { get; init; }

        public long? RunTimeTicks { get; init; }

        public int? Bitrate { get; init; }

        public IReadOnlyList<MediaStream> MediaStreams { get; init; } = Array.Empty<MediaStream>();

        public bool HasKeyframes { get; init; }
    }
}
