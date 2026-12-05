using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Magpienest.Sdk;
using Magpienest.Sdk.Imaging;
using Magpienest.Sdk.Library;

namespace Magpienest.Plugins.Illustration;

/// <summary>Kind-specific extra JSON for illustrations.</summary>
internal sealed class IllustrationExtra
{
    /// <summary>Oriented pixel width.</summary>
    public int Width { get; set; }

    /// <summary>Oriented pixel height.</summary>
    public int Height { get; set; }

    /// <summary>File stamp (UTC mtime ticks + file size) when the pixel size was read.</summary>
    public string? Stamp { get; set; }

    /// <summary>Any other keys already present in <see cref="LibraryItem.Extra"/>, preserved across updates.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    /// <summary>Computes the stamp used to detect whether the backing file changed.</summary>
    public static string ComputeStamp(LibraryItem item) =>
        string.Create(CultureInfo.InvariantCulture, $"{item.FileModified.UtcTicks}:{item.FileSize}");

    /// <summary>Width / height when known, or null.</summary>
    public static double? AspectRatioOf(LibraryItem item)
    {
        var extra = item.GetExtra<IllustrationExtra>();
        return extra.Width > 0 && extra.Height > 0 ? (double)extra.Width / extra.Height : null;
    }

    /// <summary>True when the item is present and lacks a valid size or its file stamp changed.</summary>
    public static bool NeedsFill(LibraryItem item)
    {
        if (item.IsMissing)
        {
            return false;
        }

        var extra = item.GetExtra<IllustrationExtra>();
        if (extra.Width <= 0 || extra.Height <= 0)
        {
            return true;
        }

        return !string.Equals(extra.Stamp, ComputeStamp(item), StringComparison.Ordinal);
    }

    /// <summary>Returns updated extra JSON with the pixel size and current stamp, keeping any other keys.</summary>
    public static string MergeSize(LibraryItem item, int width, int height)
    {
        var extra = item.GetExtra<IllustrationExtra>();
        extra.Width = width;
        extra.Height = height;
        extra.Stamp = ComputeStamp(item);
        return LibraryItemExtensions.SerializeExtra(extra);
    }
}

/// <summary>
/// Reads pixel dimensions of illustrations in the background and stores them in <see cref="LibraryItem.Extra"/>.
/// Runs one pass at a time, skips unreadable files for the session (keyed by id + stamp), and cancels on disposal.
/// </summary>
internal sealed class IllustrationSizeFiller : IDisposable
{
    /// <summary>Most sizes written at once; each write makes open browsers reload, so writes are grouped.</summary>
    private const int BatchSize = 2000;

    /// <summary>Longest wait before the sizes read so far are written.</summary>
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(3);

    private readonly ILibraryService _library;
    private readonly IImagingService _imaging;
    private readonly ILog _log;
    private readonly CancellationTokenSource _cts;
    private readonly CancellationToken _ct;
    private readonly ConcurrentDictionary<long, string> _failed = new();
    private readonly object _gate = new();
    private bool _running;
    private bool _rerunRequested;
    private bool _disposed;
    private Task _worker = Task.CompletedTask;

    public IllustrationSizeFiller(ILibraryService library, IImagingService imaging, ILog log, CancellationToken deactivating)
    {
        _library = library;
        _imaging = imaging;
        _log = log;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(deactivating);
        _ct = _cts.Token;
    }

    /// <summary>Completes when the currently running pass (and any queued follow-up pass) finishes.</summary>
    internal Task Completion
    {
        get
        {
            lock (_gate)
            {
                return _worker;
            }
        }
    }

    /// <summary>Starts a background pass, or schedules one follow-up pass if one is already running.</summary>
    public void Trigger()
    {
        lock (_gate)
        {
            if (_disposed || _ct.IsCancellationRequested)
            {
                return;
            }

            if (_running)
            {
                _rerunRequested = true;
                return;
            }

            _running = true;
            _worker = Task.Run(RunLoopAsync);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _cts.Cancel();
        _cts.Dispose();
    }

    private async Task RunLoopAsync()
    {
        try
        {
            while (!_ct.IsCancellationRequested)
            {
                await RunPassAsync(_ct).ConfigureAwait(false);

                lock (_gate)
                {
                    if (_disposed || _ct.IsCancellationRequested || !_rerunRequested)
                    {
                        _running = false;
                        _rerunRequested = false;
                        return;
                    }

                    _rerunRequested = false;
                }
            }
        }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested)
        {
        }
        finally
        {
            lock (_gate)
            {
                _running = false;
                _rerunRequested = false;
            }
        }
    }

    private async Task RunPassAsync(CancellationToken ct)
    {
        IReadOnlyList<LibraryItem> items;
        try
        {
            items = await _library.QueryAsync(new ItemQuery
            {
                Kind = IllustrationPlugin.Kind,
                IncludeMissing = false,
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _log.Warn("Listing illustrations for size fill failed.", ex);
            return;
        }

        var batch = new List<(long Id, string Extra)>();
        var sinceFlush = System.Diagnostics.Stopwatch.StartNew();
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            if (!IllustrationExtra.NeedsFill(item))
            {
                continue;
            }

            var stamp = IllustrationExtra.ComputeStamp(item);
            if (_failed.TryGetValue(item.Id, out var failedStamp) &&
                string.Equals(failedStamp, stamp, StringComparison.Ordinal))
            {
                continue;
            }

            var info = await ReadSizeAsync(item.Path, ct).ConfigureAwait(false);
            if (info is { PixelWidth: > 0, PixelHeight: > 0 })
            {
                _failed.TryRemove(item.Id, out _);
                batch.Add((item.Id, IllustrationExtra.MergeSize(item, info.PixelWidth, info.PixelHeight)));
                if (batch.Count >= BatchSize || sinceFlush.Elapsed >= FlushInterval)
                {
                    await FlushBatchAsync(batch, ct).ConfigureAwait(false);
                    sinceFlush.Restart();
                }
            }
            else
            {
                _failed[item.Id] = stamp;
            }

            await Task.Yield();
        }

        if (batch.Count > 0)
        {
            await FlushBatchAsync(batch, ct).ConfigureAwait(false);
        }
    }

    private async Task<ImageInfo?> ReadSizeAsync(string path, CancellationToken ct)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 64 * 1024, useAsync: true);
            return await _imaging.ReadInfoAsync(stream, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Debug($"Reading size of {path} failed: {ex.Message}");
            return null;
        }
    }

    private async Task FlushBatchAsync(List<(long Id, string Extra)> batch, CancellationToken ct)
    {
        foreach (var (id, extra) in batch)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await _library.UpdateAsync(id, new ItemPatch { Extra = extra }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Warn($"Storing size for illustration {id} failed.", ex);
            }
        }

        batch.Clear();
    }
}
