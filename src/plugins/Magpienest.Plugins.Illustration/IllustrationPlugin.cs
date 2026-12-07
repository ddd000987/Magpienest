using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Magpienest.Sdk;
using Magpienest.Sdk.Imaging;
using Magpienest.Sdk.Library;
using Magpienest.Sdk.Localization;
using Magpienest.Sdk.Shell;
using Magpienest.Sdk.Thumbnails;
using Magpienest.Sdk.Viewing;

namespace Magpienest.Plugins.Illustration;

/// <summary>The "Illustrations" page: image files in library folders, browsed and viewed one by one.</summary>
[Requires(typeof(IShellService), typeof(ILibraryService), typeof(ILibraryBrowserFactory),
          typeof(IImagingService), typeof(IThumbnailService), typeof(IImageViewerService))]
[Optional(typeof(IImageWindowService), typeof(IHoverPreviewService))]
public sealed class IllustrationPlugin : Plugin
{
    /// <summary>Kind and page id.</summary>
    public const string Kind = "illustration";

    /// <summary>Most borderless windows one command opens.</summary>
    internal const int MaxWindows = 20;

    /// <inheritdoc />
    public override void Activate(IPluginContext ctx)
    {
        var shell = ctx.Get<IShellService>();
        var library = ctx.Get<ILibraryService>();
        var browsers = ctx.Get<ILibraryBrowserFactory>();
        var imaging = ctx.Get<IImagingService>();
        var viewer = ctx.Get<IImageViewerService>();
        ctx.TryGet<IImageWindowService>(out var windows);
        ctx.TryGet<IHoverPreviewService>(out var hover);

        library.RegisterKind(ctx, new ItemKindDescriptor
        {
            Id = Kind,
            DisplayNameKey = "Illustration.Kind",
            Scanner = new IllustrationScanner(imaging),
        });
        ctx.Get<IThumbnailService>().RegisterProvider(ctx, Kind, new IllustrationThumbnails(imaging));

        // Fill missing or stale pixel dimensions in the background after activation and library changes.
        var filler = new IllustrationSizeFiller(library, imaging, ctx.Log, ctx.Deactivating);
        ctx.Track(filler);
        ctx.On<LibraryChanged>(e =>
        {
            if (e.Kind == Kind && e.Type is LibraryChangeType.Added or LibraryChangeType.Updated or LibraryChangeType.Reset)
            {
                filler.Trigger();
            }
        });
        filler.Trigger();

        shell.AddPage(ctx, new PageDescriptor
        {
            Id = Kind,
            TitleKey = "Illustration.Page.Title",
            Glyph = "",
            Order = 100,
            CreateView = () => browsers.CreateBrowser(ctx, new BrowserOptions
            {
                Kind = Kind,
                OpenItem = request => OpenAsync(request, viewer, library, shell, ctx.Log),
                TileAspectRatio = 1.0,
                ThumbnailStretch = Stretch.Uniform,
                Sorts = [ItemSort.Title, ItemSort.FolderAndName, ItemSort.AddedAt, ItemSort.FileModified, ItemSort.Rating, ItemSort.FileSize],
                DefaultSort = ItemSort.Title,
                Commands = windows is null ? [] : [WindowCommand(windows, shell, ctx.Log)],
                TileHovered = hover is null ? null : (tile, item) => Preview(hover, tile, item),
                ItemAspectRatio = IllustrationExtra.AspectRatioOf,
                FolderView = true,
            }),
        });
    }

    /// <summary>Hover preview of one picture.</summary>
    internal static void Preview(IHoverPreviewService hover, FrameworkElement tile, LibraryItem item)
    {
        if (!item.IsMissing)
        {
            hover.Hover(tile, new HoverPreviewRequest
            {
                Title = item.Title,
                OpenPages = _ => Task.FromResult<IPageSource>(new FilePageSource([item.Path])),
            });
        }
    }

    /// <summary>"Open in borderless window": one window per selected picture (only when the Image Window plugin is on).</summary>
    internal static BrowserCommand WindowCommand(IImageWindowService windows, IShellService shell, ILog log) =>
        new("Illustration.OpenInWindow", "", items => OpenWindowsAsync(items, windows, shell, log),
            items => items.Any(i => !i.IsMissing));

    private static async Task OpenWindowsAsync(IReadOnlyList<LibraryItem> items, IImageWindowService windows, IShellService shell, ILog log)
    {
        var present = items.Where(i => !i.IsMissing).ToList();
        if (present.Count > MaxWindows)
        {
            shell.Notify(Loc.Format("Illustration.TooManyWindows", MaxWindows), NotifySeverity.Warning);
            return;
        }

        foreach (var item in present)
        {
            try
            {
                await windows.OpenAsync(new ImageWindowRequest
                {
                    Name = Path.GetFileName(item.Path),
                    FilePath = item.Path,
                    Open = _ => Task.FromResult<Stream>(new FileStream(item.Path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, 64 * 1024, useAsync: true)),
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ImageDecodeException)
            {
                log.Warn($"Opening {item.Path} in a window failed.", ex);
                shell.Notify(Loc.Format("Illustration.WindowFailed", item.Title), NotifySeverity.Error);
            }
        }
    }

    /// <summary>Opens the viewer over the grid's visible, non-missing items so paging follows the grid's sort and filter.</summary>
    private static async Task OpenAsync(BrowserOpenRequest request, IImageViewerService viewer, ILibraryService library,
                                        IShellService shell, ILog log)
    {
        var present = request.VisibleItems.Where(i => !i.IsMissing).ToList();
        var start = present.FindIndex(i => i.Id == request.Item.Id);
        if (start < 0)
        {
            shell.Notify(Loc.Get("Illustration.Missing"), NotifySeverity.Warning);
            return;
        }

        viewer.Open(new ViewerRequest
        {
            Pages = new FilePageSource([.. present.Select(i => i.Path)]),
            StartIndex = start,
            Mode = ViewerMode.Gallery,
            Title = request.Item.Title,
        });

        try
        {
            await library.UpdateAsync(request.Item.Id, new ItemPatch { MarkOpened = true });
        }
        catch (Exception ex)
        {
            log.Warn("Recording the opened illustration failed.", ex);
        }
    }
}

/// <summary>Every supported image file below a folder (hidden and system files skipped).</summary>
internal sealed class IllustrationScanner(IImagingService imaging) : IItemScanner
{
    private static readonly EnumerationOptions Options = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
    };

    public IEnumerable<ScannedEntry> Scan(string root, CancellationToken ct)
    {
        foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", Options))
        {
            ct.ThrowIfCancellationRequested();
            if (imaging.IsSupported(file.Extension))
            {
                yield return new ScannedEntry(file.FullName, Path.GetFileNameWithoutExtension(file.Name), file.Length,
                                              new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero));
            }
        }
    }
}

/// <summary>Decodes the image (or its cover) at thumbnail size.</summary>
internal sealed class IllustrationThumbnails(IImagingService imaging) : IThumbnailProvider
{
    public string GetStamp(LibraryItem item) => ThumbnailDefaults.DefaultStamp(item);

    public async Task<BitmapSource?> CreateAsync(LibraryItem item, int maxPixelSize, CancellationToken ct)
    {
        var path = item.CoverPath ?? item.Path;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                                                64 * 1024, useAsync: true);
        return await imaging.DecodeAsync(stream, new DecodeOptions(maxPixelSize, maxPixelSize), ct);
    }
}
