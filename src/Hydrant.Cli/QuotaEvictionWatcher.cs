using System.Runtime.Versioning;
using Hydrant.Interop;

namespace Hydrant.Cli;

/// <summary>
/// Event-driven + periodic disk-quota monitor that listens to
/// <c>CF_CALLBACK_TYPE_NOTIFY_FILE_CLOSE_COMPLETION</c> (<see cref="NotifyFileClosed"/>)
/// and automatically dehydrates cold unpinned <c>IN_SYNC</c> placeholders whenever local
/// on-disk data exceeds <c>maxLocalBytes</c> (<c>--max-local-gb</c> / <c>--max-local-mb</c>).
/// </summary>
[SupportedOSPlatform("windows10.0.16299")]
internal sealed class QuotaEvictionWatcher : IDisposable
{
    private readonly string _syncRoot;
    private readonly long _maxLocalBytes;
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly Lock _sweepLock = new();
    private long _evictions;
    private long _closeEventsObserved;

    public long Evictions => Interlocked.Read(ref _evictions);
    public long CloseEventsObserved => Interlocked.Read(ref _closeEventsObserved);

    public QuotaEvictionWatcher(string syncRoot, long maxLocalBytes, TimeSpan? fallbackInterval = null)
    {
        _syncRoot = Path.GetFullPath(syncRoot);
        _maxLocalBytes = Math.Max(4096, maxLocalBytes);
        TimeSpan tick = fallbackInterval ?? TimeSpan.FromSeconds(15);
        _loop = tick == Timeout.InfiniteTimeSpan
            ? Task.CompletedTask
            : Task.Run(() => RunAsync(tick, _cts.Token));
    }

    /// <summary>
    /// Signaled directly from <c>CF_CALLBACK_TYPE_NOTIFY_FILE_CLOSE_COMPLETION</c> when a file handle closes.
    /// </summary>
    public void NotifyFileClosed()
    {
        Interlocked.Increment(ref _closeEventsObserved);
        if (_signal.CurrentCount == 0)
        {
            try
            {
                _signal.Release();
            }
            catch (SemaphoreFullException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private async Task RunAsync(TimeSpan fallbackInterval, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                bool signaled = await _signal.WaitAsync(fallbackInterval, ct).ConfigureAwait(false);
                if (signaled)
                {
                    // Coalesce burst file closes (e.g. 64 concurrent readers closing handles together)
                    await Task.Delay(120, ct).ConfigureAwait(false);
                    while (_signal.Wait(0)) { }
                }
                SweepOnce();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public int SweepOnce()
    {
        lock (_sweepLock)
        {
            if (!Directory.Exists(_syncRoot))
            {
                return 0;
            }

            var candidates = new List<(string Path, long OnDisk, DateTime LastAccessUtc)>();
            long totalOnDisk = 0;

            foreach (string path in Directory.EnumerateFiles(_syncRoot, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var st = PlaceholderInspector.Inspect(path);
                    if (!st.HasStandardInfo || st.StandardInfo.OnDiskDataSize <= 0)
                    {
                        continue;
                    }
                    totalOnDisk += st.StandardInfo.OnDiskDataSize;
                    if (st.StandardInfo.PinState == CF_PIN_STATE.CF_PIN_STATE_PINNED ||
                        st.StandardInfo.InSyncState != CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC ||
                        st.StandardInfo.ModifiedDataSize != 0)
                    {
                        continue;
                    }
                    candidates.Add((path, st.StandardInfo.OnDiskDataSize, File.GetLastAccessTimeUtc(path)));
                }
                catch
                {
                }
            }

            if (totalOnDisk <= _maxLocalBytes)
            {
                return 0;
            }

            long target = _maxLocalBytes * 8 / 10;
            int dehydrated = 0;
            foreach (var c in candidates.OrderBy(x => x.LastAccessUtc))
            {
                if (totalOnDisk <= target)
                {
                    break;
                }
                if (PlaceholderInspector.Dehydrate(c.Path) == 0)
                {
                    totalOnDisk -= c.OnDisk;
                    dehydrated++;
                    Interlocked.Increment(ref _evictions);
                }
            }
            return dehydrated;
        }
    }

    public int DehydrateAll()
    {
        lock (_sweepLock)
        {
            if (!Directory.Exists(_syncRoot))
            {
                return 0;
            }

            int count = 0;
            foreach (string path in Directory.EnumerateFiles(_syncRoot, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var st = PlaceholderInspector.Inspect(path);
                    if (st.HasStandardInfo &&
                        st.StandardInfo.OnDiskDataSize > 0 &&
                        st.StandardInfo.PinState != CF_PIN_STATE.CF_PIN_STATE_PINNED &&
                        st.StandardInfo.InSyncState == CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC &&
                        st.StandardInfo.ModifiedDataSize == 0 &&
                        PlaceholderInspector.Dehydrate(path) == 0)
                    {
                        count++;
                        Interlocked.Increment(ref _evictions);
                    }
                }
                catch
                {
                }
            }
            return count;
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(1));
        }
        catch
        {
        }
        _cts.Dispose();
        _signal.Dispose();
    }
}
