using System.Globalization;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Magpienest.Sdk.Library;
using Magpienest.Sdk.Localization;
using Magpienest.Sdk.Thumbnails;

namespace Magpienest.Plugins.Library.Browser;

/// <summary>
/// One grid tile. The thumbnail is loaded while a container shows the tile (<see cref="Attach"/>) and
/// released when the container is recycled or unloaded (<see cref="Detach"/>); the thumbnail service's
/// memory cache makes reloading cheap.
/// </summary>
internal sealed partial class TileViewModel : ObservableObject
{
    private readonly IThumbnailService _thumbnails;
    private readonly BrowserOptions _options;
    private readonly Action<long, double>? _onThumbnailAspectChanged;
    private readonly HashSet<object> _owners = new(ReferenceEqualityComparer.Instance);
    private CancellationTokenSource? _load;
    private bool _attached;
    private double? _itemAspectRatio;
    private double? _thumbnailAspectRatio;
    private string? _folderName;

    public TileViewModel(
        LibraryItem item,
        IThumbnailService thumbnails,
        BrowserOptions options,
        double? cachedThumbnailAspect = null,
        Action<long, double>? onThumbnailAspectChanged = null)
    {
        _thumbnails = thumbnails;
        _options = options;
        _onThumbnailAspectChanged = onThumbnailAspectChanged;
        _thumbnailAspectRatio = IsValidAspect(cachedThumbnailAspect) ? cachedThumbnailAspect : null;
        Item = item;
        Compute();
    }

    /// <summary>Creates a folder card tile whose thumbnail and aspect ratio come from <paramref name="folder"/>'s cover item.</summary>
    public TileViewModel(
        FolderCardEntry folder,
        IThumbnailService thumbnails,
        BrowserOptions options,
        double? cachedThumbnailAspect = null,
        Action<long, double>? onThumbnailAspectChanged = null)
    {
        _thumbnails = thumbnails;
        _options = options;
        _onThumbnailAspectChanged = onThumbnailAspectChanged;
        _thumbnailAspectRatio = IsValidAspect(cachedThumbnailAspect) ? cachedThumbnailAspect : null;
        IsFolder = true;
        FolderPath = folder.Path;
        _folderName = folder.Name;
        FolderSubfolderCount = folder.SubfolderCount;
        FolderItemCount = folder.ItemCount;
        HasCustomCover = folder.HasCustomCover;
        FolderRating = folder.Rating;
        FolderTags = folder.Tags;
        Item = folder.CoverItem;
        Compute();
    }

    public LibraryItem Item { get; private set; }

    public long Id => Item.Id;

    /// <summary>True when this tile represents a folder card in the folders view rather than a picture.</summary>
    public bool IsFolder { get; }

    /// <summary>Normalized path of the folder when <see cref="IsFolder"/> is true; null for picture tiles.</summary>
    public string? FolderPath { get; }

    /// <summary>Unique identity key across both picture tiles and folder cards (for scroll anchoring).</summary>
    public string ScrollKey => IsFolder ? "f:" + FolderPath : "i:" + Id;

    /// <summary>True when this folder card has a user-chosen custom cover stored in the library.</summary>
    public bool HasCustomCover { get; private set; }

    /// <summary>Direct child folders containing matching items (folder cards only).</summary>
    public int FolderSubfolderCount { get; private set; }

    /// <summary>Total matching items below this folder at any depth (folder cards only).</summary>
    public int FolderItemCount { get; private set; }

    /// <summary>The folder's own rating (0 = none; folder cards only).</summary>
    public int FolderRating { get; private set; }

    /// <summary>The folder's own tags (folder cards only).</summary>
    public IReadOnlyList<string> FolderTags { get; private set; } = [];

    public bool HasFolderRating => IsFolder && FolderRating > 0;

    public bool HasFolderTags => IsFolder && FolderTags.Count > 0;

    public string Title => IsFolder ? _folderName! : Item.Title;

    public bool IsFavorite => !IsFolder && Item.IsFavorite;

    public bool IsMissing => !IsFolder && Item.IsMissing;

    public string? Subtitle { get; private set; }

    public bool HasSubtitle => !string.IsNullOrEmpty(Subtitle);

    public double ProgressValue { get; private set; }

    public bool HasProgress { get; private set; }

    /// <summary>
    /// Picture width / height when known (falls back to the loaded thumbnail's proportions when
    /// <see cref="BrowserOptions.ItemAspectRatio"/> returns null; null = unknown, laid out as square in masonry).
    /// </summary>
    public double? AspectRatio => _itemAspectRatio ?? _thumbnailAspectRatio;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPlaceholder))]
    public partial ImageSource? Thumbnail { get; private set; }

    public bool ShowPlaceholder => Thumbnail is null;

    /// <summary>Replaces the item after a refresh; reloads the thumbnail when its inputs changed.</summary>
    public void Update(LibraryItem item)
    {
        var stampChanged = item.Id != Item.Id || item.FileSize != Item.FileSize || item.FileModified != Item.FileModified
                           || !string.Equals(item.CoverPath, Item.CoverPath, StringComparison.Ordinal);
        Item = item;
        if (stampChanged)
        {
            _thumbnailAspectRatio = null;
        }

        Compute();
        OnPropertyChanged(string.Empty);
        if (stampChanged && _attached)
        {
            CancelLoad();
            Thumbnail = null;
            StartLoad();
        }
    }

    /// <summary>Replaces folder card metadata and cover item after a refresh; reloads thumbnail if the cover changed.</summary>
    public void UpdateFolder(FolderCardEntry folder, double? cachedThumbnailAspect = null)
    {
        var cover = folder.CoverItem;
        var stampChanged = cover.Id != Item.Id || cover.FileSize != Item.FileSize || cover.FileModified != Item.FileModified
                           || !string.Equals(cover.CoverPath, Item.CoverPath, StringComparison.Ordinal);
        _folderName = folder.Name;
        FolderSubfolderCount = folder.SubfolderCount;
        FolderItemCount = folder.ItemCount;
        HasCustomCover = folder.HasCustomCover;
        FolderRating = folder.Rating;
        FolderTags = folder.Tags;
        Item = cover;
        if (stampChanged)
        {
            _thumbnailAspectRatio = IsValidAspect(cachedThumbnailAspect) ? cachedThumbnailAspect : null;
        }

        Compute();
        OnPropertyChanged(string.Empty);
        if (stampChanged && _attached)
        {
            CancelLoad();
            Thumbnail = null;
            StartLoad();
        }
    }

    /// <summary>Recomputes localized strings (such as the folder count line) after a language change.</summary>
    public void RefreshLocalizedText()
    {
        if (IsFolder)
        {
            Compute();
            OnPropertyChanged(nameof(Subtitle));
            OnPropertyChanged(nameof(HasSubtitle));
        }
    }

    /// <summary>
    /// <paramref name="owner"/> (a container) started showing this tile. Several containers can show the same tile
    /// for a moment (after the item list is replaced, the old container is unloaded after the new one is loaded),
    /// so the thumbnail is kept until every owner let go.
    /// </summary>
    public void Attach(object owner)
    {
        _owners.Add(owner);
        _attached = true;
        if (Thumbnail is null && _load is null)
        {
            StartLoad();
        }
    }

    /// <summary><paramref name="owner"/> stopped showing this tile; the thumbnail is released once no owner is left.</summary>
    public void Detach(object owner)
    {
        if (!_owners.Remove(owner) || _owners.Count > 0)
        {
            return;
        }

        Release();
    }

    /// <summary>Releases the thumbnail whatever shows the tile (the browser is closing).</summary>
    public void DetachAll()
    {
        _owners.Clear();
        Release();
    }

    private void Release()
    {
        _attached = false;
        CancelLoad();
        Thumbnail = null;
    }

    private void StartLoad()
    {
        _load = new CancellationTokenSource();
        _ = LoadAsync(_load);
    }

    private void CancelLoad()
    {
        _load?.Cancel();
        _load = null;
    }

    private async Task LoadAsync(CancellationTokenSource load)
    {
        ImageSource? image;
        var canceled = false;
        try
        {
            image = await _thumbnails.GetAsync(Item, load.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
            image = null;
        }
        finally
        {
            canceled = load.IsCancellationRequested;
            if (ReferenceEquals(_load, load))
            {
                _load = null;
            }

            load.Dispose();
        }

        if (_attached && !canceled)
        {
            Thumbnail = image;
            if (_itemAspectRatio is null && image is BitmapSource { PixelWidth: > 0, PixelHeight: > 0 } bitmap)
            {
                var ratio = (double)bitmap.PixelWidth / bitmap.PixelHeight;
                var previous = _thumbnailAspectRatio;
                _thumbnailAspectRatio = ratio;
                if (previous is null || Math.Abs(previous.Value - ratio) > 0.0001)
                {
                    OnPropertyChanged(nameof(AspectRatio));
                    _onThumbnailAspectChanged?.Invoke(Id, ratio);
                }
            }
        }
    }

    private void Compute()
    {
        if (IsFolder)
        {
            var itemsText = FolderItemCount.ToString("N0", CultureInfo.CurrentCulture);
            Subtitle = FolderSubfolderCount > 0
                ? Loc.Format("Library.FolderCard.CountWithFolders",
                    FolderSubfolderCount.ToString("N0", CultureInfo.CurrentCulture), itemsText)
                : Loc.Format("Library.FolderCard.Count", itemsText);
            HasProgress = false;
            ProgressValue = 0;
            _itemAspectRatio = Safe(_options.ItemAspectRatio, Item);
            return;
        }

        Subtitle = Safe(_options.Subtitle, Item);
        var fraction = Safe(_options.ProgressFraction, Item);
        HasProgress = fraction is not null;
        ProgressValue = Math.Clamp(fraction ?? 0, 0, 1);
        _itemAspectRatio = Safe(_options.ItemAspectRatio, Item);
    }

    private static bool IsValidAspect(double? aspect) =>
        aspect is { } r && !double.IsNaN(r) && !double.IsInfinity(r) && r > 0;

    private static TResult? Safe<TResult>(Func<LibraryItem, TResult?>? func, LibraryItem item)
    {
        if (func is null)
        {
            return default;
        }

        try
        {
            return func(item);
        }
        catch (Exception)
        {
            return default;
        }
    }
}
