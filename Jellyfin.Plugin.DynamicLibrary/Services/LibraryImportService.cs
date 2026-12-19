using System.Collections.Concurrent;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DynamicLibrary.Services;

/// <summary>
/// Turns search results into real library items. Jellyfin can only check codecs, convert audio and
/// remember progress for items in its library, so a title opened from search is added to the library
/// and used from then on in place of the search result.
/// </summary>
public class LibraryImportService
{
    private readonly ILibraryManager _libraryManager;
    private readonly IProviderManager _providerManager;
    private readonly IFileSystem _fileSystem;
    private readonly PersistenceService _persistence;
    private readonly DynamicItemCache _itemCache;
    private readonly ILogger<LibraryImportService> _logger;

    // The web client asks for the same item several times at once
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    public LibraryImportService(
        ILibraryManager libraryManager,
        IProviderManager providerManager,
        IFileSystem fileSystem,
        PersistenceService persistence,
        DynamicItemCache itemCache,
        ILogger<LibraryImportService> logger)
    {
        _libraryManager = libraryManager;
        _providerManager = providerManager;
        _fileSystem = fileSystem;
        _persistence = persistence;
        _itemCache = itemCache;
        _logger = logger;
    }

    /// <summary>
    /// Finds the library movie, series or episode that a search result stands for, or null.
    /// </summary>
    public BaseItem? FindLibraryItem(BaseItemDto? dynamicItem)
    {
        if (dynamicItem == null)
        {
            return null;
        }

        if (dynamicItem.Type == BaseItemKind.Episode)
        {
            var seriesDto = dynamicItem.SeriesId.HasValue ? _itemCache.GetItem(dynamicItem.SeriesId.Value) : null;
            var series = FindByImdb(seriesDto?.ProviderIds?.GetValueOrDefault("Imdb"), BaseItemKind.Series);
            if (series == null || dynamicItem.ParentIndexNumber == null || dynamicItem.IndexNumber == null)
            {
                return null;
            }

            return _libraryManager.GetItemList(new InternalItemsQuery
            {
                AncestorIds = new[] { series.Id },
                IncludeItemTypes = new[] { BaseItemKind.Episode },
                ParentIndexNumber = dynamicItem.ParentIndexNumber,
                IndexNumber = dynamicItem.IndexNumber,
                Recursive = true
            }).FirstOrDefault();
        }

        return dynamicItem.Type is BaseItemKind.Movie or BaseItemKind.Series
            ? FindByImdb(dynamicItem.ProviderIds?.GetValueOrDefault("Imdb"), dynamicItem.Type)
            : null;
    }

    /// <summary>
    /// Finds a library movie or series by IMDb ID.
    /// </summary>
    public BaseItem? FindByImdb(string? imdbId, BaseItemKind kind)
    {
        if (string.IsNullOrEmpty(imdbId))
        {
            return null;
        }

        return _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { kind },
            HasAnyProviderId = new Dictionary<string, string> { ["Imdb"] = imdbId },
            Recursive = true
        }).FirstOrDefault();
    }

    /// <summary>
    /// Adds an enriched movie or series search result to the library and returns the library item.
    /// Returns null when it cannot be added, so the caller keeps using the search result.
    /// </summary>
    public async Task<BaseItem?> ImportAsync(BaseItemDto dynamicItem, CancellationToken cancellationToken)
    {
        if (dynamicItem.Type is not (BaseItemKind.Movie or BaseItemKind.Series))
        {
            return null;
        }

        var key = dynamicItem.ProviderIds?.GetValueOrDefault("Imdb") ?? dynamicItem.Id.ToString("N");
        var gate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (FindLibraryItem(dynamicItem) is { } existing)
            {
                await EnsurePlacedAsync(existing, cancellationToken);
                return existing;
            }

            var folder = dynamicItem.Type == BaseItemKind.Movie
                ? await _persistence.PersistMovieAsync(dynamicItem, cancellationToken)
                : await _persistence.PersistSeriesAsync(dynamicItem, cancellationToken);
            if (folder == null)
            {
                _logger.LogInformation("[DynamicLibrary] {Name} was not added to the library (unreleased or no episodes)", dynamicItem.Name);
                return null;
            }

            var item = await AddFolderAsync(folder, cancellationToken);
            if (item != null)
            {
                _logger.LogInformation("[DynamicLibrary] Added {Name} from search to the library: {Path}", dynamicItem.Name, folder);
            }

            return item;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[DynamicLibrary] Could not add {Name} to the library", dynamicItem.Name);
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Moves titles that earlier versions attached directly to a library (hidden from its listings
    /// and search) under the item of the library's physical folder, where a scan puts them.
    /// </summary>
    public async Task RepairPlacementAsync(CancellationToken cancellationToken)
    {
        try
        {
            foreach (var collection in _libraryManager.GetUserRootFolder().Children.OfType<CollectionFolder>())
            {
                var misplaced = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    ParentId = collection.Id,
                    IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series }
                });
                foreach (var item in misplaced)
                {
                    await EnsurePlacedAsync(item, cancellationToken);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[DynamicLibrary] Could not check where titles added from search are attached");
        }
    }

    private async Task EnsurePlacedAsync(BaseItem item, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(item.Path) || _libraryManager.GetItemById(item.ParentId) is not CollectionFolder)
        {
            return;
        }

        if (_libraryManager.FindByPath(Path.GetDirectoryName(item.Path)!, true) is Folder folder and not CollectionFolder)
        {
            folder.AddChild(item);
            if (item is Folder series)
            {
                // Seasons and episodes store their top-level folder too; save them again
                var resave = new MetadataRefreshOptions(new DirectoryService(_fileSystem))
                {
                    MetadataRefreshMode = MetadataRefreshMode.ValidationOnly,
                    ImageRefreshMode = MetadataRefreshMode.ValidationOnly,
                    ForceSave = true
                };
                await series.ValidateChildren(new Progress<double>(), resave, recursive: true, allowRemoveRoot: false, cancellationToken);
            }

            _logger.LogInformation("[DynamicLibrary] Moved {Name} under {Folder} so it shows in the library", item.Name, folder.Path);
        }
    }

    /// <summary>
    /// Creates the library item for one new folder without scanning the whole library.
    /// Names and episodes come from the files at once; full metadata follows in the background.
    /// </summary>
    private async Task<BaseItem?> AddFolderAsync(string folderPath, CancellationToken cancellationToken)
    {
        var root = Normalize(Path.GetDirectoryName(folderPath));
        var collection = _libraryManager.GetUserRootFolder().Children.OfType<CollectionFolder>()
            .FirstOrDefault(c => c.PhysicalLocations.Any(p => Normalize(p) == root));
        if (collection == null)
        {
            _logger.LogWarning("[DynamicLibrary] No library contains {Folder}; add it as a library to play titles from search", root);
            return null;
        }

        // Titles live under the item of the library's physical folder (e.g. D:\StremHU\tv), like the
        // ones a scan adds; attaching them to the library itself hides them from listings and search.
        var parent = _libraryManager.FindByPath(Path.GetDirectoryName(folderPath)!, true) as Folder ?? collection;

        var directoryService = new DirectoryService(_fileSystem);
        var item = _libraryManager.ResolvePaths(
                new[] { _fileSystem.GetDirectoryInfo(folderPath) },
                directoryService,
                parent,
                _libraryManager.GetLibraryOptions(collection),
                collection.CollectionType)
            .FirstOrDefault();
        if (item == null)
        {
            _logger.LogWarning("[DynamicLibrary] Jellyfin did not recognise {Folder}", folderPath);
            return null;
        }

        parent.AddChild(item);
        var quick = new MetadataRefreshOptions(directoryService)
        {
            MetadataRefreshMode = MetadataRefreshMode.ValidationOnly,
            ImageRefreshMode = MetadataRefreshMode.ValidationOnly
        };
        await item.RefreshMetadata(quick, cancellationToken);
        if (item is Folder folder)
        {
            await folder.ValidateChildren(new Progress<double>(), quick, recursive: true, allowRemoveRoot: false, cancellationToken);
        }

        _providerManager.QueueRefresh(
            item.Id,
            new MetadataRefreshOptions(new DirectoryService(_fileSystem))
            {
                MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                ImageRefreshMode = MetadataRefreshMode.FullRefresh
            },
            RefreshPriority.High);
        return item;
    }

    private static string Normalize(string? path) =>
        string.IsNullOrEmpty(path) ? string.Empty : Path.GetFullPath(path).TrimEnd('\\', '/').ToUpperInvariant();
}
