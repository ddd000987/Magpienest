using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Magpienest.Sdk.Library;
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

    public LibraryItem Item { get; private set; }

    public long Id => Item.Id;

    public string Title => Item.Title;

    public bool IsFavorite => Item.IsFavorite;

    public bool IsMissing => Item.IsMissing;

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
        var stampChanged = item.FileSize != Item.FileSize || item.FileModified != Item.FileModified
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
