using System.Security.Claims;
using Jellyfin.Plugin.DynamicLibrary.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DynamicLibrary.Filters;

/// <summary>
/// Replaces addon stream URLs in PlaybackInfo answers with Jellyfin URLs (see <see cref="StreamProxyService"/>).
/// A result filter, so it also sees the answers the other filters return without running the action.
/// </summary>
public class StreamUrlFilter : IAsyncResultFilter
{
    private readonly StreamProxyService _proxy;
    private readonly StreamPreparationService _preparation;
    private readonly DynamicItemCache _itemCache;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<StreamUrlFilter> _logger;

    public StreamUrlFilter(
        StreamProxyService proxy,
        StreamPreparationService preparation,
        DynamicItemCache itemCache,
        ILibraryManager libraryManager,
        ILogger<StreamUrlFilter> logger)
    {
        _proxy = proxy;
        _preparation = preparation;
        _itemCache = itemCache;
        _libraryManager = libraryManager;
        _logger = logger;
    }

    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        if (context.Result is ObjectResult { Value: PlaybackInfoResponse { MediaSources.Count: > 0 } response })
        {
            var dynamicItem = IsDynamicItem(context);
            var apiKey = context.HttpContext.User.FindFirstValue("Jellyfin-Token");
            var proxied = 0;
            response.MediaSources = response.MediaSources
                .Select(s => ShouldProxy(s, dynamicItem) && ++proxied > 0 ? _proxy.WithProxyPath(s, context.HttpContext.Request, apiKey) : s)
                .ToArray();
            if (proxied > 0)
            {
                _logger.LogInformation(
                    "[DynamicLibrary] Stream proxy: {Count} source(s) handed out as {Host} URLs (login key: {HasKey})",
                    proxied,
                    context.HttpContext.Request.Host,
                    !string.IsNullOrEmpty(apiKey));
            }
        }

        await next();
    }

    private bool ShouldProxy(MediaSourceInfo source, bool dynamicItem)
    {
        var path = source.Path;
        if (source.Protocol != MediaProtocol.Http
            || string.IsNullOrEmpty(path)
            || !path.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/DynamicLibrary/", StringComparison.OrdinalIgnoreCase)
            // A playlist names its segments relative to itself, which a proxied copy would break
            || source.Container == "hls"
            || path.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return dynamicItem
            || _itemCache.GetAIOStreamsStreamUrl(source.Id) == path
            || _preparation.GetStreamUrl(source.Id) == path;
    }

    private bool IsDynamicItem(ResultExecutingContext context)
    {
        if (context.RouteData.Values.TryGetValue("itemId", out var value) is false
            || !Guid.TryParse(value?.ToString(), out var itemId))
        {
            return false;
        }

        if (_itemCache.HasItem(itemId))
        {
            return true;
        }

        var path = _libraryManager.GetItemById(itemId)?.Path;
        try
        {
            return path?.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) == true
                && File.Exists(path)
                && File.ReadAllText(path).TrimStart().StartsWith("dynamiclibrary://", StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException)
        {
            return false;
        }
    }
}
