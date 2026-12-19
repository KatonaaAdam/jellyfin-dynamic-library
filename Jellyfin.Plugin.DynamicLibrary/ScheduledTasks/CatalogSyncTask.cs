using Jellyfin.Plugin.DynamicLibrary.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.DynamicLibrary.ScheduledTasks;

/// <summary>
/// Scheduled task that keeps the library in step with the Stremio addon's catalogs.
/// </summary>
public class CatalogSyncTask : IScheduledTask
{
    private readonly CatalogSyncService _syncService;
    private readonly LibraryImportService _import;

    public CatalogSyncTask(CatalogSyncService syncService, LibraryImportService import)
    {
        _import = import;
        _syncService = syncService;
    }

    /// <inheritdoc />
    public string Key => "DynamicLibraryCatalogSync";

    /// <inheritdoc />
    public string Name => "Dynamic Library: Catalog Sync";

    /// <inheritdoc />
    public string Description => "Copies the configured Stremio addon's catalogs (e.g. StremHU Catalog) into the library.";

    /// <inheritdoc />
    public string Category => "Dynamic Library";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        await _import.RepairPlacementAsync(cancellationToken);
        await _syncService.SyncAsync(progress, cancellationToken);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return new[]
        {
            new TaskTriggerInfo
            {
                Type = TaskTriggerInfoType.IntervalTrigger,
                IntervalTicks = TimeSpan.FromHours(6).Ticks
            }
        };
    }
}
