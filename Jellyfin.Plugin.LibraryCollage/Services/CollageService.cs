using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.LibraryCollage.Configuration;
using Jellyfin.Plugin.LibraryCollage.Rendering;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Jellyfin.Plugin.LibraryCollage.Services;

/// <summary>
/// Picks posters for a library, renders the collage and sets it as the library image.
/// </summary>
public class CollageService
{
    // Written into the library's own folder: Jellyfin's dynamic image provider regenerates every
    // library image inside the internal metadata folder on scans, but leaves images elsewhere alone.
    private const string ImageFileName = "poster.jpg";

    private readonly ILibraryManager _libraryManager;
    private readonly IPlaylistManager _playlistManager;
    private readonly IFileSystem _fileSystem;
    private readonly ManagedImageStore _store;
    private readonly CustomFontStore _fontStore;
    private readonly ILogger<CollageService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="CollageService"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="playlistManager">The playlist manager.</param>
    /// <param name="fileSystem">The file system.</param>
    /// <param name="store">The managed image store.</param>
    /// <param name="fontStore">The custom font store.</param>
    /// <param name="logger">The logger.</param>
    public CollageService(ILibraryManager libraryManager, IPlaylistManager playlistManager, IFileSystem fileSystem, ManagedImageStore store, CustomFontStore fontStore, ILogger<CollageService> logger)
    {
        _libraryManager = libraryManager;
        _playlistManager = playlistManager;
        _fileSystem = fileSystem;
        _store = store;
        _fontStore = fontStore;
        _logger = logger;
    }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>
    /// Gets all libraries with their effective settings and image status.
    /// </summary>
    /// <returns>The libraries.</returns>
    public IReadOnlyList<LibraryStatus> GetLibraries()
    {
        var config = Config;
        return GetLibraryFolders()
            .Select(folder =>
            {
                var setting = GetSetting(config, folder);
                return new LibraryStatus
                {
                    Id = folder.Id,
                    Name = folder.Name,
                    CollectionType = GetCollectionType(folder)?.ToString(),
                    Enabled = setting.Enabled,
                    ForceOverwrite = setting.ForceOverwrite,
                    TextStyle = setting.TextStyle?.ToString(),
                    ImageState = GetImageState(folder)
                };
            })
            .OrderBy(l => l.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Generates collages for all enabled libraries.
    /// </summary>
    /// <param name="progress">Progress, 0–100.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task GenerateAllAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var config = Config;
        var folders = GetLibraryFolders().Where(f => GetSetting(config, f).Enabled).ToList();

        for (var i = 0; i < folders.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folder = folders[i];
            try
            {
                await GenerateAsync(folder, config, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Library Collage: failed for library {Library}", folder.Name);
            }

            progress.Report(100.0 * (i + 1) / folders.Count);
        }
    }

    /// <summary>
    /// Renders a collage for a library with the current settings without saving it.
    /// </summary>
    /// <param name="libraryId">The library id.</param>
    /// <returns>The JPEG, or <c>null</c> if the library is unknown or has too few posters.</returns>
    public byte[]? RenderPreview(Guid libraryId)
    {
        var folder = GetLibraryFolders().FirstOrDefault(f => f.Id == libraryId);
        if (folder is null)
        {
            return null;
        }

        var config = Config;
        var options = ToOptions(config, GetSetting(config, folder));
        var posters = SelectPosters(folder, config, CollageRenderer.GetCellCount(options));
        return posters.Count == 0 ? null : CollageRenderer.Render(posters, folder.Name, options);
    }

    /// <summary>
    /// Generates the collage for one library right away, whether or not it is enabled.
    /// </summary>
    /// <param name="libraryId">The library id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>What happened.</returns>
    public async Task<GenerateResult> GenerateOneAsync(Guid libraryId, CancellationToken cancellationToken)
    {
        var folder = GetLibraryFolders().FirstOrDefault(f => f.Id == libraryId);
        return folder is null
            ? GenerateResult.NotFound
            : await GenerateAsync(folder, Config, cancellationToken).ConfigureAwait(false);
    }

    private async Task<GenerateResult> GenerateAsync(Folder folder, PluginConfiguration config, CancellationToken cancellationToken)
    {
        var setting = GetSetting(config, folder);
        var state = GetImageState(folder);
        if (state == ImageState.Custom && !setting.ForceOverwrite)
        {
            _logger.LogInformation("Library Collage: skipping {Library}, it has an image that was not created by this plugin", folder.Name);
            return GenerateResult.SkippedOwnImage;
        }

        var options = ToOptions(config, setting);
        var posters = SelectPosters(folder, config, CollageRenderer.GetCellCount(options));
        if (posters.Count < Math.Max(1, config.MinimumItems))
        {
            _logger.LogInformation(
                "Library Collage: skipping {Library}, only {Count} items with poster (minimum {Minimum})",
                folder.Name,
                posters.Count,
                config.MinimumItems);
            return GenerateResult.TooFewItems;
        }

        var jpeg = CollageRenderer.Render(posters, folder.Name, options);

        var previous = folder.GetImageInfo(ImageType.Primary, 0);
        var target = Path.Combine(folder.Path, ImageFileName);
        await File.WriteAllBytesAsync(target, jpeg, cancellationToken).ConfigureAwait(false);

        var fileInfo = _fileSystem.GetFileInfo(target);
        folder.SetImagePath(ImageType.Primary, 0, fileInfo);
        await folder.UpdateToRepositoryAsync(ItemUpdateType.ImageUpdate, cancellationToken).ConfigureAwait(false);

        // The dashboard's library list reads the user root folder's children, which can be separate
        // in-memory instances of the same library. Update those too so no restart is needed.
        foreach (var copy in _libraryManager.GetUserRootFolder().Children.Where(c => c.Id == folder.Id && !ReferenceEquals(c, folder)))
        {
            copy.SetImagePath(ImageType.Primary, 0, fileInfo);
        }
        _store.Remember(folder.Id, target);

        // Clean up the replaced image if it was one Jellyfin generated or stored in its metadata folder.
        if (previous is not null
            && previous.IsLocalFile
            && !string.Equals(previous.Path, target, StringComparison.OrdinalIgnoreCase)
            && IsInMetadataFolder(folder, previous.Path))
        {
            TryDelete(previous.Path);
        }

        _logger.LogInformation("Library Collage: updated image for {Library} from {Count} posters", folder.Name, posters.Count);
        return GenerateResult.Generated;
    }

    private ImageState GetImageState(Folder folder)
    {
        var current = folder.GetImageInfo(ImageType.Primary, 0);
        if (current is null || !current.IsLocalFile || !File.Exists(current.Path))
        {
            return ImageState.None;
        }

        if (_store.IsManaged(folder.Id, current.Path))
        {
            return ImageState.Managed;
        }

        // Jellyfin's dynamic image provider replaced an image we wrote earlier (plugin <= 1.0.5 saved
        // into the metadata folder). Its output is a PNG there; treat that as ours to replace again.
        if (_store.HasEntry(folder.Id)
            && IsInMetadataFolder(folder, current.Path)
            && string.Equals(Path.GetExtension(current.Path), ".png", StringComparison.OrdinalIgnoreCase))
        {
            return ImageState.Managed;
        }

        return ImageState.Custom;
    }

    private static bool IsInMetadataFolder(BaseItem item, string path)
    {
        var metadataPath = item.GetInternalMetadataPath();
        return path.StartsWith(metadataPath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Library Collage: could not delete old image {Path}", path);
        }
    }

    private List<string> SelectPosters(Folder folder, PluginConfiguration config, int count)
    {
        var all = GetCandidateItems(folder);
        var items = all
            .Select(item => (Item: item, Image: item.GetImageInfo(ImageType.Primary, 0)))
            .Where(x => x.Image is not null && x.Image.IsLocalFile && File.Exists(x.Image.Path))
            .Select(x => (x.Item, x.Image!.Path))
            .ToList();

        _logger.LogDebug(
            "Library Collage: {Library}: {Total} items found, {Usable} with a usable poster",
            folder.Name,
            all.Count,
            items.Count);

        IEnumerable<(BaseItem Item, string Path)> ordered = config.SelectionMode switch
        {
            SelectionMode.Newest => items.OrderByDescending(x => x.Item.DateCreated),
            SelectionMode.TopRated => items.OrderByDescending(x => x.Item.CommunityRating ?? 0).ThenByDescending(x => x.Item.CriticRating ?? 0),
            SelectionMode.RandomTopRated => Shuffle(items
                .OrderByDescending(x => x.Item.CommunityRating ?? 0)
                .ThenByDescending(x => x.Item.CriticRating ?? 0)
                .Take(Math.Max(count, (int)Math.Ceiling(items.Count * Math.Clamp(config.TopRatedPercent, 1, 100) / 100.0)))
                .ToList()),
            _ => Shuffle(items),
        };

        return ordered
            .Select(x => x.Path)
            .Distinct(StringComparer.Ordinal)
            .Take(count)
            .ToList();
    }

    private static IEnumerable<T> Shuffle<T>(List<T> list)
    {
        var copy = list.ToArray();
        Random.Shared.Shuffle(copy);
        return copy;
    }

    private IReadOnlyList<BaseItem> GetCandidateItems(Folder folder)
    {
        if (GetCollectionType(folder) == CollectionType.playlists)
        {
            return _libraryManager.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = [BaseItemKind.Playlist],
                    DtoOptions = new DtoOptions(false)
                })
                .OfType<Playlist>()
                .Where(p => p.OpenAccess)
                .ToList<BaseItem>();
        }

        return folder.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = GetItemTypes(GetCollectionType(folder)),
            Recursive = true,
            IsVirtualItem = false,
            CollapseBoxSetItems = false,
            DtoOptions = new DtoOptions(false)
        });
    }

    private static CollectionType? GetCollectionType(Folder folder) => (folder as ICollectionFolder)?.CollectionType;

    private static BaseItemKind[] GetItemTypes(CollectionType? collectionType) => collectionType switch
    {
        CollectionType.movies => [BaseItemKind.Movie],
        CollectionType.tvshows => [BaseItemKind.Series],
        CollectionType.boxsets => [BaseItemKind.BoxSet],
        CollectionType.music => [BaseItemKind.MusicAlbum],
        CollectionType.musicvideos => [BaseItemKind.MusicVideo],
        CollectionType.homevideos => [BaseItemKind.Video, BaseItemKind.Photo],
        CollectionType.books => [BaseItemKind.Book, BaseItemKind.AudioBook],
        _ => [BaseItemKind.Movie, BaseItemKind.Series],
    };

    private CollageOptions ToOptions(PluginConfiguration config, LibrarySetting setting) => new()
    {
        Layout = config.Layout,
        DimPercent = config.DimPercent,
        DrawText = config.DrawText,
        TextStyle = setting.TextStyle ?? config.TextStyle,
        WrapLongTitles = config.WrapLongTitles,
        TextScale = config.TextSizePercent / 100f,
        TextColor = ParseColor(config.TextColor),
        LabelBoxColor = ParseColor(config.LabelBoxColor),
        LabelBoxOpacity = config.LabelBoxOpacity,
        FontPath = _fontStore.GetPath()
    };

    private static SKColor? ParseColor(string? hex)
        => !string.IsNullOrWhiteSpace(hex) && SKColor.TryParse(hex, out var color) ? color : null;

    private static LibrarySetting GetSetting(PluginConfiguration config, Folder folder)
    {
        return config.Libraries.FirstOrDefault(l => l.LibraryId == folder.Id)
            ?? new LibrarySetting { LibraryId = folder.Id, Enabled = GetCollectionType(folder) == CollectionType.movies };
    }

    // The Playlists entry is not a virtual folder. Every user's Playlists view shows this folder's
    // Primary image when it has one (DtoService.AddInheritedImages).
    private IEnumerable<Folder> GetLibraryFolders()
    {
        var folders = _libraryManager.GetVirtualFolders()
            .Select(vf => Guid.TryParse(vf.ItemId, out var id) ? _libraryManager.GetItemById(id) : null)
            .OfType<CollectionFolder>()
            .Cast<Folder>();

        var playlists = _playlistManager.GetPlaylistsFolder();
        return playlists is null ? folders : folders.Append(playlists);
    }
}
