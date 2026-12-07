using Magpienest.Sdk.Library;

namespace Magpienest.Plugins.Library.Browser;

/// <summary>One folder card produced by <see cref="FolderViewGrouper"/>.</summary>
/// <param name="Path">Normalized folder path.</param>
/// <param name="Name">Display name of the folder.</param>
/// <param name="SubfolderCount">Direct child folders that contain at least one matching item.</param>
/// <param name="ItemCount">All matching items below this folder at any depth.</param>
/// <param name="CoverItem">The item whose thumbnail and aspect ratio represent the folder.</param>
/// <param name="HasCustomCover">True when the folder has a custom cover configured in the library.</param>
/// <param name="Rating">The folder's own rating (0 = none).</param>
/// <param name="Tags">The folder's own tags.</param>
internal sealed record FolderCardEntry(
    string Path,
    string Name,
    int SubfolderCount,
    int ItemCount,
    LibraryItem CoverItem,
    bool HasCustomCover,
    int Rating,
    IReadOnlyList<string> Tags);

/// <summary>Result of grouping items for the folders view at a given directory.</summary>
/// <param name="Folders">Direct child folder cards, sorted naturally by name.</param>
/// <param name="DirectItems">Items whose directory is exactly the current folder, preserving input sort order.</param>
internal sealed record FolderViewGrouping(
    IReadOnlyList<FolderCardEntry> Folders,
    IReadOnlyList<LibraryItem> DirectItems);

/// <summary>
/// Pure grouping logic for the folders view: partitions loaded items into direct child folder cards
/// (with counts and cover selection) and direct picture items in the current folder.
/// </summary>
internal static class FolderViewGrouper
{
    /// <summary>
    /// Groups <paramref name="items"/> relative to <paramref name="currentFolderPath"/> (null = "All" root,
    /// where cards are the <paramref name="sourcePaths"/>).
    /// </summary>
    public static FolderViewGrouping Group(
        string? currentFolderPath,
        IReadOnlyList<string> sourcePaths,
        IReadOnlyList<LibraryItem> items,
        IReadOnlyDictionary<string, FolderLabels>? folderLabels = null)
    {
        if (items.Count == 0)
        {
            return new FolderViewGrouping([], []);
        }

        var buckets = new Dictionary<string, FolderBucket>(StringComparer.OrdinalIgnoreCase);
        var directItems = new List<LibraryItem>();
        var sep = Path.DirectorySeparatorChar;

        if (currentFolderPath is null)
        {
            var normalizedSources = new string[sourcePaths.Count];
            for (var i = 0; i < sourcePaths.Count; i++)
            {
                normalizedSources[i] = LibraryRules.NormalizePath(sourcePaths[i]);
            }

            foreach (var item in items)
            {
                string? matchedSource = null;
                foreach (var source in normalizedSources)
                {
                    if (LibraryRules.IsSameOrInside(item.Directory, source))
                    {
                        matchedSource = source;
                        break;
                    }
                }

                if (matchedSource is null)
                {
                    directItems.Add(item);
                    continue;
                }

                var bucket = GetOrCreateBucket(buckets, matchedSource, DisplayName(matchedSource), folderLabels);
                if (!string.Equals(item.Directory, matchedSource, StringComparison.OrdinalIgnoreCase))
                {
                    var prefixLen = matchedSource.EndsWith(sep) ? matchedSource.Length : matchedSource.Length + 1;
                    if (item.Directory.Length > prefixLen)
                    {
                        var rel = item.Directory[prefixLen..];
                        var nextSep = rel.IndexOf(sep);
                        var childName = nextSep < 0 ? rel : rel[..nextSep];
                        if (!string.IsNullOrEmpty(childName))
                        {
                            bucket.DirectSubfolders.Add(childName);
                        }
                    }
                }

                bucket.AddItem(item);
            }
        }
        else
        {
            var current = LibraryRules.NormalizePath(currentFolderPath);
            var prefix = current.EndsWith(sep) ? current : current + sep;

            foreach (var item in items)
            {
                if (string.Equals(item.Directory, current, StringComparison.OrdinalIgnoreCase))
                {
                    directItems.Add(item);
                    continue;
                }

                if (!item.Directory.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var rel = item.Directory[prefix.Length..];
                var sepIdx = rel.IndexOf(sep);
                var childName = sepIdx < 0 ? rel : rel[..sepIdx];
                if (string.IsNullOrEmpty(childName))
                {
                    continue;
                }

                var childPath = Path.Combine(current, childName);
                var bucket = GetOrCreateBucket(buckets, childPath, childName, folderLabels);
                if (sepIdx >= 0 && sepIdx + 1 < rel.Length)
                {
                    var rest = rel[(sepIdx + 1)..];
                    var nextSep = rest.IndexOf(sep);
                    var grandchild = nextSep < 0 ? rest : rest[..nextSep];
                    if (!string.IsNullOrEmpty(grandchild))
                    {
                        bucket.DirectSubfolders.Add(grandchild);
                    }
                }

                bucket.AddItem(item);
            }
        }

        var cards = new List<FolderCardEntry>(buckets.Count);
        foreach (var bucket in buckets.Values)
        {
            cards.Add(bucket.ToEntry());
        }

        cards.Sort(static (a, b) =>
        {
            var cmp = LibraryRules.Natural.Compare(a.Name, b.Name);
            return cmp != 0 ? cmp : LibraryRules.Natural.Compare(a.Path, b.Path);
        });

        return new FolderViewGrouping(cards, directItems);
    }

    private static FolderBucket GetOrCreateBucket(
        Dictionary<string, FolderBucket> buckets,
        string path,
        string name,
        IReadOnlyDictionary<string, FolderLabels>? folderLabels)
    {
        if (!buckets.TryGetValue(path, out var bucket))
        {
            FolderLabels? labels = null;
            folderLabels?.TryGetValue(path, out labels);
            bucket = new FolderBucket(path, name, labels);
            buckets[path] = bucket;
        }

        return bucket;
    }

    private static string DisplayName(string path)
    {
        var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));
        return string.IsNullOrEmpty(name) ? path : name;
    }

    /// <summary>Matches <see cref="ItemSort.FolderAndName"/> ascending order: natural directory, natural file name, id.</summary>
    internal static int CompareFolderAndName(LibraryItem a, LibraryItem b)
    {
        var dir = LibraryRules.Natural.Compare(Path.GetDirectoryName(a.Path) ?? "", Path.GetDirectoryName(b.Path) ?? "");
        if (dir != 0)
        {
            return dir;
        }

        var file = LibraryRules.Natural.Compare(Path.GetFileName(a.Path), Path.GetFileName(b.Path));
        return file != 0 ? file : a.Id.CompareTo(b.Id);
    }

    /// <summary>Returns 0 for "folder", 1 for "cover" (case-insensitive stem), or -1 otherwise.</summary>
    private static int NamedCoverRank(LibraryItem item)
    {
        var stem = Path.GetFileNameWithoutExtension(item.Path);
        if (string.Equals(stem, "folder", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (string.Equals(stem, "cover", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        return -1;
    }

    private sealed class FolderBucket(string path, string name, FolderLabels? labels)
    {
        private readonly string? _customCoverPath = string.IsNullOrWhiteSpace(labels?.CoverPath) ? null : labels.CoverPath;
        private LibraryItem? _customCoverItem;
        private LibraryItem? _bestNamedCover;
        private int _bestNamedCoverRank = int.MaxValue;
        private LibraryItem? _bestPresentCover;
        private LibraryItem? _bestAnyCover;

        public string Path { get; } = path;

        public string Name { get; } = name;

        public HashSet<string> DirectSubfolders { get; } = new(StringComparer.OrdinalIgnoreCase);

        public int ItemCount { get; private set; }

        public void AddItem(LibraryItem item)
        {
            ItemCount++;

            if (_customCoverPath is not null
                && _customCoverItem is null
                && !item.IsMissing
                && string.Equals(item.Path, _customCoverPath, StringComparison.OrdinalIgnoreCase))
            {
                _customCoverItem = item;
            }

            if (!item.IsMissing && string.Equals(item.Directory, Path, StringComparison.OrdinalIgnoreCase))
            {
                var rank = NamedCoverRank(item);
                if (rank >= 0
                    && (rank < _bestNamedCoverRank
                        || (rank == _bestNamedCoverRank && CompareFolderAndName(item, _bestNamedCover!) < 0)))
                {
                    _bestNamedCover = item;
                    _bestNamedCoverRank = rank;
                }
            }

            if (!item.IsMissing && (_bestPresentCover is null || CompareFolderAndName(item, _bestPresentCover) < 0))
            {
                _bestPresentCover = item;
            }

            if (_bestAnyCover is null || CompareFolderAndName(item, _bestAnyCover) < 0)
            {
                _bestAnyCover = item;
            }
        }

        public FolderCardEntry ToEntry() => new(
            Path,
            Name,
            DirectSubfolders.Count,
            ItemCount,
            _customCoverItem ?? _bestNamedCover ?? _bestPresentCover ?? _bestAnyCover!,
            _customCoverPath is not null,
            labels?.Rating ?? 0,
            labels?.Tags ?? []);
    }
}
