using Jellyfin.Plugin.DynamicLibrary.Api;
using Jellyfin.Plugin.DynamicLibrary.Filters;
using Jellyfin.Plugin.DynamicLibrary.Providers;
using Jellyfin.Plugin.DynamicLibrary.ScheduledTasks;
using Jellyfin.Plugin.DynamicLibrary.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.DynamicLibrary;

public class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host)
    {
        // Register memory cache if not already registered
        services.AddMemoryCache();

        // Register HttpClient for image proxying
        services.AddHttpClient();

        // Streams to clients: a torrent can take minutes to start and a film runs for hours
        services.AddHttpClient(StreamProxyService.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan);

        // Register HttpContextAccessor for accessing request context
        services.AddHttpContextAccessor();

        // Register API clients
        services.AddSingleton<ITvdbClient, TvdbClient>();
        services.AddSingleton<ITmdbClient, TmdbClient>();
        services.AddSingleton<IEmbedarrClient, EmbedarrClient>();
        services.AddSingleton<IAIOStreamsClient, AIOStreamsClient>();
        services.AddSingleton<AniListClient>();
        services.AddSingleton<IOpenSubtitlesClient, OpenSubtitlesClient>();
        services.AddSingleton<IHlsProbeService, HlsProbeService>();

        // Register catalog providers
        services.AddSingleton<DirectCatalogProvider>();
        services.AddSingleton<StremioCatalogProvider>();

        // Register caches and services
        services.AddSingleton<DynamicItemCache>();
        services.AddSingleton<SearchResultFactory>();
        services.AddSingleton<DynamicLibraryService>();
        services.AddSingleton<SubtitleService>();
        services.AddSingleton<TorrentSubtitleService>();
        services.AddSingleton<PersistenceService>();
        services.AddSingleton<CatalogSyncService>();
        services.AddSingleton<StreamPreparationService>();
        services.AddSingleton<StreamProxyService>();
        services.AddSingleton<LibraryImportService>();
        services.AddHostedService<NextEpisodePreloader>();

        // Wrap Jellyfin's keyframe store, so that it also knows the keyframes of prepared streams
        if (services.LastOrDefault(s => s.ServiceType == typeof(IKeyframeRepository))?.ImplementationType is { } keyframeRepository)
        {
            services.AddSingleton<IKeyframeRepository>(p => new StreamKeyframeRepository(
                (IKeyframeRepository)ActivatorUtilities.CreateInstance(p, keyframeRepository),
                p.GetRequiredService<IMemoryCache>()));
        }

        // Register filters
        services.AddSingleton<RequestLoggerFilter>();
        services.AddSingleton<SearchActionFilter>();
        services.AddSingleton<ItemLookupFilter>();
        services.AddSingleton<ImageFilter>();
        services.AddSingleton<DynamicItemEndpointsFilter>();
        services.AddSingleton<SeasonEpisodeFilter>();
        services.AddSingleton<PlaybackInfoFilter>();
        services.AddSingleton<SubtitleFilter>();
        services.AddSingleton<VideoStreamFilter>();
        services.AddSingleton<StreamUrlFilter>();

        // Register filters with MVC
        services.PostConfigure<Microsoft.AspNetCore.Mvc.MvcOptions>(options =>
        {
            options.Filters.AddService<RequestLoggerFilter>(order: -100);       // Log ALL requests first (debug)
            options.Filters.AddService<ImageFilter>(order: 0);                  // Run first for images
            options.Filters.AddService<ItemLookupFilter>(order: 0);             // Run first for item lookups
            options.Filters.AddService<DynamicItemEndpointsFilter>(order: 0);   // Handle secondary endpoints
            options.Filters.AddService<SeasonEpisodeFilter>(order: 0);          // Handle seasons/episodes
            options.Filters.AddService<PlaybackInfoFilter>(order: 0);           // Handle playback info for dynamic items
            options.Filters.AddService<VideoStreamFilter>(order: 0);            // Stream video for dynamic items through Jellyfin
            options.Filters.AddService<StreamUrlFilter>(order: 0);              // Hand clients Jellyfin URLs instead of addon URLs
            options.Filters.AddService<SubtitleFilter>(order: 0);               // Handle subtitles for dynamic items
            options.Filters.AddService<SearchActionFilter>(order: 1);
        });

        // Register scheduled tasks
        services.AddSingleton<IScheduledTask, CacheCleanupTask>();
        services.AddSingleton<IScheduledTask, ApiHealthCheckTask>();
        services.AddSingleton<IScheduledTask, CatalogSyncTask>();
    }
}
