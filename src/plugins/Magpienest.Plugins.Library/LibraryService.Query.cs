using System.Diagnostics;
using Magpienest.Sdk.Library;
using Microsoft.Data.Sqlite;

namespace Magpienest.Plugins.Library;

internal sealed partial class LibraryService
{
    private const int ParallelSortThreshold = 5000;

    private readonly object _reachabilityLock = new();
    private readonly Dictionary<string, (bool Reachable, long CheckedAt)> _reachabilityCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long a source folder's reachability check is cached. Injectable for tests.</summary>
    internal TimeSpan SourceReachabilityCacheDuration { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Timeout for checking whether a source folder exists; a timed-out folder counts as unreachable. Injectable for tests.</summary>
    internal TimeSpan SourceReachabilityTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Directory-existence probe. Injectable for tests.</summary>
    internal Func<string, bool> DirectoryExists { get; set; } = Directory.Exists;

    /// <inheritdoc />
    public async Task<IReadOnlyList<LibraryItem>> QueryAsync(ItemQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await _ready.ConfigureAwait(false);
        var unreachableSourceIds = query.ExcludeUnreachableSources && !query.IncludeMissing
            ? await GetUnreachableSourceIdsAsync(query.Kind, ct).ConfigureAwait(false)
            : [];
        return await _db.ReadAsync<IReadOnlyList<LibraryItem>>(
            connection => QueryCore(connection, query, unreachableSourceIds, ct), ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<long>> GetUnreachableSourceIdsAsync(string kind, CancellationToken ct)
    {
        var sources = await _db.ReadAsync(connection =>
        {
            var list = new List<(long Id, string Path)>();
            using var command = connection.Command("SELECT id, path FROM source WHERE kind = $kind").With("$kind", kind);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                list.Add((reader.GetInt64(0), reader.GetString(1)));
            }

            return list;
        }, ct).ConfigureAwait(false);

        if (sources.Count == 0)
        {
            return [];
        }

        var cacheDuration = SourceReachabilityCacheDuration;
        var results = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var toProbe = new List<string>();

        lock (_reachabilityLock)
        {
            foreach (var (_, path) in sources)
            {
                if (results.ContainsKey(path))
                {
                    continue;
                }

                if (cacheDuration > TimeSpan.Zero
                    && _reachabilityCache.TryGetValue(path, out var cached)
                    && Stopwatch.GetElapsedTime(cached.CheckedAt) < cacheDuration)
                {
                    results[path] = cached.Reachable;
                }
                else
                {
                    results[path] = false;
                    toProbe.Add(path);
                }
            }
        }

        if (toProbe.Count > 0)
        {
            var timeout = SourceReachabilityTimeout;
            var probeFunc = DirectoryExists;
            var probed = await Task.WhenAll(
                toProbe.Select(path => ProbeDirectoryAsync(path, probeFunc, timeout, ct))).ConfigureAwait(false);
            var now = Stopwatch.GetTimestamp();

            lock (_reachabilityLock)
            {
                for (var i = 0; i < toProbe.Count; i++)
                {
                    results[toProbe[i]] = probed[i];
                    if (cacheDuration > TimeSpan.Zero)
                    {
                        _reachabilityCache[toProbe[i]] = (probed[i], now);
                    }
                }
            }
        }

        var unreachable = new List<long>();
        foreach (var (id, path) in sources)
        {
            if (!results[path])
            {
                unreachable.Add(id);
            }
        }

        return unreachable;
    }

    private static async Task<bool> ProbeDirectoryAsync(string path, Func<string, bool> probe, TimeSpan timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var task = Task.Run(() => probe(path));
        try
        {
            return await task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private List<LibraryItem> QueryCore(SqliteConnection connection, ItemQuery query, IReadOnlyList<long> unreachableSourceIds, CancellationToken ct)
    {
        var naturalSort = query.Sort is ItemSort.Title or ItemSort.Path or ItemSort.FolderAndName;
        using var command = connection.CreateCommand();
        var folders = new FolderFilter(connection, command, query.Kind, LoadFolderLabels(connection, query.Kind));
        // With rated folders an item's rating may come from its folder: that order is also made here, not in SQLite.
        var ratingSort = query.Sort == ItemSort.Rating && folders.HasRatings;
        var sortHere = naturalSort || ratingSort;
        var where = BuildWhere(command, query, folders, unreachableSourceIds);
        var sql = $"SELECT {ItemColumns} FROM item WHERE {where}";
        if (!sortHere)
        {
            sql += " ORDER BY " + SortExpression(query.Sort) + (query.Descending ? " DESC" : " ASC") + ", id ASC";
            if (query.Limit is { } limit)
            {
                sql += " LIMIT $limit";
                command.Parameters.AddWithValue("$limit", Math.Max(0, limit));
            }
        }

        command.CommandText = sql;
        var items = new List<LibraryItem>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                if ((items.Count & 1023) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                items.Add(ReadItem(reader, query.Kind));
            }
        }

        if (sortHere)
        {
            // Natural order is not expressible in SQLite: sort here, then apply the limit.
            items = ratingSort
                ? SortByRating(ApplyFolderLabels(items, folders.Folders), query.Descending)
                : query.Sort == ItemSort.FolderAndName
                    ? SortByFolderAndName(items, query.Descending)
                    : SortNaturally(items, query.Sort == ItemSort.Title, query.Descending);
            if (query.Limit is { } limit && limit < items.Count)
            {
                items = items.GetRange(0, Math.Max(0, limit));
            }
        }

        ct.ThrowIfCancellationRequested();
        return items.Count == 0 ? items : ApplyFolderLabels(AttachTags(connection, items), folders.Folders);
    }

    /// <summary>Natural comparison is the expensive part of a big query, so large lists are sorted on all cores.</summary>
    private static List<LibraryItem> SortNaturally(List<LibraryItem> items, bool byTitle, bool descending)
    {
        Func<LibraryItem, string> key = byTitle ? i => i.Title : i => i.Path;
        if (items.Count >= ParallelSortThreshold)
        {
            var parallel = items.AsParallel();
            return (descending
                ? parallel.OrderByDescending(key, LibraryRules.Natural).ThenBy(i => i.Id)
                : parallel.OrderBy(key, LibraryRules.Natural).ThenBy(i => i.Id)).ToList();
        }

        return (descending
            ? items.OrderByDescending(key, LibraryRules.Natural).ThenBy(i => i.Id)
            : items.OrderBy(key, LibraryRules.Natural).ThenBy(i => i.Id)).ToList();
    }

    /// <summary>By directory then file name, both in natural order, then by id ascending.</summary>
    private static List<LibraryItem> SortByFolderAndName(List<LibraryItem> items, bool descending)
    {
        static string DirectoryKey(LibraryItem item) => Path.GetDirectoryName(item.Path) ?? "";
        static string FileNameKey(LibraryItem item) => Path.GetFileName(item.Path);

        if (items.Count >= ParallelSortThreshold)
        {
            var parallel = items.AsParallel();
            return (descending
                ? parallel.OrderByDescending(DirectoryKey, LibraryRules.Natural)
                    .ThenByDescending(FileNameKey, LibraryRules.Natural)
                    .ThenBy(i => i.Id)
                : parallel.OrderBy(DirectoryKey, LibraryRules.Natural)
                    .ThenBy(FileNameKey, LibraryRules.Natural)
                    .ThenBy(i => i.Id)).ToList();
        }

        return (descending
            ? items.OrderByDescending(DirectoryKey, LibraryRules.Natural)
                .ThenByDescending(FileNameKey, LibraryRules.Natural)
                .ThenBy(i => i.Id)
            : items.OrderBy(DirectoryKey, LibraryRules.Natural)
                .ThenBy(FileNameKey, LibraryRules.Natural)
                .ThenBy(i => i.Id)).ToList();
    }

    /// <summary>By the rating an item counts with (its own, else its folder's), then by id as the SQL sorts do.</summary>
    private static List<LibraryItem> SortByRating(List<LibraryItem> items, bool descending)
    {
        static int Effective(LibraryItem item) => item.Rating > 0 ? item.Rating : item.FolderRating;
        return (descending
            ? items.OrderByDescending(Effective).ThenBy(i => i.Id)
            : items.OrderBy(Effective).ThenBy(i => i.Id)).ToList();
    }

    private static string SortExpression(ItemSort sort) => sort switch
    {
        ItemSort.AddedAt => "added_at",
        ItemSort.LastOpenedAt => "last_opened_at",
        ItemSort.Rating => "rating",
        ItemSort.FileModified => "file_mtime",
        ItemSort.FileSize => "file_size",
        ItemSort.TimeSpent => "time_spent_s",
        ItemSort.Progress => "CASE WHEN progress_total = 0 THEN 0.0 ELSE CAST(progress_pos AS REAL) / progress_total END",
        _ => throw new ArgumentOutOfRangeException(nameof(sort), sort, "Not an SQL sort."),
    };

    /// <summary>Builds the WHERE clause and adds its parameters to <paramref name="command"/>.</summary>
    private static string BuildWhere(SqliteCommand command, ItemQuery query, FolderFilter folders, IReadOnlyList<long> unreachableSourceIds)
    {
        var clauses = new List<string> { "kind = $kind" };
        command.Parameters.AddWithValue("$kind", query.Kind);

        if (!query.IncludeMissing)
        {
            clauses.Add("missing = 0");
        }

        if (unreachableSourceIds.Count > 0)
        {
            clauses.Add("(source_id IS NULL OR source_id NOT IN " + AddInParameters(command, unreachableSourceIds, "$unreach") + ")");
        }

        if (!string.IsNullOrEmpty(query.Text))
        {
            var text = query.Text;
            var inFolder = folders.UnderAny(folders.Folders
                .Where(f => f.Tags.Any(t => t.Contains(text, StringComparison.OrdinalIgnoreCase)))
                .Select(f => f.Path));
            clauses.Add(
                "(title LIKE $text ESCAPE '\\' OR EXISTS (SELECT 1 FROM item_tag it JOIN tag t ON t.id = it.tag_id " +
                "WHERE it.item_id = item.id AND t.name LIKE $text ESCAPE '\\')" + (inFolder is null ? "" : " OR " + inFolder) + ")");
            command.Parameters.AddWithValue("$text", "%" + LibraryRules.EscapeLike(text) + "%");
        }

        if (!string.IsNullOrEmpty(query.Directory))
        {
            var directory = LibraryRules.NormalizePath(query.Directory);
            if (query.IncludeSubdirectories)
            {
                // Range trick instead of LIKE: '\' + 1 is ']'. A drive root "C:\" gives lo = "C:\", hi = "C:]".
                var stem = directory.TrimEnd(Path.DirectorySeparatorChar);
                clauses.Add("(dir = $dir OR (dir >= $lo AND dir < $hi))");
                command.Parameters.AddWithValue("$dir", directory);
                command.Parameters.AddWithValue("$lo", stem + Path.DirectorySeparatorChar);
                command.Parameters.AddWithValue("$hi", stem + ']');
            }
            else
            {
                clauses.Add("dir = $dir");
                command.Parameters.AddWithValue("$dir", directory);
            }
        }

        if (query.SourceId is { } sourceId)
        {
            clauses.Add("source_id = $source");
            command.Parameters.AddWithValue("$source", sourceId);
        }

        var tagIndex = 0;
        foreach (var tag in LibraryRules.NormalizeTags(query.Tags))
        {
            var name = "$tag" + tagIndex++;
            var inFolder = folders.UnderAny(folders.Folders
                .Where(f => f.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                .Select(f => f.Path));
            clauses.Add(
                "(EXISTS (SELECT 1 FROM item_tag it JOIN tag t ON t.id = it.tag_id " +
                $"WHERE it.item_id = item.id AND t.name = {name})" + (inFolder is null ? "" : " OR " + inFolder) + ")");
            command.Parameters.AddWithValue(name, tag);
        }

        if (query.FavoritesOnly)
        {
            clauses.Add("favorite = 1");
        }

        if (query.MinRating > 0)
        {
            clauses.Add(folders.MinRating(query.MinRating));
            command.Parameters.AddWithValue("$minRating", query.MinRating);
        }

        if (query.Status is { } status)
        {
            clauses.Add("status = $status");
            command.Parameters.AddWithValue("$status", (int)status);
        }

        return string.Join(" AND ", clauses);
    }
}
