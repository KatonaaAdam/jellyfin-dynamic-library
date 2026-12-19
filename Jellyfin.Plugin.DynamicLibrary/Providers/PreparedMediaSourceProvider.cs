using Jellyfin.Plugin.DynamicLibrary.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;

namespace Jellyfin.Plugin.DynamicLibrary.Providers;

/// <summary>
/// Makes streams prepared for playback known to Jellyfin's converter. Jellyfin finds this class by its interface.
/// </summary>
public class PreparedMediaSourceProvider : IMediaSourceProvider
{
    private readonly StreamPreparationService _preparation;

    public PreparedMediaSourceProvider(StreamPreparationService preparation)
    {
        _preparation = preparation;
    }

    public Task<IEnumerable<MediaSourceInfo>> GetMediaSources(BaseItem item, CancellationToken cancellationToken)
        => Task.FromResult<IEnumerable<MediaSourceInfo>>(_preparation.GetSources(item).ToList());

    public Task<ILiveStream> OpenMediaSource(string openToken, List<ILiveStream> currentLiveStreams, CancellationToken cancellationToken)
        => throw new NotSupportedException();
}
