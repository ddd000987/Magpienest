using System.Windows;
using System.Windows.Threading;

namespace Magpienest.Plugins.Library.Browser;

/// <summary>
/// Ties a tile's thumbnail to the element (in a list container) that shows it: the element's Loaded,
/// Unloaded and DataContextChanged events attach and detach the tile.
/// </summary>
internal static class TileContainerHooks
{
    public static void Hook(FrameworkElement element)
    {
        element.Loaded += OnLoaded;
        element.Unloaded += OnUnloaded;
        element.DataContextChanged += OnDataContextChanged;
    }

    public static void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TileViewModel tile } element)
        {
            tile.Attach(element);
        }
    }

    public static void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TileViewModel tile } element)
        {
            // A recycled container can be removed and put back (with a new tile) before this event arrives:
            // only let go of the tile if the element is still out of the tree and still shows that tile.
            element.Dispatcher.BeginInvoke(() =>
            {
                if (!element.IsLoaded && ReferenceEquals(element.DataContext, tile))
                {
                    tile.Detach(element);
                }
            }, DispatcherPriority.Background);
        }
    }

    public static void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        (e.OldValue as TileViewModel)?.Detach(sender);
        if (sender is FrameworkElement { IsLoaded: true } && e.NewValue is TileViewModel tile)
        {
            tile.Attach(sender);
        }
    }
}
