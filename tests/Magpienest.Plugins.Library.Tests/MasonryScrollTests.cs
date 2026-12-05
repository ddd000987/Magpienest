using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Magpienest.Plugins.Library.Browser;
using Magpienest.Sdk.Library;

namespace Magpienest.Plugins.Library.Tests;

/// <summary>A grid element that attaches tiles the way the browser's tile template does.</summary>
public sealed class HookedTileRoot : Grid
{
    public HookedTileRoot() => TileContainerHooks.Hook(this);
}

/// <summary>The masonry panel in a real, recycling ListBox, scrolled from top to bottom.</summary>
public sealed class MasonryScrollTests
{
    [Fact]
    public void EveryVisibleTileShowsItsThumbnailWhileScrollingDown() => RunOnSta(async () =>
    {
        var (lib, vm) = await CreateAsync(itemCount: 600);
        using var _ = lib;
        using var __ = vm;
        var (window, list) = Show(vm);
        try
        {
            await Idle();
            var failures = new List<string>();
            var scroll = FindChild<ScrollViewer>(list)!;
            for (var step = 0; step < 400 && scroll.VerticalOffset + scroll.ViewportHeight < scroll.ExtentHeight - 1; step++)
            {
                scroll.ScrollToVerticalOffset(scroll.VerticalOffset + 150);
                await Idle();
                CheckVisible(list, vm, failures, $"step {step}");
            }

            Assert.True(scroll.VerticalOffset > 1000, $"did not scroll far: {scroll.VerticalOffset}");

            // A library change reloads the list (as the size filler does), then the user scrolls back up.
            await vm.ReloadAllAsync();
            await Idle();
            CheckVisible(list, vm, failures, "after reload");
            for (var step = 0; step < 400 && scroll.VerticalOffset > 0; step++)
            {
                scroll.ScrollToVerticalOffset(scroll.VerticalOffset - 150);
                await Idle();
                CheckVisible(list, vm, failures, $"up {step}");
            }

            Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures.Take(20)));
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void MouseWheelDownMovesByMouseWheelDelta() => RunOnSta(async () =>
    {
        var (lib, vm) = await CreateAsync(itemCount: 120);
        using var _ = lib;
        using var __ = vm;
        var (window, list) = Show(vm);
        try
        {
            await Idle();
            var panel = FindChild<MasonryPanel>(list)!;
            Assert.Equal(0.0, panel.VerticalOffset, precision: 3);

            panel.MouseWheelDelta = 100.0;
            panel.MouseWheelDown();
            await Idle();
            Assert.Equal(100.0, panel.VerticalOffset, precision: 3);
        }
        finally
        {
            window.Close();
        }
    });

    private static void CheckVisible(ListBox list, BrowserViewModel vm, List<string> failures, string label)
    {
        var panel = FindChild<MasonryPanel>(list)!;
        var layout = panel.CurrentLayout;
        var top = panel.VerticalOffset;
        var bottom = top + panel.ViewportHeight;
        for (var i = 0; i < layout.Count; i++)
        {
            var r = layout.Rects[i];
            if (r.Bottom <= top || r.Top >= bottom)
            {
                continue;
            }

            var container = list.ItemContainerGenerator.ContainerFromIndex(i) as ListBoxItem;
            if (container is null)
            {
                failures.Add($"{label}: item {i} (top {r.Top:0}, offset {top:0}) has no container");
                continue;
            }

            if (VisualTreeHelper.GetParent(container) != panel)
            {
                failures.Add($"{label}: item {i} container is not in the panel");
                continue;
            }

            var shown = container.DataContext as TileViewModel;
            if (!ReferenceEquals(shown, vm.Items[i]))
            {
                failures.Add($"{label}: item {i} container shows another tile");
                continue;
            }

            if (shown!.Thumbnail is null)
            {
                failures.Add($"{label}: item {i} has no thumbnail");
                continue;
            }

            var origin = container.TranslatePoint(new Point(0, 0), panel);
            if (Math.Abs(origin.Y - (r.Top - top)) > 1)
            {
                failures.Add($"{label}: item {i} arranged at {origin.Y:0}, expected {r.Top - top:0}");
            }
        }
    }

    private static async Task<(TestLibrary Lib, BrowserViewModel Vm)> CreateAsync(int itemCount)
    {
        var lib = new TestLibrary();
        for (var i = 0; i < itemCount; i++)
        {
            await lib.AddAsync("test", $@"C:\x\img{i:0000}.png");
        }

        BitmapSource[] shapes =
        [
            FakeThumbnails.SolidBitmap(200, 300),
            FakeThumbnails.SolidBitmap(300, 200),
            FakeThumbnails.SolidBitmap(200, 500),
            FakeThumbnails.SolidBitmap(200, 200),
        ];
        var thumbnails = new FakeThumbnails(item => shapes[item.Id % shapes.Length]);
        var services = BrowserHarness.Services(lib.Service, thumbnails: thumbnails);
        var options = BrowserHarness.Options() with { ItemAspectRatio = _ => null };
        services.Preferences.RegisterMasonryKind(options.Kind);
        services.Preferences.SetMasonry(options.Kind, true);
        var vm = new BrowserViewModel(services, lib.Context, options);
        await vm.Initialization;
        return (lib, vm);
    }

    private static (Window Window, ListBox List) Show(BrowserViewModel vm)
    {
        var panel = new FrameworkElementFactory(typeof(MasonryPanel));
        panel.SetBinding(MasonryPanel.ColumnWidthProperty, new Binding(nameof(BrowserViewModel.MasonryColumnWidth)));
        panel.SetBinding(MasonryPanel.TitleHeightProperty, new Binding(nameof(BrowserViewModel.MasonryTitleHeight)));
        panel.SetBinding(MasonryPanel.LayoutVersionProperty, new Binding(nameof(BrowserViewModel.LayoutVersion)));
        panel.SetValue(MasonryPanel.GapProperty, 2.0);
        panel.SetValue(MasonryPanel.ChromePaddingProperty, 10.0);

        var root = new FrameworkElementFactory(typeof(HookedTileRoot));
        var image = new FrameworkElementFactory(typeof(Image));
        image.SetBinding(Image.SourceProperty, new Binding(nameof(TileViewModel.Thumbnail)));
        root.AppendChild(image);

        var list = new ListBox
        {
            DataContext = vm,
            ItemsPanel = new ItemsPanelTemplate(panel),
            ItemTemplate = new DataTemplate { VisualTree = root },
            Padding = new Thickness(8),
        };
        VirtualizingPanel.SetIsVirtualizing(list, true);
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        ScrollViewer.SetCanContentScroll(list, true);
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        list.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(BrowserViewModel.Items)));

        var window = new Window
        {
            Content = list,
            Width = 900,
            Height = 700,
            Left = -20000,
            Top = -20000,
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStyle = WindowStyle.None,
        };
        window.Show();
        return (window, list);
    }

    private static T? FindChild<T>(DependencyObject parent)
        where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found)
            {
                return found;
            }

            if (FindChild<T>(child) is { } deeper)
            {
                return deeper;
            }
        }

        return null;
    }

    private static async Task Idle()
    {
        for (var i = 0; i < 3; i++)
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }
    }

    private static void RunOnSta(Func<Task> body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    await body();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException(failure.ToString());
        }
    }
}
