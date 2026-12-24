using Jellyfin.MediaEncoding.Keyframes;
using MediaBrowser.Controller.Persistence;
using Microsoft.Extensions.Caching.Memory;

namespace Jellyfin.Plugin.DynamicLibrary.Services;

/// <summary>
/// Adds the keyframes of prepared streams to Jellyfin's own keyframe store. When Jellyfin copies the video, segments can
/// only start at keyframes. Without knowing them it announces equal lengths, and resuming a film then starts seconds
/// before the announced time, which shifts the player's clock and so the subtitles.
/// </summary>
public class StreamKeyframeRepository : IKeyframeRepository
{
    private const string CachePrefix = "stream_keyframes:";

    private readonly IKeyframeRepository _inner;
    private readonly IMemoryCache _cache;

    public StreamKeyframeRepository(IKeyframeRepository inner, IMemoryCache cache)
    {
        _inner = inner;
        _cache = cache;
    }

    /// <summary>
    /// Stores the keyframes of a stream until it is no longer prepared.
    /// </summary>
    public static void Store(IMemoryCache cache, string mediaSourceId, KeyframeData keyframes, TimeSpan duration)
    {
        if (Guid.TryParse(mediaSourceId, out var id))
        {
            cache.Set(CachePrefix + id, keyframes, duration);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<KeyframeData> GetKeyframeData(Guid itemId) =>
        _cache.TryGetValue<KeyframeData>(CachePrefix + itemId, out var keyframes) && keyframes != null
            ? new[] { keyframes }
            : _inner.GetKeyframeData(itemId);

    /// <inheritdoc />
    public Task SaveKeyframeDataAsync(Guid itemId, KeyframeData data, CancellationToken cancellationToken) =>
        _inner.SaveKeyframeDataAsync(itemId, data, cancellationToken);

    /// <inheritdoc />
    public Task DeleteKeyframeDataAsync(Guid itemId, CancellationToken cancellationToken) =>
        _inner.DeleteKeyframeDataAsync(itemId, cancellationToken);
}
