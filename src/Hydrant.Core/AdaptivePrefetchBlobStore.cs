using System.Buffers;
using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Hydrant.Core;

/// <summary>
/// Wraps any <see cref="IBlobStore"/> (typically a <see cref="TieredCacheBlobStore"/>) and detects
/// sequential or steady-stride 64 KB block access patterns per blob. After 2 consecutive matching
/// strides, it schedules bounded background warmup reads for the next <c>prefetchWindow</c> blocks
/// without blocking the caller or triggering full-file hydration.
/// </summary>
public sealed class AdaptivePrefetchBlobStore : IBlobStore, IAsyncDisposable, IDisposable
{
    public const int BlockSize = TieredCacheBlobStore.BlockSize;

    private readonly IBlobStore _inner;
    private readonly int _prefetchWindow;
    private readonly long _maxStrideBlocks;
    private readonly ConcurrentDictionary<string, AccessTracker> _trackers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<PrefetchKey, byte> _pendingKeys = new();
    private readonly Channel<PrefetchJob> _queue;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task[] _workers;
    private long _prefetchesScheduled;
    private long _prefetchesCompleted;
    private int _disposed;

    public long PrefetchesScheduled => Interlocked.Read(ref _prefetchesScheduled);
    public long PrefetchesCompleted => Interlocked.Read(ref _prefetchesCompleted);

    public AdaptivePrefetchBlobStore(
        IBlobStore inner,
        int prefetchWindow = 3,
        int maxConcurrency = 2,
        long maxStrideBlocks = 16)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentOutOfRangeException.ThrowIfLessThan(prefetchWindow, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrency, 1);

        _inner = inner;
        _prefetchWindow = prefetchWindow;
        _maxStrideBlocks = Math.Max(1, maxStrideBlocks);
        _queue = Channel.CreateBounded<PrefetchJob>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = false,
            SingleWriter = false,
        });

        _workers = new Task[maxConcurrency];
        for (int i = 0; i < maxConcurrency; i++)
        {
            _workers[i] = Task.Run(() => WorkerAsync(_cts.Token));
        }
    }

    public async ValueTask<byte[]> ReadRangeAsync(
        string sha256Hex,
        long offset,
        int length,
        CancellationToken cancellationToken)
    {
        byte[] result = await _inner.ReadRangeAsync(sha256Hex, offset, length, cancellationToken).ConfigureAwait(false);
        if (result.Length > 0)
        {
            ObserveAccess(sha256Hex, offset, result.Length);
        }
        return result;
    }

    public async ValueTask<int> ReadRangeAsync(
        string sha256Hex,
        long offset,
        Memory<byte> destination,
        CancellationToken cancellationToken)
    {
        int read = await _inner.ReadRangeAsync(sha256Hex, offset, destination, cancellationToken).ConfigureAwait(false);
        if (read > 0)
        {
            ObserveAccess(sha256Hex, offset, read);
        }
        return read;
    }

    private void ObserveAccess(string blobId, long offset, int length)
    {
        if (Volatile.Read(ref _disposed) != 0 || length <= 0)
        {
            return;
        }

        long firstBlock = offset / BlockSize;
        long lastBlock = (offset + length - 1) / BlockSize;

        AccessTracker tracker = _trackers.GetOrAdd(blobId, static _ => new AccessTracker());
        long strideToPrefetch = 0;
        long startBlock = 0;

        lock (tracker.Sync)
        {
            if (tracker.HasLast)
            {
                long delta = firstBlock - tracker.LastFirstBlock;
                if (delta == 0)
                {
                    // Same block re-read; keep existing streak.
                    return;
                }

                bool validStride = delta > 0 && delta <= _maxStrideBlocks;
                if (validStride && delta == tracker.LastStride)
                {
                    tracker.Streak++;
                }
                else if (validStride)
                {
                    tracker.LastStride = delta;
                    tracker.Streak = 1;
                }
                else
                {
                    tracker.LastStride = 0;
                    tracker.Streak = 0;
                }

                if (tracker.Streak >= 2 && tracker.LastStride > 0)
                {
                    strideToPrefetch = tracker.LastStride;
                    startBlock = lastBlock + strideToPrefetch;
                }
            }

            tracker.LastFirstBlock = firstBlock;
            tracker.HasLast = true;
        }

        if (strideToPrefetch <= 0)
        {
            return;
        }

        for (int i = 0; i < _prefetchWindow; i++)
        {
            long targetBlock = startBlock + (i * strideToPrefetch);
            if (targetBlock < 0)
            {
                break;
            }
            var key = new PrefetchKey(blobId, targetBlock);
            if (!_pendingKeys.TryAdd(key, 0))
            {
                continue;
            }

            if (_queue.Writer.TryWrite(new PrefetchJob(key)))
            {
                Interlocked.Increment(ref _prefetchesScheduled);
            }
            else
            {
                _pendingKeys.TryRemove(key, out _);
            }
        }
    }

    private async Task WorkerAsync(CancellationToken ct)
    {
        byte[] scratch = ArrayPool<byte>.Shared.Rent(BlockSize);
        try
        {
            await foreach (PrefetchJob job in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await _inner.ReadRangeAsync(
                        job.Key.BlobId,
                        job.Key.BlockIndex * BlockSize,
                        scratch.AsMemory(0, BlockSize),
                        ct).ConfigureAwait(false);
                    Interlocked.Increment(ref _prefetchesCompleted);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    // Prefetch is strictly best-effort and must never surface errors or kill the worker.
                }
                finally
                {
                    _pendingKeys.TryRemove(job.Key, out _);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _queue.Writer.TryComplete();
        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_workers).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        _cts.Dispose();
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    private readonly record struct PrefetchKey(string BlobId, long BlockIndex);
    private readonly record struct PrefetchJob(PrefetchKey Key);

    private sealed class AccessTracker
    {
        public Lock Sync { get; } = new();
        public bool HasLast { get; set; }
        public long LastFirstBlock { get; set; }
        public long LastStride { get; set; }
        public int Streak { get; set; }
    }
}
