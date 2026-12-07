using System.Text.Json;
using System.Windows.Media.Imaging;
using Magpienest.Plugins.Illustration;
using Magpienest.Sdk;
using Magpienest.Sdk.Imaging;
using Magpienest.Sdk.Library;

namespace Magpienest.Plugins.Library.Tests;

public sealed class IllustrationSizeFillerTests
{
    private static LibraryItem MakeItem(
        long id = 1,
        string path = @"C:\art\pic.png",
        long fileSize = 1024,
        DateTimeOffset? modified = null,
        string extra = "{}",
        bool isMissing = false) => new()
    {
        Id = id,
        Kind = IllustrationPlugin.Kind,
        Path = path,
        Directory = Path.GetDirectoryName(path) ?? "",
        Title = Path.GetFileNameWithoutExtension(path),
        FileSize = fileSize,
        FileModified = modified ?? new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
        Extra = extra,
        IsMissing = isMissing,
    };

    [Fact]
    public void ItemWithoutSize_NeedsFill()
    {
        var item = MakeItem(extra: "{}");

        Assert.True(IllustrationExtra.NeedsFill(item));
        Assert.Null(IllustrationExtra.AspectRatioOf(item));
    }

    [Fact]
    public void ItemWithMatchingSizeAndStamp_DoesNotNeedFill()
    {
        var baseItem = MakeItem();
        var merged = IllustrationExtra.MergeSize(baseItem, 1200, 800);
        var filled = baseItem with { Extra = merged };

        Assert.False(IllustrationExtra.NeedsFill(filled));
        Assert.Equal(1.5, IllustrationExtra.AspectRatioOf(filled));
    }

    [Fact]
    public void StampChanged_NeedsFill()
    {
        var original = MakeItem(fileSize: 1000, modified: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var merged = IllustrationExtra.MergeSize(original, 800, 600);

        var resizedFile = original with { FileSize = 2000, Extra = merged };
        var touchedFile = original with
        {
            FileModified = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero),
            Extra = merged,
        };

        Assert.True(IllustrationExtra.NeedsFill(resizedFile));
        Assert.True(IllustrationExtra.NeedsFill(touchedFile));
    }

    [Fact]
    public void ExtraMerge_KeepsOtherKeys()
    {
        var item = MakeItem(extra: """{"customTag":"featured","nested":{"rank":3}}""");

        var merged = IllustrationExtra.MergeSize(item, 1920, 1080);

        using var doc = JsonDocument.Parse(merged);
        var root = doc.RootElement;
        Assert.Equal(1920, root.GetProperty("width").GetInt32());
        Assert.Equal(1080, root.GetProperty("height").GetInt32());
        Assert.Equal(IllustrationExtra.ComputeStamp(item), root.GetProperty("stamp").GetString());
        Assert.Equal("featured", root.GetProperty("customTag").GetString());
        Assert.Equal(3, root.GetProperty("nested").GetProperty("rank").GetInt32());
    }

    [Fact]
    public async Task Filler_FillsSize_SkipsUnreadableWithoutLooping_AndStopsAfterSelfUpdate()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "magpienest-t94-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var goodPath = Path.Combine(tempDir, "good.png");
            var badPath = Path.Combine(tempDir, "bad.png");
            await File.WriteAllBytesAsync(goodPath, [1, 2, 3, 4], TestContext.Current.CancellationToken);
            await File.WriteAllBytesAsync(badPath, [9, 9, 9, 9], TestContext.Current.CancellationToken);

            var good = MakeItem(id: 1, path: goodPath, extra: """{"keep":true}""");
            var bad = MakeItem(id: 2, path: badPath);

            var library = new StubLibrary([good, bad]);
            var imaging = new StubImaging(path =>
                string.Equals(path, goodPath, StringComparison.OrdinalIgnoreCase)
                    ? new ImageInfo(1600, 900)
                    : null);

            using var filler = new IllustrationSizeFiller(library, imaging, new NullLog(), CancellationToken.None);
            library.OnUpdated = () => filler.Trigger();

            filler.Trigger();
            await filler.Completion;

            // Good item was updated once, keeping its existing extra key.
            Assert.Equal(1, library.UpdateCount);
            var storedGood = library.GetStored(1);
            Assert.Equal(1600.0 / 900.0, IllustrationExtra.AspectRatioOf(storedGood));
            using (var doc = JsonDocument.Parse(storedGood.Extra))
            {
                Assert.True(doc.RootElement.GetProperty("keep").GetBoolean());
            }

            // Triggering again must not retry the unreadable file with the same stamp.
            var readsBefore = imaging.ReadCount;
            filler.Trigger();
            await filler.Completion;

            Assert.Equal(readsBefore, imaging.ReadCount);
            Assert.Equal(1, library.UpdateCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class StubLibrary(IEnumerable<LibraryItem> initial) : ILibraryService
    {
        private readonly Dictionary<long, LibraryItem> _items = initial.ToDictionary(i => i.Id);
        public Action? OnUpdated { get; set; }
        public int UpdateCount { get; private set; }
        public LibraryItem GetStored(long id) => _items[id];

        public IReadOnlyList<ItemKindDescriptor> Kinds => [];
        public void RegisterKind(IPluginContext owner, ItemKindDescriptor kind) { }
        public Task<IReadOnlyList<LibrarySource>> GetSourcesAsync(string kind) => Task.FromResult<IReadOnlyList<LibrarySource>>([]);
        public Task<LibrarySource> AddSourceAsync(string kind, string path) => throw new NotSupportedException();
        public Task RemoveSourceAsync(long sourceId) => throw new NotSupportedException();
        public Task<ScanResult> ScanAsync(long sourceId, IProgress<ScanProgress>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<LibraryItem>> QueryAsync(ItemQuery query, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<LibraryItem>>(_items.Values.Where(i => !i.IsMissing || query.IncludeMissing).ToList());
        public Task<LibraryItem?> GetAsync(long id) => Task.FromResult(_items.GetValueOrDefault(id));
        public Task<LibraryItem> AddAsync(NewItem item) => throw new NotSupportedException();
        public Task UpdateAsync(long id, ItemPatch patch)
        {
            UpdateCount++;
            if (_items.TryGetValue(id, out var existing) && patch.Extra is not null)
            {
                _items[id] = existing with { Extra = patch.Extra };
            }

            OnUpdated?.Invoke();
            return Task.CompletedTask;
        }

        public Task RemoveAsync(IReadOnlyCollection<long> ids) => throw new NotSupportedException();
        public Task SetTagsAsync(long id, IReadOnlyCollection<string> tags) => throw new NotSupportedException();
        public Task<IReadOnlyList<TagCount>> GetTagsAsync(string kind) => Task.FromResult<IReadOnlyList<TagCount>>([]);
        public Task<IReadOnlyList<string>> GetDirectoriesAsync(string kind) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<FolderLabels>> GetFolderLabelsAsync(string kind) => Task.FromResult<IReadOnlyList<FolderLabels>>([]);
        public Task SetFolderLabelsAsync(string kind, string path, int rating, IReadOnlyCollection<string> tags) => throw new NotSupportedException();
        public Task SetFolderCoverAsync(string kind, string folderPath, string? coverPath) => throw new NotSupportedException();
    }

    private sealed class StubImaging(Func<string, ImageInfo?> read) : IImagingService
    {
        public int ReadCount { get; private set; }
        public IReadOnlySet<string> SupportedExtensions { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".png" };
        public bool IsSupported(string pathOrExtension) => true;
        public Task<BitmapSource> DecodeAsync(Stream seekable, DecodeOptions options, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ImageInfo?> ReadInfoAsync(Stream seekable, CancellationToken ct = default)
        {
            ReadCount++;
            var path = seekable is FileStream fs ? fs.Name : "";
            return Task.FromResult(read(path));
        }

        public byte[] EncodeJpeg(BitmapSource source, int quality) => throw new NotSupportedException();
        public void RegisterDecoder(IPluginContext owner, IImageDecoder decoder) { }
    }

    private sealed class NullLog : ILog
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message, Exception? ex = null) { }
        public void Error(string message, Exception? ex = null) { }
    }
}
