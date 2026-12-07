using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Magpienest.Sdk.Library;
using Magpienest.Sdk.Localization;

namespace Magpienest.Plugins.Library.Browser;

/// <summary>The library browser view. Only view concerns live here: selection sync, scroll keeping, menus, keys.</summary>
internal sealed partial class BrowserView : UserControl
{
    private readonly BrowserViewModel _vm;
    private bool _syncingSelection;
    private ScrollViewer? _scroll;
    private int _selectionAnchorIndex = -1;

    public BrowserView(BrowserViewModel vm)
    {
        _vm = vm;

        // BAML resolves "assembly=VirtualizingWrapPanel" among already-loaded assemblies only; it never asks the
        // plugin's load context. Touching the type loads it into this plugin's context first.
        _ = typeof(WpfToolkit.Controls.VirtualizingWrapPanel).Assembly;
        InitializeComponent();
        DataContext = vm;
        vm.ItemsReplaced += OnItemsReplaced;
        PreviewKeyDown += OnPreviewKeyDown;
        if (vm.Items.Count > 0)
        {
            Tiles.ItemsSource = vm.Items;
        }
    }

    private ScrollViewer? Scroll => _scroll ??= FindChild<ScrollViewer>(Tiles);

    private void OnItemsReplaced(ItemsReplacedArgs e)
    {
        var scroll = Scroll;
        var old = Tiles.ItemsSource as IReadOnlyList<TileViewModel>;
        var perRow = 1;
        string? anchorKey = null;
        double anchorDelta = 0, oldOffset = 0;
        var rowHeight = Math.Max(1, _vm.CellHeight);
        var masonryMode = _vm.IsMasonry;
        if (e.PreserveScroll && scroll is not null && old is { Count: > 0 })
        {
            oldOffset = scroll.VerticalOffset;
            if (masonryMode && FindChild<MasonryPanel>(Tiles) is { } masonry)
            {
                if (masonry.GetScrollAnchor(old) is { } anchor)
                {
                    anchorKey = anchor.Key;
                    anchorDelta = anchor.Delta;
                }
            }
            else
            {
                perRow = Math.Max(1, (int)(scroll.ViewportWidth / Math.Max(1, _vm.CellWidth)));
                var topRow = (int)(oldOffset / rowHeight);
                anchorKey = old[Math.Min(topRow * perRow, old.Count - 1)].ScrollKey;
                anchorDelta = oldOffset - (topRow * rowHeight);
            }
        }

        _syncingSelection = true;
        try
        {
            Tiles.ItemsSource = e.Items;
            Tiles.SetSelection(e.Selected);
        }
        finally
        {
            _syncingSelection = false;
        }

        if (scroll is null)
        {
            return;
        }

        if (!e.PreserveScroll)
        {
            scroll.ScrollToTop();
            return;
        }

        if (anchorKey is not { } key)
        {
            return;
        }

        var matchIndex = -1;
        for (var i = 0; i < e.Items.Count; i++)
        {
            if (string.Equals(e.Items[i].ScrollKey, key, StringComparison.OrdinalIgnoreCase))
            {
                matchIndex = i;
                break;
            }
        }

        if (masonryMode)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                var target = oldOffset;
                if (matchIndex >= 0 && FindChild<MasonryPanel>(Tiles) is { } panel && panel.GetItemTop(matchIndex) is { } top)
                {
                    target = top + anchorDelta;
                }

                scroll.ScrollToVerticalOffset(target);
            });
            return;
        }

        var gridTarget = matchIndex >= 0 ? (matchIndex / perRow * rowHeight) + anchorDelta : oldOffset;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => scroll.ScrollToVerticalOffset(gridTarget));
    }

    private TileViewModel? CurrentTile() =>
        (Keyboard.FocusedElement as ListBoxItem)?.DataContext as TileViewModel ?? Tiles.SelectedItem as TileViewModel;

    // ---- keyboard ------------------------------------------------------------------------------

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (_vm.IsFolderView && e.Key == Key.System && e.SystemKey == Key.Up && Keyboard.Modifiers == ModifierKeys.Alt)
        {
            if (_vm.CanGoUp)
            {
                _vm.NavigateUpCommand.Execute(null);
            }

            e.Handled = true;
        }
        else if (_vm.IsFolderView && e.Key == Key.Back && Keyboard.Modifiers == ModifierKeys.None
                 && Keyboard.FocusedElement is not System.Windows.Controls.Primitives.TextBoxBase)
        {
            if (_vm.CanGoUp)
            {
                _vm.NavigateUpCommand.Execute(null);
            }

            e.Handled = true;
        }
    }

    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && SearchBox.Text.Length > 0)
        {
            _vm.ClearSearchCommand.Execute(null);
            e.Handled = true;
        }
    }
    private void Tiles_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None && CurrentTile() is { } tile)
        {
            _ = _vm.OpenAsync(tile);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && Keyboard.Modifiers == ModifierKeys.None && _vm.SelectedTiles.Any(t => !t.IsFolder))
        {
            _vm.RemoveSelectedCommand.Execute(null);
            e.Handled = true;
        }
        else if (_vm.IsMasonry && TryMapMasonryNavKey(e.Key, out var direction))
        {
            HandleMasonryNavigation(direction, e);
        }
    }

    private static bool TryMapMasonryNavKey(Key key, out MasonryNavDirection direction)
    {
        switch (key)
        {
            case Key.Up: direction = MasonryNavDirection.Up; return true;
            case Key.Down: direction = MasonryNavDirection.Down; return true;
            case Key.Left: direction = MasonryNavDirection.Left; return true;
            case Key.Right: direction = MasonryNavDirection.Right; return true;
            case Key.Home: direction = MasonryNavDirection.Home; return true;
            case Key.End: direction = MasonryNavDirection.End; return true;
            case Key.PageUp: direction = MasonryNavDirection.PageUp; return true;
            case Key.PageDown: direction = MasonryNavDirection.PageDown; return true;
            default: direction = default; return false;
        }
    }

    private void HandleMasonryNavigation(MasonryNavDirection direction, KeyEventArgs e)
    {
        var items = _vm.Items;
        if (items.Count == 0 || FindChild<MasonryPanel>(Tiles) is not { } masonry)
        {
            return;
        }

        var currentTile = CurrentTile();
        var currentIndex = currentTile is null ? -1 : IndexOfTile(items, currentTile);
        var targetIndex = currentIndex < 0
            ? (direction is MasonryNavDirection.End ? items.Count - 1 : 0)
            : masonry.Navigate(currentIndex, direction);
        if (targetIndex < 0 || targetIndex >= items.Count)
        {
            return;
        }

        var modifiers = Keyboard.Modifiers;
        var shift = (modifiers & ModifierKeys.Shift) != 0;
        var ctrl = (modifiers & ModifierKeys.Control) != 0;
        var targetTile = items[targetIndex];

        if (shift)
        {
            var anchor = _selectionAnchorIndex >= 0 && _selectionAnchorIndex < items.Count
                ? _selectionAnchorIndex
                : Math.Max(0, currentIndex);
            _selectionAnchorIndex = anchor;
            var start = Math.Min(anchor, targetIndex);
            var end = Math.Max(anchor, targetIndex);
            var selected = new List<TileViewModel>(end - start + 1);
            if (ctrl)
            {
                var existing = new HashSet<TileViewModel>(Tiles.SelectedItems.Cast<TileViewModel>());
                selected.AddRange(existing);
                for (var i = start; i <= end; i++)
                {
                    if (existing.Add(items[i]))
                    {
                        selected.Add(items[i]);
                    }
                }
            }
            else
            {
                for (var i = start; i <= end; i++)
                {
                    selected.Add(items[i]);
                }
            }

            Tiles.SetSelection(selected);
        }
        else if (!ctrl)
        {
            _selectionAnchorIndex = targetIndex;
            Tiles.SetSelection([targetTile]);
        }

        Tiles.ScrollIntoView(targetTile);
        Tiles.UpdateLayout();
        if (Tiles.ItemContainerGenerator.ContainerFromIndex(targetIndex) is ListBoxItem container)
        {
            container.Focus();
        }
        else
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                (Tiles.ItemContainerGenerator.ContainerFromIndex(targetIndex) as ListBoxItem)?.Focus());
        }

        e.Handled = true;
    }

    private static int IndexOfTile(IReadOnlyList<TileViewModel> items, TileViewModel tile)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (ReferenceEquals(items[i], tile))
            {
                return i;
            }
        }

        return -1;
    }

    // ---- grid ----------------------------------------------------------------------------------

    private void Tiles_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingSelection)
        {
            var selected = Tiles.SelectedItems.Cast<TileViewModel>().ToList();
            if (selected.Count == 1)
            {
                _selectionAnchorIndex = IndexOfTile(_vm.Items, selected[0]);
            }
            else if (selected.Count == 0)
            {
                _selectionAnchorIndex = -1;
            }

            _vm.SetSelection(selected);
        }
    }

    private void Tile_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && sender is ListBoxItem { DataContext: TileViewModel tile })
        {
            _ = _vm.OpenAsync(tile);
            e.Handled = true;
        }
    }

    private void Tile_Loaded(object sender, RoutedEventArgs e) => TileContainerHooks.OnLoaded(sender, e);

    private void Tile_Unloaded(object sender, RoutedEventArgs e) => TileContainerHooks.OnUnloaded(sender, e);

    private void Tile_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_vm.Options.TileHovered is { } hovered && sender is FrameworkElement { DataContext: TileViewModel { IsFolder: false } tile } element)
        {
            hovered(element, tile.Item);
        }
    }

    private void Tile_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        TileContainerHooks.OnDataContextChanged(sender, e);

    private void FoldersButton_Click(object sender, RoutedEventArgs e)
    {
        if (FoldersButton.ContextMenu is { } menu)
        {
            menu.PlacementTarget = FoldersButton;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.DataContext = _vm;
            menu.IsOpen = true;
        }
    }

    /// <summary>Right-click on a folder (not "All"): edit its tags and rating without selecting it.</summary>
    // ---- folder pane ---------------------------------------------------------------------------

    /// <summary>Room kept free at the right of a folder header (vertical scroll bar, padding).</summary>
    private const double FolderHeaderSlack = 20;

    private readonly HashSet<FrameworkElement> _folderHeaders = [];

    private void FolderHeader_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement header)
        {
            _folderHeaders.Add(header);
            FitFolderHeader(header);
            Dispatcher.BeginInvoke(() => FitFolderHeader(header), DispatcherPriority.Loaded);
        }
    }

    private void FolderHeader_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement header)
        {
            _folderHeaders.Remove(header);
        }
    }

    private void Folders_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        foreach (var header in _folderHeaders)
        {
            FitFolderHeader(header);
        }
    }

    /// <summary>Limits a header to the tree's width minus its indent, so a long name is cut instead of widening the tree.</summary>
    private void FitFolderHeader(FrameworkElement header)
    {
        if (!header.IsLoaded || !Folders.IsAncestorOf(header))
        {
            return;
        }

        var left = header.TransformToAncestor(Folders).Transform(default).X;
        header.MaxWidth = Math.Max(40, Folders.ActualWidth - left - FolderHeaderSlack);
    }

    private void FolderPaneEdge_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e) =>
        _vm.ResizeFolderPane(_vm.FolderPaneWidth + e.HorizontalChange, save: false);

    private void FolderPaneEdge_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e) =>
        _vm.ResizeFolderPane(_vm.FolderPaneWidth, save: true);

    private void Folders_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var container = e.OriginalSource as DependencyObject;
        while (container is not null and not TreeViewItem)
        {
            container = container is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(container)
                : LogicalTreeHelper.GetParent(container);
        }

        if (container is not TreeViewItem { DataContext: FolderNode { IsRoot: false } node })
        {
            e.Handled = true;
            return;
        }

        FolderMenu.Items.Clear();
        FolderMenu.Items.Add(Item("Library.Folder.EditLabels", "", () => _vm.EditFolderLabelsCommand.Execute(node)));
    }

    private void Tiles_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var clicked = FindTileAtSource(e.OriginalSource as DependencyObject) ?? CurrentTile();
        if (clicked is { IsFolder: true, FolderPath: { } folderPath })
        {
            TileMenu.Items.Clear();
            if (clicked.HasCustomCover)
            {
                TileMenu.Items.Add(Item("Library.Folder.UseAutomaticCover", null, () => _ = _vm.SetFolderCoverAsync(folderPath, null)));
            }

            TileMenu.Items.Add(Item("Library.Folder.EditLabels", "", () => _ = _vm.EditFolderLabelsByPathAsync(folderPath)));
            TileMenu.Items.Add(Item("Library.Folder.OpenInExplorer", "", () => _vm.OpenFolderInExplorer(folderPath)));
            return;
        }

        var selectedPictures = _vm.SelectedTiles.Where(t => !t.IsFolder).ToList();
        if (selectedPictures.Count == 0)
        {
            e.Handled = true;
            return;
        }

        TileMenu.Items.Clear();
        var current = clicked is { IsFolder: false } ? clicked : selectedPictures[0];
        TileMenu.Items.Add(Item("Library.Menu.Open", "", () => _ = _vm.OpenAsync(current), "Enter"));
        TileMenu.Items.Add(Item("Library.Menu.ShowInExplorer", "", () => _vm.ShowInExplorerCommand.Execute(null)));

        if (_vm.SupportsFolderView && selectedPictures.Count == 1 && !current.IsMissing)
        {
            var targets = _vm.GetCoverTargetFolders(current.Item);
            if (targets.Count > 0)
            {
                var setCover = Item("Library.Menu.SetFolderCover", "", null);
                foreach (var (name, path, isCurrent) in targets)
                {
                    var targetPath = path;
                    var entry = new MenuItem
                    {
                        Header = name,
                        ToolTip = targetPath,
                        IsCheckable = true,
                        IsChecked = isCurrent,
                    };
                    entry.Click += (_, _) => _ = _vm.SetFolderCoverAsync(targetPath, current.Item.Path);
                    setCover.Items.Add(entry);
                }

                TileMenu.Items.Add(setCover);
            }
        }

        TileMenu.Items.Add(new Separator());

        var allFavorite = _vm.SelectionIsAllFavorite;
        var favorite = Item("Library.Menu.Favorite", null, () => _vm.SetFavoriteCommand.Execute(!allFavorite));
        favorite.IsCheckable = true;
        favorite.IsChecked = allFavorite;
        TileMenu.Items.Add(favorite);

        var rating = Item("Library.Menu.Rating", "", null);
        for (var stars = 0; stars <= 5; stars++)
        {
            var value = stars;
            var entry = new MenuItem
            {
                Header = stars == 0 ? Loc.Get("Library.Rating.None") : new string('★', stars) + new string('☆', 5 - stars),
                IsCheckable = true,
                IsChecked = selectedPictures.All(t => t.Item.Rating == value),
            };
            entry.Click += (_, _) => _vm.SetRatingCommand.Execute(value);
            rating.Items.Add(entry);
        }

        TileMenu.Items.Add(rating);

        if (_vm.ShowStatus)
        {
            var status = Item("Library.Menu.Status", null, null);
            foreach (var value in Enum.GetValues<ItemStatus>())
            {
                var entry = new MenuItem
                {
                    Header = Loc.Get($"Library.Status.{value}"),
                    IsCheckable = true,
                    IsChecked = selectedPictures.All(t => t.Item.Status == value),
                };
                entry.Click += (_, _) => _vm.SetStatusCommand.Execute(value);
                status.Items.Add(entry);
            }

            TileMenu.Items.Add(status);
        }

        TileMenu.Items.Add(Item("Library.Menu.EditTags", "", () => _vm.EditTagsCommand.Execute(null)));

        var commands = _vm.ApplicableCommands();
        if (commands.Count > 0)
        {
            TileMenu.Items.Add(new Separator());
            foreach (var command in commands)
            {
                TileMenu.Items.Add(Item(command.TitleKey, command.Glyph, () => _vm.RunCommandCommand.Execute(command)));
            }
        }

        TileMenu.Items.Add(new Separator());
        TileMenu.Items.Add(Item("Library.Menu.Remove", "", () => _vm.RemoveSelectedCommand.Execute(null), "Del"));
    }

    private static TileViewModel? FindTileAtSource(DependencyObject? source)
    {
        var current = source;
        while (current is not null and not ListBoxItem)
        {
            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return (current as ListBoxItem)?.DataContext as TileViewModel;
    }

    private MenuItem Item(string key, string? glyph, Action? click, string? gesture = null)
    {
        var item = new MenuItem { Header = Loc.Get(key), InputGestureText = gesture ?? "" };
        if (glyph is not null)
        {
            item.Icon = new TextBlock { Text = glyph, Style = (Style)Resources["Glyph"], FontSize = 14 };
        }

        if (click is not null)
        {
            item.Click += (_, _) => click();
        }

        return item;
    }

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
            {
                return match;
            }

            if (FindChild<T>(child) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}

/// <summary>A list box whose selection can be replaced in one batch (thousands of items without per-item events).</summary>
internal sealed class TileListBox : ListBox
{
    public void SetSelection(IReadOnlyList<TileViewModel> tiles)
    {
        if (tiles.Count == 0)
        {
            UnselectAll();
            return;
        }

        SetSelectedItems(tiles);
    }
}
