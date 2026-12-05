using System.Diagnostics;
using Magpienest.Plugins.Library.Browser;
using Magpienest.Sdk;
using Magpienest.Sdk.Library;

namespace Magpienest.Plugins.Library.Tests;

public sealed class MasonryLayoutTests
{
    [Theory]
    [InlineData(100, 200, 8, 1)]   // narrower than one column -> 1
    [InlineData(200, 200, 8, 1)]   // exact fit for 1
    [InlineData(407, 200, 8, 1)]   // 1 px short of 2 columns (200 + 8 + 200 = 408)
    [InlineData(408, 200, 8, 2)]   // exact fit for 2
    [InlineData(615, 200, 8, 2)]   // 1 px short of 3 columns (616)
    [InlineData(616, 200, 8, 3)]   // exact fit for 3
    [InlineData(1050, 200, 8, 5)]  // 5*200 + 4*8 = 1032 <= 1050 < 1240
    public void ColumnCountMatchesAvailableWidthAndGap(double availableWidth, double columnWidth, double gap, int expected)
    {
        Assert.Equal(expected, MasonryLayout.ComputeColumnCount(availableWidth, columnWidth, gap));
    }

    [Fact]
    public void PlacesEachItemInShortestColumnAndBreaksTiesLeft()
    {
        // 3 columns of width 100, gap 8 -> width 316.
        // Item 0 (aspect 0.5 -> height 200): col 0 (tie 0,0,0 -> leftmost 0) -> col heights [200, 0, 0]
        // Item 1 (aspect 2.0 -> height 50):  col 1 (tie 0,0   -> leftmost 1) -> col heights [200, 50, 0]
        // Item 2 (aspect 1.0 -> height 100): col 2 (shortest 0)              -> col heights [200, 50, 100]
        // Item 3 (aspect 2.0 -> height 50):  col 1 (shortest 50)             -> col heights [200, 108, 100]
        // Item 4 (aspect 1.0 -> height 100): col 2 (shortest 100)            -> col heights [200, 108, 208]
        // Item 5 (aspect 1.0 -> height 100): col 1 (shortest 108)            -> col heights [200, 216, 208]
        // Item 6 (aspect 1.0 -> height 100): col 0 (shortest 200)            -> col heights [308, 216, 208]
        double?[] aspects = [0.5, 2.0, 1.0, 2.0, 1.0, 1.0, 1.0];

        var result = MasonryLayout.Compute(aspects, availableWidth: 316, columnWidth: 100, gap: 8, titleHeight: 0, chromePadding: 0);

        Assert.Equal(3, result.ColumnCount);
        Assert.Equal([0, 1, 2, 1, 2, 1, 0], result.Rects.Select(r => r.Column));
        Assert.Equal(0, result.Rects[0].Y);
        Assert.Equal(200, result.Rects[0].Height);
        Assert.Equal(0, result.Rects[1].Y);
        Assert.Equal(50, result.Rects[1].Height);
        Assert.Equal(58, result.Rects[3].Y); // 50 + 8 gap
        Assert.Equal(108, result.Rects[4].Y); // 100 + 8 gap
        Assert.Equal(308, result.TotalHeight);
    }

    [Fact]
    public void EqualHeightItemsTieBreakLeftToRight()
    {
        double?[] aspects = [1.0, 1.0, 1.0, 1.0, 1.0, 1.0];
        var result = MasonryLayout.Compute(aspects, availableWidth: 316, columnWidth: 100, gap: 8);

        Assert.Equal([0, 1, 2, 0, 1, 2], result.Rects.Select(r => r.Column));
        Assert.Equal([0, 0, 0, 1, 1, 1], result.Rects.Select(r => r.RowInColumn));
    }

    [Fact]
    public void UnknownAspectRatioBecomesSquareAndExtremesAreClamped()
    {
        double?[] aspects = [null, 0.0, -2.0, double.NaN, double.PositiveInfinity, 0.01, 20.0];
        var result = MasonryLayout.Compute(aspects, availableWidth: 100, columnWidth: 100, gap: 8);

        // null, 0, -2, NaN, +Inf -> aspect 1.0 -> height 100
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(100, result.Rects[i].Height);
        }

        // 0.01 clamped to 0.2 -> 100 / 0.2 = 500
        Assert.Equal(500, result.Rects[5].Height);
        // 20.0 clamped to 5.0 -> 100 / 5.0 = 20
        Assert.Equal(20, result.Rects[6].Height);
    }

    [Fact]
    public void TitleRowHeightAddedOnlyWhenAlwaysShown()
    {
        double?[] aspects = [1.0, 2.0];
        var hover = MasonryLayout.Compute(aspects, availableWidth: 208, columnWidth: 100, gap: 8, titleHeight: 0);
        var always = MasonryLayout.Compute(aspects, availableWidth: 208, columnWidth: 100, gap: 8, titleHeight: 26);
        var alwaysWithSubtitle = MasonryLayout.Compute(aspects, availableWidth: 208, columnWidth: 100, gap: 8, titleHeight: 44);

        Assert.Equal(100, hover.Rects[0].Height);
        Assert.Equal(50, hover.Rects[1].Height);
        Assert.Equal(126, always.Rects[0].Height);
        Assert.Equal(76, always.Rects[1].Height);
        Assert.Equal(144, alwaysWithSubtitle.Rects[0].Height);
        Assert.Equal(94, alwaysWithSubtitle.Rects[1].Height);
    }

    [Fact]
    public void FiftyThousandItemsLaidOutUnder100Ms()
    {
        const int count = 50_000;
        var aspects = new double?[count];
        for (var i = 0; i < count; i++)
        {
            aspects[i] = (i % 7) switch
            {
                0 => null,
                1 => 0.5,
                2 => 0.75,
                3 => 1.0,
                4 => 1.33,
                5 => 1.78,
                _ => 2.5,
            };
        }

        // Warm up JIT once on a tiny input.
        _ = MasonryLayout.Compute([1.0, 0.5], 1200, 200, 8);

        var sw = Stopwatch.StartNew();
        var result = MasonryLayout.Compute(aspects, availableWidth: 1400, columnWidth: 200, gap: 2, titleHeight: 24, chromePadding: 10);
        sw.Stop();

        Assert.Equal(count, result.Count);
        Assert.True(result.ColumnCount >= 6);
        Assert.True(sw.ElapsedMilliseconds < 100, $"Expected < 100 ms for {count} items, took {sw.ElapsedMilliseconds} ms.");

        // Also verify viewport query matches brute-force intersection.
        var visible = new List<int>();
        var top = result.TotalHeight * 0.5;
        var bottom = top + 900;
        result.GetVisibleIndices(top, bottom, visible);

        var expected = new List<int>();
        for (var i = 0; i < count; i++)
        {
            if (result.Rects[i].Bottom >= top && result.Rects[i].Top <= bottom)
            {
                expected.Add(i);
            }
        }

        Assert.Equal(expected, visible);
    }

    [Fact]
    public void KeyboardNavigationFollowsColumnGeometry()
    {
        // 3 columns:
        // col 0: [0 (y=0..200, cy=100), 6 (y=208..308, cy=258)]
        // col 1: [1 (y=0..50, cy=25),   3 (y=58..158, cy=108), 5 (y=166..266, cy=216)]
        // col 2: [2 (y=0..100, cy=50),  4 (y=108..208, cy=158)]
        double?[] aspects = [0.5, 2.0, 1.0, 1.0, 1.0, 1.0, 1.0];
        var layout = MasonryLayout.Compute(aspects, availableWidth: 316, columnWidth: 100, gap: 8);

        // Down / Up in column 0
        Assert.Equal(6, layout.Navigate(0, MasonryNavDirection.Down, 300));
        Assert.Equal(0, layout.Navigate(6, MasonryNavDirection.Up, 300));
        Assert.Equal(0, layout.Navigate(0, MasonryNavDirection.Up, 300)); // clamped at top

        // Right from item 0 (cy=100) -> nearest in col 1 is item 3 (cy=108)
        Assert.Equal(3, layout.Navigate(0, MasonryNavDirection.Right, 300));

        // Left from item 3 (cy=108) -> nearest in col 0 is item 0 (cy=100)
        Assert.Equal(0, layout.Navigate(3, MasonryNavDirection.Left, 300));

        // Home / End
        Assert.Equal(0, layout.Navigate(6, MasonryNavDirection.Home, 300));
        Assert.Equal(6, layout.Navigate(0, MasonryNavDirection.End, 300));

        // PageDown / PageUp in col 1
        Assert.Equal(5, layout.Navigate(1, MasonryNavDirection.PageDown, 200));
        Assert.Equal(1, layout.Navigate(5, MasonryNavDirection.PageUp, 200));
    }

    [Fact]
    public async Task LayoutPreferencePersistsPerKindAndUpdatesBrowserLive()
    {
        using var lib = new TestLibrary();
        var services = BrowserHarness.Services(lib.Service);
        var options = BrowserHarness.Options() with
        {
            ItemAspectRatio = _ => 1.5,
            Subtitle = _ => "sub",
        };
        services.Preferences.RegisterMasonryKind(options.Kind);

        using var vm = new BrowserViewModel(services, lib.Context, options);
        await vm.Initialization;

        Assert.True(vm.SupportsMasonry);
        Assert.False(vm.IsMasonry);
        Assert.Equal(10, BrowserViewModel.MasonryChromePadding);
        Assert.Equal(vm.TileWidth + 10, vm.MasonryColumnWidth);
        Assert.Equal(24 + 18, vm.MasonryTitleHeight);

        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        services.Preferences.SetMasonry(options.Kind, true);

        Assert.True(vm.IsMasonry);
        Assert.Equal(BrowserPreferences.LayoutMasonry, services.Config.Get(BrowserPreferences.LayoutKey(options.Kind), ""));
        Assert.Contains(nameof(BrowserViewModel.IsMasonry), changed);
        Assert.Contains(nameof(BrowserViewModel.ThumbnailRowHeight), changed);

        // Titles-on-hover removes the title rows in masonry too.
        services.Preferences.TitlesOnHover = true;
        Assert.Equal(0, vm.MasonryTitleHeight);

        // A kind without ItemAspectRatio never enters masonry mode.
        using var gridOnly = new BrowserViewModel(services, lib.Context, BrowserHarness.Options());
        await gridOnly.Initialization;
        Assert.False(gridOnly.SupportsMasonry);
        Assert.False(gridOnly.IsMasonry);
    }

    [Fact]
    public void SettingsViewModelListsOnlyMasonryCapableRegisteredKinds()
    {
        using var lib = new TestLibrary();
        var config = new MemoryConfig();
        var ctx = new SettingsTestContext(config, lib.Root);
        lib.Service.RegisterKind(lib.Context, new ItemKindDescriptor { Id = "illustration", DisplayNameKey = "Illustration.Kind" });
        lib.Service.RegisterKind(lib.Context, new ItemKindDescriptor { Id = "comic", DisplayNameKey = "Comic.Kind" });
        lib.Service.RegisterKind(lib.Context, new ItemKindDescriptor { Id = "custom", DisplayNameKey = "Custom.Kind" });

        var preferences = new BrowserPreferences(config);
        preferences.RegisterMasonryKind("custom");

        var settings = new LibrarySettingsViewModel(ctx, lib.Service, new NullThumbnails(), new FakeShell(), preferences);

        Assert.Equal(["illustration", "custom"], settings.GalleryLayouts.Select(r => r.KindId));

        var illus = settings.GalleryLayouts[0];
        Assert.False(illus.SelectedLayout.Value);
        illus.SelectedLayout = illus.LayoutModes.Single(m => m.Value);
        Assert.True(preferences.IsMasonry("illustration"));
        Assert.Equal("masonry", config.Get("browser.illustration.layout", ""));

        Assert.True(settings.HideUnreachable);
        settings.HideUnreachable = false;
        Assert.False(preferences.HideUnreachable);
        Assert.False(config.Get("browser.hideUnreachable", true));
    }

    [Fact]
    public async Task UnknownItemAspectFallsBackToLoadedThumbnailAndSurvivesDetachAndRecreate()
    {
        using var lib = new TestLibrary();
        var a = await lib.AddAsync("test", @"C:\x\alpha.png");
        var b = await lib.AddAsync("test", @"C:\x\beta.png");
        var tall = FakeThumbnails.SolidBitmap(200, 400);
        var thumbnails = new FakeThumbnails(item => item.Id == a.Id ? tall : null);
        var services = BrowserHarness.Services(lib.Service, thumbnails: thumbnails);
        var options = BrowserHarness.Options() with { ItemAspectRatio = _ => null };
        services.Preferences.RegisterMasonryKind(options.Kind);
        services.Preferences.SetMasonry(options.Kind, true);

        using var vm = new BrowserViewModel(services, lib.Context, options);
        await vm.Initialization;

        var tileA = vm.Items.Single(t => t.Id == a.Id);
        Assert.Null(tileA.AspectRatio);

        tileA.Attach(this);
        Assert.NotNull(tileA.Thumbnail);
        Assert.Equal(0.5, tileA.AspectRatio);

        // Detaching releases the thumbnail but keeps the discovered aspect ratio.
        tileA.Detach(this);
        Assert.Null(tileA.Thumbnail);
        Assert.Equal(0.5, tileA.AspectRatio);

        // Filtering out item A and clearing the filter recreates TileViewModel, reusing the cached aspect.
        vm.SearchText = "beta";
        await vm.PendingDebounce;
        Assert.Single(vm.Items, t => t.Id == b.Id);

        vm.SearchText = "";
        await vm.PendingDebounce;
        var recreatedA = vm.Items.Single(t => t.Id == a.Id);
        Assert.NotSame(tileA, recreatedA);
        Assert.Null(recreatedA.Thumbnail);
        Assert.Equal(0.5, recreatedA.AspectRatio);
    }

    [Fact]
    public async Task ThumbnailStaysWhileAnotherContainerStillShowsTheTile()
    {
        using var lib = new TestLibrary();
        await lib.AddAsync("test", @"C:\x\a.png");
        var thumbnails = new FakeThumbnails(_ => FakeThumbnails.SolidBitmap(200, 400));
        var services = BrowserHarness.Services(lib.Service, thumbnails: thumbnails);

        using var vm = new BrowserViewModel(services, lib.Context, BrowserHarness.Options());
        await vm.Initialization;
        var tile = Assert.Single(vm.Items);
        object oldContainer = new(), newContainer = new();

        // After a reload the new container takes the tile before the old one is unloaded.
        tile.Attach(oldContainer);
        tile.Attach(newContainer);
        tile.Detach(oldContainer);
        Assert.NotNull(tile.Thumbnail);

        // A repeated detach from the same container changes nothing; the last owner releases it.
        tile.Detach(oldContainer);
        Assert.NotNull(tile.Thumbnail);
        tile.Detach(newContainer);
        Assert.Null(tile.Thumbnail);
    }

    [Fact]
    public async Task ExplicitItemAspectRatioAlwaysWinsOverThumbnail()
    {
        using var lib = new TestLibrary();
        var item = await lib.AddAsync("test", @"C:\x\a.png");
        var tall = FakeThumbnails.SolidBitmap(200, 400);
        var thumbnails = new FakeThumbnails(_ => tall);
        var delay = new ManualDelay();
        var services = BrowserHarness.Services(lib.Service, delay: delay.Wait, thumbnails: thumbnails);
        var options = BrowserHarness.Options() with { ItemAspectRatio = _ => 1.5 };
        services.Preferences.RegisterMasonryKind(options.Kind);
        services.Preferences.SetMasonry(options.Kind, true);

        using var vm = new BrowserViewModel(services, lib.Context, options);
        await vm.Initialization;
        var initialVersion = vm.LayoutVersion;

        var tile = Assert.Single(vm.Items);
        Assert.Equal(1.5, tile.AspectRatio);

        tile.Attach(this);
        Assert.NotNull(tile.Thumbnail);
        Assert.Equal(1.5, tile.AspectRatio);
        Assert.Equal(0, delay.Count);
        Assert.Equal(initialVersion, vm.LayoutVersion);
    }

    [Fact]
    public async Task BurstOfThumbnailAspectChangesCoalescesIntoSingleLayoutVersionBump()
    {
        using var lib = new TestLibrary();
        for (var i = 0; i < 5; i++)
        {
            await lib.AddAsync("test", $@"C:\x\img{i}.png");
        }

        var tall = FakeThumbnails.SolidBitmap(200, 400);
        var thumbnails = new FakeThumbnails(_ => tall);
        var delay = new ManualDelay();
        var services = BrowserHarness.Services(lib.Service, delay: delay.Wait, thumbnails: thumbnails);
        var options = BrowserHarness.Options() with { ItemAspectRatio = _ => null };
        services.Preferences.RegisterMasonryKind(options.Kind);
        services.Preferences.SetMasonry(options.Kind, true);

        using var vm = new BrowserViewModel(services, lib.Context, options);
        await vm.Initialization;
        var versionBefore = vm.LayoutVersion;

        foreach (var tile in vm.Items)
        {
            tile.Attach(this);
            Assert.Equal(0.5, tile.AspectRatio);
        }

        Assert.Equal(5, delay.Count);
        Assert.Equal(versionBefore, vm.LayoutVersion);

        delay.ReleaseAll();
        await vm.PendingDebounce;

        Assert.Equal(versionBefore + 1, vm.LayoutVersion);
    }

    [Fact]
    public async Task GridModeDoesNotBumpLayoutVersionWhenThumbnailAspectsLoad()
    {
        using var lib = new TestLibrary();
        await lib.AddAsync("test", @"C:\x\a.png");
        var tall = FakeThumbnails.SolidBitmap(200, 400);
        var thumbnails = new FakeThumbnails(_ => tall);
        var delay = new ManualDelay();
        var services = BrowserHarness.Services(lib.Service, delay: delay.Wait, thumbnails: thumbnails);
        var options = BrowserHarness.Options() with { ItemAspectRatio = _ => null };
        services.Preferences.RegisterMasonryKind(options.Kind);

        using var vm = new BrowserViewModel(services, lib.Context, options);
        await vm.Initialization;
        Assert.False(vm.IsMasonry);
        var versionBefore = vm.LayoutVersion;

        var tile = Assert.Single(vm.Items);
        tile.Attach(this);
        Assert.Equal(0.5, tile.AspectRatio);
        Assert.Equal(0, delay.Count);
        Assert.Equal(versionBefore, vm.LayoutVersion);
    }

    [Fact]
    public void AnchorScrollOffsetKeepsTopmostVisibleItemStableWhenAboveItemsGrow()
    {
        // Single column (width 100, gap 8): 4 squares initially -> tops at 0, 108, 216, 324.
        var before = MasonryLayout.Compute([null, null, null, null], availableWidth: 100, columnWidth: 100, gap: 8);
        // Item 0 discovers aspect 0.5 -> height grows from 100 to 200 -> tops shift by +100 to 0, 208, 316, 424.
        var after = MasonryLayout.Compute([0.5, null, null, null], availableWidth: 100, columnWidth: 100, gap: 8);

        // Scrolled 14 px into item 2 (offset 230). After item 0 grows by 100 px, offset should move to 330.
        Assert.Equal(330, before.AnchorScrollOffset(after, 230));
        // At scroll top (0), offset stays at 0.
        Assert.Equal(0, before.AnchorScrollOffset(after, 0));
    }

    private sealed class SettingsTestContext(IPluginConfig config, string dir) : Magpienest.Sdk.IPluginContext
    {
        public Magpienest.Sdk.PluginManifest Manifest => throw new NotSupportedException();
        public string PluginDirectory => dir;
        public string DataDirectory => dir;
        public Magpienest.Sdk.IAppEnvironment Environment { get; } = new SettingsTestEnv(dir);
        public Magpienest.Sdk.ILog Log { get; } = new NullLog();
        public IPluginConfig Config { get; } = config;
        public Magpienest.Sdk.IUiDispatcher Ui => throw new NotSupportedException();
        public CancellationToken Deactivating => CancellationToken.None;
        public T Get<T>() where T : class => throw new NotSupportedException();
        public bool TryGet<T>([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out T? service) where T : class
        {
            service = null;
            return false;
        }
        public void Provide<T>(T implementation) where T : class => throw new NotSupportedException();
        public void On<TEvent>(Action<TEvent> handler) => throw new NotSupportedException();
        public void Emit<TEvent>(TEvent evt) => throw new NotSupportedException();
        public void Track(IDisposable effect) { }
        public void Track(Action undo) { }
    }

    private sealed class SettingsTestEnv(string dir) : IAppEnvironment
    {
        public Version AppVersion => new(0, 0, 0);
        public string AppDirectory => dir;
        public string DataDirectory => dir;
        public string CacheDirectory => dir;
        public IReadOnlyList<string> CommandLineArgs => [];
        public bool IsStarted => true;
        public void RequestShutdown(int exitCode = 0) { }
    }
}
