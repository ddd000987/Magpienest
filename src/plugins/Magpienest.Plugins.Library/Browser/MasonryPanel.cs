using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Magpienest.Plugins.Library.Browser;

/// <summary>
/// Virtualizing masonry panel with pixel scrolling and container recycling.
/// Computes all item rectangles in O(n) via <see cref="MasonryLayout"/> (cached until width,
/// tile size, title height, item list or item aspect changes) and realizes only items intersecting
/// the viewport plus one viewport height above and below.
/// </summary>
internal sealed class MasonryPanel : VirtualizingPanel, IScrollInfo
{
    private const double LineScrollDelta = 16.0;

    public static readonly DependencyProperty ColumnWidthProperty = DependencyProperty.Register(
        nameof(ColumnWidth),
        typeof(double),
        typeof(MasonryPanel),
        new FrameworkPropertyMetadata(200.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty GapProperty = DependencyProperty.Register(
        nameof(Gap),
        typeof(double),
        typeof(MasonryPanel),
        new FrameworkPropertyMetadata(MasonryLayout.DefaultGap, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty TitleHeightProperty = DependencyProperty.Register(
        nameof(TitleHeight),
        typeof(double),
        typeof(MasonryPanel),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty ChromePaddingProperty = DependencyProperty.Register(
        nameof(ChromePadding),
        typeof(double),
        typeof(MasonryPanel),
        new FrameworkPropertyMetadata(BrowserViewModel.MasonryChromePadding, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty LayoutVersionProperty = DependencyProperty.Register(
        nameof(LayoutVersion),
        typeof(int),
        typeof(MasonryPanel),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty MouseWheelDeltaProperty = DependencyProperty.Register(
        nameof(MouseWheelDelta),
        typeof(double),
        typeof(MasonryPanel),
        new FrameworkPropertyMetadata(48.0));

    private readonly List<int> _visibleIndices = [];
    private readonly HashSet<int> _visibleSet = [];

    private MasonryLayoutResult _layout = MasonryLayoutResult.Empty;
    private object? _cachedItemsSource;
    private int _cachedItemCount = -1;
    private double _cachedWidth = double.NaN;
    private double _cachedColumnWidth = double.NaN;
    private double _cachedGap = double.NaN;
    private double _cachedTitleHeight = double.NaN;
    private double _cachedChromePadding = double.NaN;
    private int _cachedLayoutVersion = -1;
    private int _keepRealizedIndex = -1;

    private Size _extent;
    private Size _viewport;
    private Vector _offset;

    public double ColumnWidth
    {
        get => (double)GetValue(ColumnWidthProperty);
        set => SetValue(ColumnWidthProperty, value);
    }

    public double Gap
    {
        get => (double)GetValue(GapProperty);
        set => SetValue(GapProperty, value);
    }

    public double TitleHeight
    {
        get => (double)GetValue(TitleHeightProperty);
        set => SetValue(TitleHeightProperty, value);
    }

    public double ChromePadding
    {
        get => (double)GetValue(ChromePaddingProperty);
        set => SetValue(ChromePaddingProperty, value);
    }

    /// <summary>Incremented by the view model when items are updated in-place (e.g. aspect ratios filled).</summary>
    public int LayoutVersion
    {
        get => (int)GetValue(LayoutVersionProperty);
        set => SetValue(LayoutVersionProperty, value);
    }

    /// <summary>Pixels scrolled per mouse-wheel notch.</summary>
    public double MouseWheelDelta
    {
        get => (double)GetValue(MouseWheelDeltaProperty);
        set => SetValue(MouseWheelDeltaProperty, value);
    }

    /// <summary>The most recently computed masonry layout.</summary>
    public MasonryLayoutResult CurrentLayout => _layout;

    // ---- IScrollInfo ---------------------------------------------------------------------------

    public bool CanVerticallyScroll { get; set; }

    public bool CanHorizontallyScroll { get; set; }

    public double ExtentWidth => _extent.Width;

    public double ExtentHeight => _extent.Height;

    public double ViewportWidth => _viewport.Width;

    public double ViewportHeight => _viewport.Height;

    public double HorizontalOffset => _offset.X;

    public double VerticalOffset => _offset.Y;

    public ScrollViewer? ScrollOwner { get; set; }

    public void LineUp() => SetVerticalOffset(_offset.Y - LineScrollDelta);

    public void LineDown() => SetVerticalOffset(_offset.Y + LineScrollDelta);

    public void LineLeft()
    {
    }

    public void LineRight()
    {
    }

    public void PageUp() => SetVerticalOffset(_offset.Y - Math.Max(LineScrollDelta, _viewport.Height));

    public void PageDown() => SetVerticalOffset(_offset.Y + Math.Max(LineScrollDelta, _viewport.Height));

    public void PageLeft()
    {
    }

    public void PageRight()
    {
    }

    public void MouseWheelUp() => SetVerticalOffset(_offset.Y - MouseWheelDelta);

    public void MouseWheelDown() => SetVerticalOffset(_offset.Y + MouseWheelDelta);

    public void MouseWheelLeft()
    {
    }

    public void MouseWheelRight()
    {
    }

    public void SetHorizontalOffset(double offset)
    {
    }

    public void SetVerticalOffset(double offset)
    {
        var max = Math.Max(0.0, _extent.Height - _viewport.Height);
        var clamped = double.IsNaN(offset) ? 0.0 : Math.Clamp(offset, 0.0, max);
        if (Math.Abs(clamped - _offset.Y) < 0.001)
        {
            return;
        }

        _offset.Y = clamped;
        InvalidateMeasure();
        ScrollOwner?.InvalidateScrollInfo();
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (visual is null || _layout.Count == 0 || ItemContainerGenerator is null)
        {
            return rectangle;
        }

        var child = FindDirectChild(visual);
        if (child is null)
        {
            return rectangle;
        }

        var childIndex = InternalChildren.IndexOf(child);
        if (childIndex < 0)
        {
            return rectangle;
        }

        var itemIndex = ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(childIndex, 0));
        if (itemIndex >= 0 && itemIndex < _layout.Count)
        {
            ScrollRectIntoView(_layout.Rects[itemIndex]);
        }

        return rectangle;
    }

    // ---- navigation & scroll anchor helpers ----------------------------------------------------

    /// <summary>Computes the next item index for keyboard navigation.</summary>
    public int Navigate(int currentIndex, MasonryNavDirection direction) =>
        _layout.Navigate(currentIndex, direction, _viewport.Height > 0 ? _viewport.Height : 400);

    /// <summary>Captures the topmost visible item and its offset from the viewport top for scroll preservation.</summary>
    public (string Key, double Delta)? GetScrollAnchor(IReadOnlyList<TileViewModel> items)
    {
        if (_layout.Count == 0 || items.Count == 0)
        {
            return null;
        }

        var idx = _layout.FindTopmostIndexAt(_offset.Y);
        if (idx < 0 || idx >= items.Count || idx >= _layout.Count)
        {
            return null;
        }

        return (items[idx].ScrollKey, _offset.Y - _layout.Rects[idx].Top);
    }

    /// <summary>Returns the layout Y coordinate of <paramref name="index"/>, or null if out of range.</summary>
    public double? GetItemTop(int index) =>
        index >= 0 && index < _layout.Count ? _layout.Rects[index].Top : null;

    // ---- VirtualizingPanel overrides -----------------------------------------------------------

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        switch (args.Action)
        {
            case NotifyCollectionChangedAction.Remove:
            case NotifyCollectionChangedAction.Replace:
                if (args.ItemUICount > 0 && args.Position.Index >= 0 && args.Position.Index + args.ItemUICount <= InternalChildren.Count)
                {
                    RemoveInternalChildRange(args.Position.Index, args.ItemUICount);
                }

                break;
            case NotifyCollectionChangedAction.Move:
                if (args.ItemUICount > 0 && args.OldPosition.Index >= 0 && args.OldPosition.Index + args.ItemUICount <= InternalChildren.Count)
                {
                    RemoveInternalChildRange(args.OldPosition.Index, args.ItemUICount);
                }

                break;
            case NotifyCollectionChangedAction.Reset:
                if (InternalChildren.Count > 0)
                {
                    RemoveInternalChildRange(0, InternalChildren.Count);
                }

                break;
        }

        InvalidateLayoutCache();
        InvalidateMeasure();
    }

    protected override void BringIndexIntoView(int index)
    {
        var itemsControl = ItemsControl.GetItemsOwner(this);
        if (itemsControl is not null)
        {
            var width = _viewport.Width > 0 ? _viewport.Width : (ActualWidth > 0 ? ActualWidth : ColumnWidth);
            EnsureLayout(itemsControl, width);
        }

        if (index < 0 || index >= _layout.Count)
        {
            return;
        }

        _keepRealizedIndex = index;
        ScrollRectIntoView(_layout.Rects[index]);
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // Touching InternalChildren initializes WPF's ItemContainerGenerator on a VirtualizingPanel.
        var children = InternalChildren;
        var itemsControl = ItemsControl.GetItemsOwner(this);
        var generator = ItemContainerGenerator;
        var itemCount = itemsControl?.Items.Count ?? 0;

        var layoutWidth = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0
            ? (_viewport.Width > 0 ? _viewport.Width : ColumnWidth)
            : availableSize.Width;

        if (itemsControl is null || generator is null || itemCount == 0)
        {
            RecycleAll(children, generator);
            _layout = MasonryLayoutResult.Empty;
            _cachedItemCount = 0;
            UpdateScrollInfo(new Size(0, 0), new Size(
                double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width,
                double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height));
            return new Size(0, 0);
        }

        var offsetAdjusted = EnsureLayout(itemsControl, layoutWidth);

        var viewportWidth = double.IsInfinity(availableSize.Width) ? _layout.TotalWidth : availableSize.Width;
        var viewportHeight = double.IsInfinity(availableSize.Height) ? _layout.TotalHeight : availableSize.Height;
        UpdateScrollInfo(new Size(_layout.TotalWidth, _layout.TotalHeight), new Size(viewportWidth, viewportHeight), offsetAdjusted);

        // Realize items intersecting viewport +/- one viewport height.
        var cacheMargin = Math.Max(viewportHeight, ColumnWidth);
        var visibleTop = Math.Max(0.0, _offset.Y - cacheMargin);
        var visibleBottom = _offset.Y + viewportHeight + cacheMargin;
        _layout.GetVisibleIndices(visibleTop, visibleBottom, _visibleIndices);

        _visibleSet.Clear();
        for (var i = 0; i < _visibleIndices.Count; i++)
        {
            _visibleSet.Add(_visibleIndices[i]);
        }

        if (_keepRealizedIndex >= 0 && _keepRealizedIndex < itemCount && _visibleSet.Add(_keepRealizedIndex))
        {
            _visibleIndices.Add(_keepRealizedIndex);
            _visibleIndices.Sort();
        }

        // 1. Recycle containers outside the realized band (walk backwards to keep indices valid).
        var recycling = generator as IRecyclingItemContainerGenerator;
        for (var childIndex = children.Count - 1; childIndex >= 0; childIndex--)
        {
            var pos = new GeneratorPosition(childIndex, 0);
            var itemIndex = generator.IndexFromGeneratorPosition(pos);
            if (itemIndex < 0 || !_visibleSet.Contains(itemIndex))
            {
                RemoveInternalChildRange(childIndex, 1);
                if (recycling is not null)
                {
                    recycling.Recycle(pos, 1);
                }
                else
                {
                    generator.Remove(pos, 1);
                }
            }
        }

        // 2. Realize and measure visible containers in ascending item-index order.
        for (var i = 0; i < _visibleIndices.Count; i++)
        {
            var itemIndex = _visibleIndices[i];
            var pos = generator.GeneratorPositionFromIndex(itemIndex);
            var childIndex = pos.Offset == 0 ? pos.Index : pos.Index + 1;

            UIElement? child;
            bool isNewlyRealized;
            using (generator.StartAt(pos, GeneratorDirection.Forward, allowStartAtRealizedItem: true))
            {
                child = generator.GenerateNext(out isNewlyRealized) as UIElement;
            }

            if (child is null)
            {
                continue;
            }

            // A recycled container comes back with isNewlyRealized == false but is no longer one of our children
            // (step 1 removed it), so it is inserted and prepared just like a new one.
            if (isNewlyRealized || !ReferenceEquals(VisualTreeHelper.GetParent(child), this))
            {
                if (childIndex >= children.Count)
                {
                    AddInternalChild(child);
                }
                else
                {
                    InsertInternalChild(childIndex, child);
                }

                generator.PrepareItemContainer(child);
            }

            var rect = _layout.Rects[itemIndex];
            child.Measure(new Size(rect.Width, rect.Height));
        }

        return new Size(viewportWidth, viewportHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var children = InternalChildren;
        var generator = ItemContainerGenerator;
        if (generator is not null && _layout.Count > 0)
        {
            for (var childIndex = 0; childIndex < children.Count; childIndex++)
            {
                var itemIndex = generator.IndexFromGeneratorPosition(new GeneratorPosition(childIndex, 0));
                if (itemIndex >= 0 && itemIndex < _layout.Count)
                {
                    var r = _layout.Rects[itemIndex];
                    children[childIndex].Arrange(new Rect(r.X - _offset.X, r.Y - _offset.Y, r.Width, r.Height));
                }
            }
        }

        _keepRealizedIndex = -1;
        return finalSize;
    }

    // ---- helpers -------------------------------------------------------------------------------

    private bool EnsureLayout(ItemsControl itemsControl, double availableWidth)
    {
        var itemCount = itemsControl.Items.Count;
        var itemsSource = itemsControl.ItemsSource;
        var columnWidth = ColumnWidth;
        var gap = Gap;
        var titleHeight = TitleHeight;
        var chromePadding = ChromePadding;
        var layoutVersion = LayoutVersion;

        if (_cachedItemCount == itemCount
            && ReferenceEquals(_cachedItemsSource, itemsSource)
            && Math.Abs(_cachedWidth - availableWidth) < 0.5
            && Math.Abs(_cachedColumnWidth - columnWidth) < 0.01
            && Math.Abs(_cachedGap - gap) < 0.01
            && Math.Abs(_cachedTitleHeight - titleHeight) < 0.01
            && Math.Abs(_cachedChromePadding - chromePadding) < 0.01
            && _cachedLayoutVersion == layoutVersion)
        {
            return false;
        }

        var previousLayout = ReferenceEquals(_cachedItemsSource, itemsSource) && _cachedItemCount == itemCount
            ? _layout
            : null;

        var items = itemsControl.Items;
        _layout = MasonryLayout.Compute(
            itemCount,
            i => (items[i] as TileViewModel)?.AspectRatio,
            availableWidth,
            columnWidth,
            gap,
            titleHeight,
            chromePadding);

        _cachedItemCount = itemCount;
        _cachedItemsSource = itemsSource;
        _cachedWidth = availableWidth;
        _cachedColumnWidth = columnWidth;
        _cachedGap = gap;
        _cachedTitleHeight = titleHeight;
        _cachedChromePadding = chromePadding;
        _cachedLayoutVersion = layoutVersion;

        if (previousLayout is not null && _offset.Y > 0)
        {
            var anchoredY = previousLayout.AnchorScrollOffset(_layout, _offset.Y);
            if (Math.Abs(anchoredY - _offset.Y) > 0.001)
            {
                _offset.Y = anchoredY;
                return true;
            }
        }

        return false;
    }

    private void InvalidateLayoutCache()
    {
        _cachedItemCount = -1;
        _cachedWidth = double.NaN;
    }

    private void UpdateScrollInfo(Size extent, Size viewport, bool offsetAdjusted = false)
    {
        var maxOffsetY = Math.Max(0.0, extent.Height - viewport.Height);
        var clampedY = Math.Clamp(_offset.Y, 0.0, maxOffsetY);
        var changed = offsetAdjusted || extent != _extent || viewport != _viewport || Math.Abs(clampedY - _offset.Y) > 0.001;
        _extent = extent;
        _viewport = viewport;
        _offset.Y = clampedY;
        _offset.X = 0;

        if (changed)
        {
            ScrollOwner?.InvalidateScrollInfo();
        }
    }

    private void ScrollRectIntoView(MasonryRect rect)
    {
        if (_viewport.Height <= 0)
        {
            return;
        }

        if (rect.Top < _offset.Y)
        {
            SetVerticalOffset(rect.Top);
        }
        else if (rect.Bottom > _offset.Y + _viewport.Height)
        {
            SetVerticalOffset(rect.Bottom - _viewport.Height);
        }
    }

    private void RecycleAll(UIElementCollection children, IItemContainerGenerator? generator)
    {
        if (children.Count == 0)
        {
            return;
        }

        var count = children.Count;
        RemoveInternalChildRange(0, count);
        if (generator is IRecyclingItemContainerGenerator recycling)
        {
            recycling.Recycle(new GeneratorPosition(0, 0), count);
        }
        else
        {
            generator?.Remove(new GeneratorPosition(0, 0), count);
        }
    }

    private UIElement? FindDirectChild(Visual visual)
    {
        DependencyObject? current = visual;
        while (current is not null)
        {
            var parent = VisualTreeHelper.GetParent(current);
            if (ReferenceEquals(parent, this))
            {
                return current as UIElement;
            }

            current = parent;
        }

        return null;
    }
}
