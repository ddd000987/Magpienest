using Magpienest.Plugins.Library.Browser;
using Magpienest.Sdk.Library;

namespace Magpienest.Plugins.Library.Tests;

/// <summary>Unit tests for <see cref="FolderViewGrouper"/> and folder-view behaviour in <see cref="BrowserViewModel"/>.</summary>
public sealed class FolderViewGrouperTests
{
    private static LibraryItem MakeItem(long id, string path, bool isMissing = false)
    {
        var normalized = LibraryRules.NormalizePath(path);
        return new LibraryItem
        {
            Id = id,
            Kind = "illustration",
            Path = normalized,
            Directory = LibraryRules.DirectoryOf(normalized),
            Title = Path.GetFileNameWithoutExtension(normalized),
            IsMissing = isMissing,
        };
    }

    [Fact]
    public void NestedFoldersGroupAtEachLevelWithDirectItemsOnlyInPictures()
    {
        var source = @"C:\Library";
        var items = new[]
        {
            MakeItem(1, @"C:\Library\loose.png"),
            MakeItem(2, @"C:\Library\ArtistA\Work2\p2.png"),
            MakeItem(3, @"C:\Library\ArtistA\Work1\p1.png"),
            MakeItem(4, @"C:\Library\ArtistA\Work1\Bonus\b1.png"),
            MakeItem(5, @"C:\Library\ArtistA\sketch.png"),
        };

        // Level 1: inside C:\Library -> ArtistA card + loose.png direct item
        var level1 = FolderViewGrouper.Group(source, [source], items);
        var artist = Assert.Single(level1.Folders);
        Assert.Equal("ArtistA", artist.Name);
        Assert.Equal(@"C:\Library\ArtistA", artist.Path);
        Assert.Equal(2, artist.SubfolderCount); // Work1, Work2 (direct child folders only, not Bonus)
        Assert.Equal(4, artist.ItemCount);      // all 4 items below ArtistA
        Assert.Equal([1L], level1.DirectItems.Select(i => i.Id));

        // Level 2: inside C:\Library\ArtistA -> Work1, Work2 cards + sketch.png direct item
        var level2 = FolderViewGrouper.Group(@"C:\Library\ArtistA", [source], items);
        Assert.Equal(["Work1", "Work2"], level2.Folders.Select(f => f.Name));
        Assert.Equal(1, level2.Folders[0].SubfolderCount); // Bonus
        Assert.Equal(2, level2.Folders[0].ItemCount);      // p1 + b1
        Assert.Equal(0, level2.Folders[1].SubfolderCount);
        Assert.Equal(1, level2.Folders[1].ItemCount);
        Assert.Equal([5L], level2.DirectItems.Select(i => i.Id));

        // Level 3: inside C:\Library\ArtistA\Work1 -> Bonus card + p1.png direct item
        var level3 = FolderViewGrouper.Group(@"C:\Library\ArtistA\Work1", [source], items);
        var bonus = Assert.Single(level3.Folders);
        Assert.Equal("Bonus", bonus.Name);
        Assert.Equal(0, bonus.SubfolderCount);
        Assert.Equal(1, bonus.ItemCount);
        Assert.Equal([3L], level3.DirectItems.Select(i => i.Id));
    }

    [Fact]
    public void ArtistFolderWithNoDirectPicturesGetsDeepCoverInNaturalFolderAndNameOrder()
    {
        var source = @"C:\Library";
        // Supplied out of order: Work10 before Work2, p10 before p2.
        var items = new[]
        {
            MakeItem(1, @"C:\Library\ArtistA\Work10\p1.png"),
            MakeItem(2, @"C:\Library\ArtistA\Work2\p10.png"),
            MakeItem(3, @"C:\Library\ArtistA\Work2\p2.png"),
        };

        var result = FolderViewGrouper.Group(source, [source], items);
        var artist = Assert.Single(result.Folders);
        Assert.Equal(3L, artist.CoverItem.Id); // Work2\p2.png wins over Work2\p10.png and Work10\p1.png
        Assert.False(artist.HasCustomCover);
    }

    [Fact]
    public void CustomCoverUsedWhenPresentAndFallsBackWhenMissingOrAbsent()
    {
        var source = @"C:\Library";
        var p1 = MakeItem(1, @"C:\Library\ArtistA\Work1\01.png");
        var p2 = MakeItem(2, @"C:\Library\ArtistA\Work2\99.png");
        var pMissing = MakeItem(3, @"C:\Library\ArtistA\Work2\gone.png", isMissing: true);

        // Present custom cover wins over automatic cover (p1)
        var labelsPresent = new Dictionary<string, FolderLabels>(StringComparer.OrdinalIgnoreCase)
        {
            [@"C:\Library\ArtistA"] = new(@"C:\Library\ArtistA", 4, ["fav"], p2.Path),
        };
        var withCustom = FolderViewGrouper.Group(source, [source], [p1, p2], labelsPresent);
        var card = Assert.Single(withCustom.Folders);
        Assert.Equal(p2.Id, card.CoverItem.Id);
        Assert.True(card.HasCustomCover);
        Assert.Equal(4, card.Rating);
        Assert.Equal(["fav"], card.Tags);

        // Missing custom cover falls back to automatic cover (p1), while HasCustomCover remains true
        var labelsMissing = new Dictionary<string, FolderLabels>(StringComparer.OrdinalIgnoreCase)
        {
            [@"C:\Library\ArtistA"] = new(@"C:\Library\ArtistA", 0, [], pMissing.Path),
        };
        var withMissing = FolderViewGrouper.Group(source, [source], [p1, p2, pMissing], labelsMissing);
        card = Assert.Single(withMissing.Folders);
        Assert.Equal(p1.Id, card.CoverItem.Id);
        Assert.True(card.HasCustomCover);

        // Custom cover pointing to an item not in the loaded (filtered) list falls back to automatic
        var labelsAbsent = new Dictionary<string, FolderLabels>(StringComparer.OrdinalIgnoreCase)
        {
            [@"C:\Library\ArtistA"] = new(@"C:\Library\ArtistA", 0, [], @"C:\Library\ArtistA\Work9\other.png"),
        };
        var withAbsent = FolderViewGrouper.Group(source, [source], [p1, p2], labelsAbsent);
        card = Assert.Single(withAbsent.Folders);
        Assert.Equal(p1.Id, card.CoverItem.Id);
        Assert.True(card.HasCustomCover);
    }

    [Fact]
    public void NamedCoverInFolderBeatsEarlierPictureWithoutSettingHasCustomCover()
    {
        var source = @"C:\Library";
        var items = new[]
        {
            MakeItem(1, @"C:\Library\ArtistA\a.jpg"),
            MakeItem(2, @"C:\Library\ArtistA\folder.jpg"),
        };

        var result = FolderViewGrouper.Group(source, [source], items);
        var card = Assert.Single(result.Folders);
        Assert.Equal(2L, card.CoverItem.Id);
        Assert.False(card.HasCustomCover);
    }

    [Fact]
    public void NamedCoverMatchesCaseInsensitivelyAndPrefersFolderOverCover()
    {
        var source = @"C:\Library";
        var a = MakeItem(1, @"C:\Library\ArtistA\a.jpg");
        var cover = MakeItem(2, @"C:\Library\ArtistA\COVER.webp");
        var folder = MakeItem(3, @"C:\Library\ArtistA\Folder.PNG");

        // COVER.webp matches case-insensitively and beats a.jpg
        var coverOnly = FolderViewGrouper.Group(source, [source], [a, cover]);
        Assert.Equal(cover.Id, Assert.Single(coverOnly.Folders).CoverItem.Id);

        // Folder.PNG beats COVER.webp regardless of input order
        var both = FolderViewGrouper.Group(source, [source], [cover, a, folder]);
        var card = Assert.Single(both.Folders);
        Assert.Equal(folder.Id, card.CoverItem.Id);
        Assert.False(card.HasCustomCover);
    }

    [Fact]
    public void NamedCoverInSubfolderDoesNotBecomeParentFolderCover()
    {
        var source = @"C:\Library";
        var items = new[]
        {
            MakeItem(1, @"C:\Library\ArtistA\Work0\a.jpg"),
            MakeItem(2, @"C:\Library\ArtistA\Work1\cover.jpg"),
            MakeItem(3, @"C:\Library\ArtistA\Work1\a.jpg"),
        };

        // ArtistA has no direct folder/cover file, so it falls back to rule 3 (Work0\a.jpg)
        var artistResult = FolderViewGrouper.Group(source, [source], items);
        var artistCard = Assert.Single(artistResult.Folders);
        Assert.Equal(1L, artistCard.CoverItem.Id);
        Assert.False(artistCard.HasCustomCover);

        // Inside ArtistA, Work1 gets its own direct cover.jpg by rule 2
        var workResult = FolderViewGrouper.Group(@"C:\Library\ArtistA", [source], items);
        var work1 = Assert.Single(workResult.Folders, f => f.Name == "Work1");
        Assert.Equal(2L, work1.CoverItem.Id);
        Assert.False(work1.HasCustomCover);
    }

    [Fact]
    public void CustomCoverBeatsNamedCoverAndMissingNamedCoverIsIgnored()
    {
        var source = @"C:\Library";
        var a = MakeItem(1, @"C:\Library\ArtistA\a.jpg");
        var z = MakeItem(2, @"C:\Library\ArtistA\z.jpg");
        var folder = MakeItem(3, @"C:\Library\ArtistA\folder.jpg");
        var missingFolder = MakeItem(4, @"C:\Library\ArtistA\folder.jpg", isMissing: true);

        // Custom cover beats folder.jpg
        var labels = new Dictionary<string, FolderLabels>(StringComparer.OrdinalIgnoreCase)
        {
            [@"C:\Library\ArtistA"] = new(@"C:\Library\ArtistA", 0, [], z.Path),
        };
        var withCustom = FolderViewGrouper.Group(source, [source], [a, z, folder], labels);
        var customCard = Assert.Single(withCustom.Folders);
        Assert.Equal(z.Id, customCard.CoverItem.Id);
        Assert.True(customCard.HasCustomCover);

        // Missing folder.jpg is ignored; falls back to rule 3 (a.jpg)
        var withMissing = FolderViewGrouper.Group(source, [source], [a, z, missingFolder]);
        var missingCard = Assert.Single(withMissing.Folders);
        Assert.Equal(a.Id, missingCard.CoverItem.Id);
        Assert.False(missingCard.HasCustomCover);
    }

    [Fact]
    public void PartialNamedCoverStemsDoNotMatch()
    {
        var source = @"C:\Library";
        var items = new[]
        {
            MakeItem(1, @"C:\Library\ArtistA\a.jpg"),
            MakeItem(2, @"C:\Library\ArtistA\folder2.jpg"),
            MakeItem(3, @"C:\Library\ArtistA\my cover.jpg"),
        };

        var result = FolderViewGrouper.Group(source, [source], items);
        var card = Assert.Single(result.Folders);
        Assert.Equal(1L, card.CoverItem.Id);
        Assert.False(card.HasCustomCover);
    }

    [Fact]
    public void FolderCardsAreSortedNaturallyAndDirectItemsKeepInputOrder()
    {
        var source = @"C:\Library";
        var items = new[]
        {
            MakeItem(10, @"C:\Library\Vol 10\a.png"),
            MakeItem(2, @"C:\Library\Vol 2\a.png"),
            MakeItem(1, @"C:\Library\Vol 1\a.png"),
            MakeItem(99, @"C:\Library\z_direct.png"),
            MakeItem(50, @"C:\Library\a_direct.png"),
        };

        var result = FolderViewGrouper.Group(source, [source], items);
        Assert.Equal(["Vol 1", "Vol 2", "Vol 10"], result.Folders.Select(f => f.Name));
        Assert.Equal([99L, 50L], result.DirectItems.Select(i => i.Id)); // preserved input sort order
    }

    [Fact]
    public void RootGroupsBySourceFoldersAndOmitsFilteredOutSources()
    {
        var sources = new[] { @"D:\Art 10", @"C:\Art 2", @"E:\EmptySource" };
        var items = new[]
        {
            MakeItem(1, @"D:\Art 10\ArtistA\a.png"),
            MakeItem(2, @"D:\Art 10\root.png"),
            MakeItem(3, @"C:\Art 2\Sub1\x.png"),
            MakeItem(4, @"C:\Art 2\Sub2\y.png"),
        };

        var result = FolderViewGrouper.Group(null, sources, items);
        Assert.Equal(["Art 2", "Art 10"], result.Folders.Select(f => f.Name)); // natural sort; EmptySource omitted
        Assert.Equal(2, result.Folders[0].SubfolderCount);
        Assert.Equal(2, result.Folders[0].ItemCount);
        Assert.Equal(1, result.Folders[1].SubfolderCount);
        Assert.Equal(2, result.Folders[1].ItemCount);
        Assert.Empty(result.DirectItems);
    }

    [Fact]
    public void FilteredOutSubfoldersDisappear()
    {
        var source = @"C:\Library";
        // Only items matching a filter are passed in (ArtistB had no matching items)
        var filteredItems = new[]
        {
            MakeItem(1, @"C:\Library\ArtistA\Work1\match.png"),
        };

        var result = FolderViewGrouper.Group(source, [source], filteredItems);
        var card = Assert.Single(result.Folders);
        Assert.Equal("ArtistA", card.Name);
        Assert.Equal(1, card.SubfolderCount);
        Assert.Equal(1, card.ItemCount);
    }

    [Fact]
    public async Task BrowserViewModelFolderViewSyncsTreeFiltersVisibleItemsAndIgnoresFolderCardsInCommands()
    {
        using var lib = new TestLibrary();
        var rootDir = Path.Combine(lib.Root, "gallery");
        Directory.CreateDirectory(Path.Combine(rootDir, "ArtistA", "Work1"));
        var scanner = new FakeScanner();
        scanner.Entries.Add(FakeScanner.Entry(Path.Combine(rootDir, "ArtistA", "Work1", "p1.png")));
        scanner.Entries.Add(FakeScanner.Entry(Path.Combine(rootDir, "ArtistA", "direct.png")));
        lib.RegisterScanner("test", scanner);
        var source = await lib.Service.AddSourceAsync("test", rootDir);
        await lib.Service.ScanAsync(source.Id, ct: TestContext.Current.CancellationToken);

        BrowserOpenRequest? opened = null;
        IReadOnlyList<LibraryItem>? commandItems = null;
        var command = new BrowserCommand("Test.Cmd", null, items =>
        {
            commandItems = items;
            return Task.CompletedTask;
        });

        var config = new MemoryConfig();
        var prefs = new BrowserPreferences(config);
        prefs.SetFolderView("test", true);

        var options = new BrowserOptions
        {
            Kind = "test",
            OpenItem = req =>
            {
                opened = req;
                return Task.CompletedTask;
            },
            FolderView = true,
            Commands = [command],
        };

        var services = BrowserHarness.Services(lib.Service, preferences: prefs, config: config);
        using var vm = new BrowserViewModel(services, lib.Context, options);
        await vm.Initialization;

        Assert.True(vm.IsFolderView);
        Assert.Equal(BrowserPreferences.ViewFolders, config.Get(BrowserPreferences.ViewKey("test"), ""));

        // At "All" root, single source folder card
        var sourceCard = Assert.Single(vm.Items);
        Assert.True(sourceCard.IsFolder);
        Assert.Equal(source.Path, sourceCard.FolderPath);

        // Entering the source card selects it in the tree and shows ArtistA card
        await vm.OpenAsync(sourceCard);
        await vm.LastRefresh;
        Assert.Equal(source.Path, vm.SelectedFolder?.Path);
        Assert.Equal(2, vm.Breadcrumb.Count);
        Assert.True(vm.CanGoUp);

        var artistCard = Assert.Single(vm.Items);
        Assert.True(artistCard.IsFolder);
        Assert.Equal("ArtistA", artistCard.Title);

        // Entering ArtistA shows Work1 folder card first, then direct.png picture tile
        await vm.OpenAsync(artistCard);
        await vm.LastRefresh;
        Assert.Equal(2, vm.Items.Count);
        Assert.True(vm.Items[0].IsFolder);
        Assert.Equal("Work1", vm.Items[0].Title);
        Assert.False(vm.Items[1].IsFolder);
        Assert.Equal("direct", vm.Items[1].Title);

        // Opening direct.png sends ONLY picture tiles in VisibleItems (never folder cards)
        await vm.OpenAsync(vm.Items[1]);
        Assert.NotNull(opened);
        Assert.Single(opened!.VisibleItems);
        Assert.Equal(0, opened.Index);
        Assert.Equal("direct", opened.Item.Title);

        // Commands ignore folder cards when both a folder card and a picture are selected
        vm.SetSelection([vm.Items[0], vm.Items[1]]);
        await vm.RunCommandCommand.ExecuteAsync(command);
        Assert.NotNull(commandItems);
        Assert.Single(commandItems!);
        Assert.Equal("direct", commandItems[0].Title);

        // NavigateUp returns to source folder, then to All root
        vm.NavigateUp();
        await vm.LastRefresh;
        Assert.Equal(source.Path, vm.SelectedFolder?.Path);

        vm.NavigateUp();
        await vm.LastRefresh;
        Assert.True(vm.SelectedFolder?.IsRoot);
        Assert.False(vm.CanGoUp);
    }
}
