namespace Magpienest.Plugins.Library.Browser;

/// <summary>Positioned rectangle of one item in a masonry layout.</summary>
/// <param name="X">Left coordinate in layout space.</param>
/// <param name="Y">Top coordinate in layout space.</param>
/// <param name="Width">Container width.</param>
/// <param name="Height">Container height.</param>
/// <param name="Column">Zero-based column index.</param>
/// <param name="RowInColumn">Zero-based position within <see cref="Column"/>.</param>
internal readonly record struct MasonryRect(double X, double Y, double Width, double Height, int Column, int RowInColumn)
{
    public double Top => Y;

    public double Bottom => Y + Height;

    public double CenterY => Y + (Height / 2.0);
}

/// <summary>Keyboard navigation directions in masonry layout.</summary>
internal enum MasonryNavDirection
{
    Up,
    Down,
    Left,
    Right,
    Home,
    End,
    PageUp,
    PageDown,
}

/// <summary>Cached result of <see cref="MasonryLayout.Compute(int, Func{int, double?}, double, double, double, double, double)"/>.</summary>
internal sealed class MasonryLayoutResult
{
    public static readonly MasonryLayoutResult Empty = new([], [], 1, 0, 0, 0, 0, 0);

    public MasonryLayoutResult(
        MasonryRect[] rects,
        int[][] columns,
        int columnCount,
        double columnWidth,
        double gap,
        double leftOffset,
        double totalWidth,
        double totalHeight)
    {
        Rects = rects;
        Columns = columns;
        ColumnCount = columnCount;
        ColumnWidth = columnWidth;
        Gap = gap;
        LeftOffset = leftOffset;
        TotalWidth = totalWidth;
        TotalHeight = totalHeight;
    }

    public MasonryRect[] Rects { get; }

    public int[][] Columns { get; }

    public int Count => Rects.Length;

    public int ColumnCount { get; }

    public double ColumnWidth { get; }

    public double Gap { get; }

    public double LeftOffset { get; }

    public double TotalWidth { get; }

    public double TotalHeight { get; }

    /// <summary>
    /// Populates <paramref name="results"/> with all item indices whose rectangles intersect
    /// [<paramref name="top"/>, <paramref name="bottom"/>], sorted in ascending index order.
    /// Runs in O(columns * log(N / columns) + visible).
    /// </summary>
    public void GetVisibleIndices(double top, double bottom, List<int> results)
    {
        results.Clear();
        if (Rects.Length == 0 || bottom < 0 || top > TotalHeight)
        {
            return;
        }

        for (var c = 0; c < Columns.Length; c++)
        {
            var col = Columns[c];
            if (col.Length == 0)
            {
                continue;
            }

            // Binary search for the first item in this column with Bottom >= top.
            var lo = 0;
            var hi = col.Length;
            while (lo < hi)
            {
                var mid = lo + ((hi - lo) >> 1);
                if (Rects[col[mid]].Bottom < top)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            for (var p = lo; p < col.Length; p++)
            {
                var idx = col[p];
                if (Rects[idx].Top > bottom)
                {
                    break;
                }

                results.Add(idx);
            }
        }

        results.Sort();
    }

    /// <summary>Returns the topmost visible item index at vertical offset <paramref name="y"/>, or -1 if empty.</summary>
    public int FindTopmostIndexAt(double y)
    {
        if (Rects.Length == 0)
        {
            return -1;
        }

        var bestIndex = -1;
        var bestTop = double.PositiveInfinity;
        for (var c = 0; c < Columns.Length; c++)
        {
            var col = Columns[c];
            if (col.Length == 0)
            {
                continue;
            }

            var lo = 0;
            var hi = col.Length;
            while (lo < hi)
            {
                var mid = lo + ((hi - lo) >> 1);
                if (Rects[col[mid]].Bottom <= y)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            if (lo < col.Length)
            {
                var idx = col[lo];
                var top = Rects[idx].Top;
                if (top < bestTop)
                {
                    bestTop = top;
                    bestIndex = idx;
                }
            }
        }

        return bestIndex >= 0 ? bestIndex : Rects.Length - 1;
    }

    /// <summary>
    /// Computes the vertical scroll offset in <paramref name="next"/> that keeps the topmost visible item
    /// from this layout at the same distance from the viewport top.
    /// </summary>
    public double AnchorScrollOffset(MasonryLayoutResult next, double currentOffset)
    {
        if (currentOffset <= 0 || Rects.Length == 0 || next.Rects.Length != Rects.Length)
        {
            return currentOffset;
        }

        var anchorIndex = FindTopmostIndexAt(currentOffset);
        if (anchorIndex < 0 || anchorIndex >= next.Rects.Length)
        {
            return currentOffset;
        }

        var delta = currentOffset - Rects[anchorIndex].Top;
        return Math.Max(0.0, next.Rects[anchorIndex].Top + delta);
    }

    /// <summary>Computes the next item index for keyboard navigation in masonry geometry.</summary>
    public int Navigate(int currentIndex, MasonryNavDirection direction, double viewportHeight)
    {
        if (Rects.Length == 0)
        {
            return -1;
        }

        currentIndex = Math.Clamp(currentIndex, 0, Rects.Length - 1);
        var current = Rects[currentIndex];
        var col = Columns[current.Column];

        return direction switch
        {
            MasonryNavDirection.Home => 0,
            MasonryNavDirection.End => Rects.Length - 1,
            MasonryNavDirection.Up => current.RowInColumn > 0 ? col[current.RowInColumn - 1] : currentIndex,
            MasonryNavDirection.Down => current.RowInColumn + 1 < col.Length ? col[current.RowInColumn + 1] : currentIndex,
            MasonryNavDirection.Left => current.Column > 0
                ? FindNearestByCenterY(Columns[current.Column - 1], current.CenterY)
                : currentIndex,
            MasonryNavDirection.Right => current.Column + 1 < Columns.Length && Columns[current.Column + 1].Length > 0
                ? FindNearestByCenterY(Columns[current.Column + 1], current.CenterY)
                : currentIndex,
            MasonryNavDirection.PageUp => NavigatePage(col, current.RowInColumn, current.CenterY - Math.Max(1.0, viewportHeight), up: true),
            MasonryNavDirection.PageDown => NavigatePage(col, current.RowInColumn, current.CenterY + Math.Max(1.0, viewportHeight), up: false),
            _ => currentIndex,
        };
    }

    private int NavigatePage(int[] col, int currentRow, double targetY, bool up)
    {
        var nearest = FindNearestByCenterY(col, targetY);
        if (nearest != col[currentRow])
        {
            return nearest;
        }

        if (up)
        {
            return currentRow > 0 ? col[currentRow - 1] : col[0];
        }

        return currentRow + 1 < col.Length ? col[currentRow + 1] : col[^1];
    }

    private int FindNearestByCenterY(int[] col, double targetY)
    {
        if (col.Length == 0)
        {
            return -1;
        }

        var lo = 0;
        var hi = col.Length - 1;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (Rects[col[mid]].CenterY < targetY)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        var candidate = col[lo];
        if (lo > 0)
        {
            var prev = col[lo - 1];
            if (Math.Abs(Rects[prev].CenterY - targetY) <= Math.Abs(Rects[candidate].CenterY - targetY))
            {
                return prev;
            }
        }

        return candidate;
    }
}

/// <summary>Pure masonry layout calculator (no WPF dependencies).</summary>
internal static class MasonryLayout
{
    /// <summary>Default horizontal and vertical gap between tiles in DIPs.</summary>
    public const double DefaultGap = 8.0;

    /// <summary>Minimum allowed picture aspect ratio (width / height) so extreme strips stay usable.</summary>
    public const double MinAspectRatio = 0.2;

    /// <summary>Maximum allowed picture aspect ratio (width / height) so extreme panoramas stay usable.</summary>
    public const double MaxAspectRatio = 5.0;

    /// <summary>Computes how many columns of <paramref name="columnWidth"/> fit in <paramref name="availableWidth"/>.</summary>
    public static int ComputeColumnCount(double availableWidth, double columnWidth, double gap = DefaultGap)
    {
        if (columnWidth <= 0 || double.IsNaN(availableWidth) || double.IsInfinity(availableWidth) || availableWidth <= 0)
        {
            return 1;
        }

        var step = columnWidth + Math.Max(0, gap);
        return Math.Max(1, (int)Math.Floor((availableWidth + Math.Max(0, gap)) / step));
    }

    /// <summary>Normalizes an item's aspect ratio: unknown or non-positive becomes square (1.0), then clamped to [0.2, 5].</summary>
    public static double ClampAspectRatio(double? aspectRatio)
    {
        if (aspectRatio is not { } r || double.IsNaN(r) || double.IsInfinity(r) || r <= 0)
        {
            return 1.0;
        }

        return Math.Clamp(r, MinAspectRatio, MaxAspectRatio);
    }

    /// <summary>Computes the masonry layout for a list of item aspect ratios.</summary>
    public static MasonryLayoutResult Compute(
        IReadOnlyList<double?> aspectRatios,
        double availableWidth,
        double columnWidth,
        double gap = DefaultGap,
        double titleHeight = 0,
        double chromePadding = 0)
    {
        ArgumentNullException.ThrowIfNull(aspectRatios);
        return Compute(aspectRatios.Count, i => aspectRatios[i], availableWidth, columnWidth, gap, titleHeight, chromePadding);
    }

    /// <summary>
    /// Computes the masonry layout for <paramref name="count"/> items. Each item is placed in the currently
    /// shortest column (ties go to the leftmost column).
    /// </summary>
    public static MasonryLayoutResult Compute(
        int count,
        Func<int, double?> aspectAt,
        double availableWidth,
        double columnWidth,
        double gap = DefaultGap,
        double titleHeight = 0,
        double chromePadding = 0)
    {
        ArgumentNullException.ThrowIfNull(aspectAt);
        var effectiveColumnWidth = Math.Max(1.0, columnWidth);
        var effectiveGap = Math.Max(0.0, gap);
        var effectiveTitleHeight = Math.Max(0.0, titleHeight);
        var effectiveChrome = Math.Max(0.0, chromePadding);
        var pictureWidth = Math.Max(1.0, effectiveColumnWidth - effectiveChrome);

        var columnCount = ComputeColumnCount(availableWidth, effectiveColumnWidth, effectiveGap);
        var contentWidth = (columnCount * effectiveColumnWidth) + ((columnCount - 1) * effectiveGap);
        var leftOffset = !double.IsInfinity(availableWidth) && availableWidth > contentWidth
            ? Math.Floor((availableWidth - contentWidth) / 2.0)
            : 0.0;

        if (count <= 0)
        {
            return new MasonryLayoutResult([], new int[columnCount][], columnCount, effectiveColumnWidth, effectiveGap, leftOffset, contentWidth, 0);
        }

        var rects = new MasonryRect[count];
        var columnHeights = new double[columnCount];
        var columnLists = new List<int>[columnCount];
        var initialCapacity = Math.Max(4, (count / columnCount) + 1);
        for (var c = 0; c < columnCount; c++)
        {
            columnLists[c] = new List<int>(initialCapacity);
        }

        for (var i = 0; i < count; i++)
        {
            var shortest = 0;
            var minHeight = columnHeights[0];
            for (var c = 1; c < columnCount; c++)
            {
                if (columnHeights[c] < minHeight)
                {
                    minHeight = columnHeights[c];
                    shortest = c;
                }
            }

            var aspect = ClampAspectRatio(aspectAt(i));
            var pictureHeight = Math.Round(pictureWidth / aspect);
            var itemHeight = effectiveChrome + pictureHeight + effectiveTitleHeight;

            var y = minHeight > 0 ? minHeight + effectiveGap : 0.0;
            var x = leftOffset + (shortest * (effectiveColumnWidth + effectiveGap));
            var rowInColumn = columnLists[shortest].Count;

            rects[i] = new MasonryRect(x, y, effectiveColumnWidth, itemHeight, shortest, rowInColumn);
            columnLists[shortest].Add(i);
            columnHeights[shortest] = y + itemHeight;
        }

        var totalHeight = 0.0;
        var columns = new int[columnCount][];
        for (var c = 0; c < columnCount; c++)
        {
            if (columnHeights[c] > totalHeight)
            {
                totalHeight = columnHeights[c];
            }

            columns[c] = [.. columnLists[c]];
        }

        var totalWidth = Math.Max(contentWidth, double.IsInfinity(availableWidth) ? contentWidth : availableWidth);
        return new MasonryLayoutResult(rects, columns, columnCount, effectiveColumnWidth, effectiveGap, leftOffset, totalWidth, totalHeight);
    }
}
