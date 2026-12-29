using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace Hydrant.Core;

/// <summary>
/// Persistent local block cache in front of any <see cref="IBlobStore"/>. Data is cached in aligned 64 KB blocks,
/// one file per block with a SHA-256 trailer so on-disk corruption/tampering is detected and refetched.
/// Contiguous cache misses are coalesced into one upstream read; concurrent misses for the same block are
/// deduplicated; cache hits use pooled <see cref="RandomAccess"/> reads and stack-allocated SHA-256 verification
/// with zero steady-state heap allocations; total size is bounded with least-recently-used eviction.
/// Survives process restarts.
/// </summary>
public sealed class TieredCacheBlobStore : IBlobStore, IDisposable
{
    public const int BlockSize = 65_536;
    private const int TrailerBytes = 32;
    private const int FullFileBytes = BlockSize + TrailerBytes;

    private readonly IBlobStore _inner;
    private readonly string _dir;
    private readonly long _maxBytes;
    private readonly ConcurrentDictionary<string, string> _blobDirs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _knownBlocks = new(StringComparer.OrdinalIgnoreCase); // path -> lastAccessTick
    private readonly ConcurrentDictionary<string, Task<byte[]>> _inflight = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _evictLock = new();
    private readonly Channel<PendingCacheWrite>? _writeQueue;
    private readonly Task[]? _writeWorkers;
    private int _disposed;
    private long _currentBytes;
    private long _hits;
    private long _misses;
    private long _corruptRefetches;
    private long _evictions;

    public long Hits => Interlocked.Read(ref _hits);
    public long Misses => Interlocked.Read(ref _misses);
    public long CorruptRefetches => Interlocked.Read(ref _corruptRefetches);
    public long Evictions => Interlocked.Read(ref _evictions);
    public long CachedBytes => Interlocked.Read(ref _currentBytes);

    public TieredCacheBlobStore(IBlobStore inner, string cacheDirectory, long maxBytes, bool asyncWriteBehind = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, BlockSize);
        _inner = inner;
        _dir = Path.GetFullPath(cacheDirectory);
        _maxBytes = maxBytes;
        Directory.CreateDirectory(_dir);
        long total = 0;
        foreach (string f in Directory.EnumerateFiles(_dir, "*.blk", SearchOption.AllDirectories))
        {
            var fi = new FileInfo(f);
            total += fi.Length;
            _knownBlocks[f] = fi.LastWriteTimeUtc.Ticks;
        }
        _currentBytes = total;

        if (asyncWriteBehind)
        {
            _writeQueue = Channel.CreateBounded<PendingCacheWrite>(new BoundedChannelOptions(256)
            {
                SingleReader = false,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
            });
            _writeWorkers = new Task[4];
            for (int i = 0; i < _writeWorkers.Length; i++)
            {
                _writeWorkers[i] = Task.Run(WriteBehindLoopAsync);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        if (_writeQueue is not null)
        {
            _writeQueue.Writer.TryComplete();
            if (_writeWorkers is not null)
            {
                try { Task.WaitAll(_writeWorkers, TimeSpan.FromSeconds(5)); } catch { }
            }
        }
    }

    private async Task WriteBehindLoopAsync()
    {
        ChannelReader<PendingCacheWrite> reader = _writeQueue!.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (reader.TryRead(out PendingCacheWrite item))
            {
                try
                {
                    if (item.SinglePath is not null)
                    {
                        StoreBlock(item.SinglePath, item.Buffer.AsSpan(0, item.ValidBytes));
                    }
                    else
                    {
                        for (int i = 0; i < item.RunBlocks; i++)
                        {
                            int sliceOff = i * BlockSize;
                            if (sliceOff >= item.ValidBytes)
                            {
                                break;
                            }
                            int sliceLen = Math.Min(BlockSize, item.ValidBytes - sliceOff);
                            StoreBlock(BlockPath(item.BlobDir!, item.StartBlock + i), item.Buffer.AsSpan(sliceOff, sliceLen));
                        }
                    }
                }
                catch
                {
                    // Cache persistence is best-effort; reads already succeeded.
                }
                finally
                {
                    if (item.ReturnToArrayPool)
                    {
                        ArrayPool<byte>.Shared.Return(item.Buffer);
                    }
                }
            }
        }
    }

    private readonly record struct PendingCacheWrite(
        string? BlobDir,
        string? SinglePath,
        long StartBlock,
        int RunBlocks,
        byte[] Buffer,
        int ValidBytes,
        bool ReturnToArrayPool);

    private string GetOrCreateBlobDir(string blobId)
    {
        return _blobDirs.GetOrAdd(blobId, id =>
        {
            string safe = id.Length >= 2 ? id : id.PadRight(2, '0');
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                if (safe.IndexOf(c) >= 0)
                {
                    safe = safe.Replace(c, '_');
                }
            }
            string dir = Path.Combine(_dir, safe[..2], safe);
            Directory.CreateDirectory(dir);
            return dir;
        });
    }

    private string BlockPath(string blobDir, long block)
        => string.Concat(blobDir, Path.DirectorySeparatorChar, block.ToString("x"), ".blk");

    public async ValueTask<byte[]> ReadRangeAsync(string sha256Hex, long offset, int length, CancellationToken cancellationToken)
    {
        if (length <= 0)
        {
            return [];
        }
        byte[] buf = new byte[length];
        int n = await ReadRangeAsync(sha256Hex, offset, buf.AsMemory(), cancellationToken).ConfigureAwait(false);
        if (n != buf.Length)
        {
            Array.Resize(ref buf, n);
        }
        return buf;
    }

    public async ValueTask<int> ReadRangeAsync(string sha256Hex, long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (destination.IsEmpty)
        {
            return 0;
        }

        string blobDir = GetOrCreateBlobDir(sha256Hex);
        long firstBlock = offset / BlockSize;
        long lastBlock = (offset + destination.Length - 1) / BlockSize;
        int blockCount = (int)(lastBlock - firstBlock + 1);

        // Fast path 1: single-block read (most 64 KB random reads) — zero allocations on cache hit.
        if (blockCount == 1)
        {
            string path = BlockPath(blobDir, firstBlock);
            int from = (int)(offset - firstBlock * BlockSize);
            if (_knownBlocks.ContainsKey(path) &&
                TryReadBlockInto(path, from, destination.Span, out int hitBytes, out bool isShort))
            {
                Interlocked.Increment(ref _hits);
                HydrantMetrics.Shared.RecordCacheHit();
                return hitBytes;
            }

            byte[] block = await GetOrFetchSingleBlockAsync(sha256Hex, firstBlock, path, cancellationToken).ConfigureAwait(false);
            if (from >= block.Length)
            {
                return 0;
            }
            int take = Math.Min(block.Length - from, destination.Length);
            block.AsSpan(from, take).CopyTo(destination.Span);
            return take;
        }

        // Fast path 2: multi-block read where all blocks are cached (e.g. 1 MB sequential warm read from NVMe).
        // Parallelize across up to 4 threads when >= 4 blocks (256 KB+) to saturate NVMe queue depth.
        if (blockCount >= 4 && AllBlocksKnown(blobDir, firstBlock, lastBlock))
        {
            if (TryReadAllBlocksParallel(blobDir, firstBlock, lastBlock, offset, destination, out int totalParallelBytes))
            {
                return totalParallelBytes;
            }
        }

        // General path: serve cached hits zero-alloc, and coalesce contiguous missing runs into
        // ONE upstream ReadRangeAsync call (so RawHttpRangeClient parallel read-ahead stays active!).
        int written = 0;
        long b = firstBlock;
        while (b <= lastBlock)
        {
            string path = BlockPath(blobDir, b);
            long blockStart = b * BlockSize;
            int from = (int)Math.Max(0, offset - blockStart);
            int maxTake = destination.Length - written;

            if (_knownBlocks.ContainsKey(path) &&
                TryReadBlockInto(path, from, destination.Span.Slice(written, Math.Min(maxTake, BlockSize - from)), out int hitBytes, out bool isShort))
            {
                Interlocked.Increment(ref _hits);
                HydrantMetrics.Shared.RecordCacheHit();
                written += hitBytes;
                if (isShort)
                {
                    break;
                }
                b++;
                continue;
            }

            // Find contiguous run of missing blocks (not known on disk and not already in-flight).
            long runStart = b;
            long runEnd = b;
            while (runEnd + 1 <= lastBlock)
            {
                string nextPath = BlockPath(blobDir, runEnd + 1);
                if (_knownBlocks.ContainsKey(nextPath) || _inflight.ContainsKey(nextPath))
                {
                    break;
                }
                runEnd++;
            }

            if (runEnd > runStart && !_inflight.ContainsKey(path))
            {
                int runBlocks = (int)(runEnd - runStart + 1);
                int fetchLen = runBlocks * BlockSize;
                long fetchOffset = runStart * BlockSize;
                byte[] rented = ArrayPool<byte>.Shared.Rent(fetchLen);
                bool handedOff = false;
                try
                {
                    Interlocked.Add(ref _misses, runBlocks);
                    for (int i = 0; i < runBlocks; i++)
                    {
                        HydrantMetrics.Shared.RecordCacheMiss();
                    }

                    int fetched = await _inner.ReadRangeAsync(
                        sha256Hex,
                        fetchOffset,
                        rented.AsMemory(0, fetchLen),
                        cancellationToken).ConfigureAwait(false);

                    if (fetched <= 0)
                    {
                        break;
                    }

                    // Copy requested portion straight into destination immediately
                    int copyFrom = (int)Math.Max(0, offset - fetchOffset);
                    if (copyFrom < fetched)
                    {
                        int copyLen = Math.Min(fetched - copyFrom, destination.Length - written);
                        rented.AsSpan(copyFrom, copyLen).CopyTo(destination.Span.Slice(written, copyLen));
                        written += copyLen;
                    }

                    // Persist each fetched block: async write-behind keeps cold reads at full network speed
                    if (_writeQueue is not null && Volatile.Read(ref _disposed) == 0 &&
                        _writeQueue.Writer.TryWrite(new PendingCacheWrite(blobDir, null, runStart, runBlocks, rented, fetched, ReturnToArrayPool: true)))
                    {
                        handedOff = true;
                    }
                    else
                    {
                        for (int i = 0; i < runBlocks; i++)
                        {
                            int sliceOff = i * BlockSize;
                            if (sliceOff >= fetched)
                            {
                                break;
                            }
                            int sliceLen = Math.Min(BlockSize, fetched - sliceOff);
                            StoreBlock(BlockPath(blobDir, runStart + i), rented.AsSpan(sliceOff, sliceLen));
                        }
                    }

                    if (fetched < fetchLen)
                    {
                        break; // Reached EOF
                    }
                }
                finally
                {
                    if (!handedOff)
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                    }
                }

                b = runEnd + 1;
                continue;
            }

            // Single block miss (or already in-flight): coalesce concurrent readers via _inflight
            byte[] block = await GetOrFetchSingleBlockAsync(sha256Hex, b, path, cancellationToken).ConfigureAwait(false);
            if (from >= block.Length)
            {
                break;
            }
            int take = Math.Min(block.Length - from, destination.Length - written);
            block.AsSpan(from, take).CopyTo(destination.Span.Slice(written, take));
            written += take;
            if (block.Length < BlockSize)
            {
                break;
            }
            b++;
        }

        return written;
    }

    private bool AllBlocksKnown(string blobDir, long firstBlock, long lastBlock)
    {
        for (long b = firstBlock; b <= lastBlock; b++)
        {
            if (!_knownBlocks.ContainsKey(BlockPath(blobDir, b)))
            {
                return false;
            }
        }
        return true;
    }

    private bool TryReadAllBlocksParallel(
        string blobDir,
        long firstBlock,
        long lastBlock,
        long offset,
        Memory<byte> destination,
        out int totalBytes)
    {
        totalBytes = 0;
        int count = (int)(lastBlock - firstBlock + 1);
        int failed = 0;
        int shortBlockIndex = int.MaxValue;
        int[] blockBytes = ArrayPool<int>.Shared.Rent(count);
        try
        {
            Parallel.For(
                0,
                count,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Min(4, count) },
                i =>
                {
                    if (Volatile.Read(ref failed) != 0)
                    {
                        return;
                    }
                    long b = firstBlock + i;
                    long blockStart = b * BlockSize;
                    int from = (int)Math.Max(0, offset - blockStart);
                    int dstOff = (int)Math.Max(0, blockStart - offset);
                    int maxTake = Math.Min(BlockSize - from, destination.Length - dstOff);
                    if (maxTake <= 0)
                    {
                        blockBytes[i] = 0;
                        return;
                    }

                    string path = BlockPath(blobDir, b);
                    if (!TryReadBlockInto(path, from, destination.Span.Slice(dstOff, maxTake), out int got, out bool isShort))
                    {
                        Volatile.Write(ref failed, 1);
                        return;
                    }
                    blockBytes[i] = got;
                    if (isShort)
                    {
                        int cur;
                        while (i < (cur = Volatile.Read(ref shortBlockIndex)))
                        {
                            if (Interlocked.CompareExchange(ref shortBlockIndex, i, cur) == cur)
                            {
                                break;
                            }
                        }
                    }
                });

            if (Volatile.Read(ref failed) != 0)
            {
                return false;
            }

            int limit = Math.Min(count, shortBlockIndex == int.MaxValue ? count : shortBlockIndex + 1);
            int sum = 0;
            for (int i = 0; i < limit; i++)
            {
                sum += blockBytes[i];
            }
            Interlocked.Add(ref _hits, limit);
            for (int i = 0; i < limit; i++)
            {
                HydrantMetrics.Shared.RecordCacheHit();
            }
            totalBytes = sum;
            return true;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(blockBytes);
        }
    }

    private async Task<byte[]> GetOrFetchSingleBlockAsync(string blobId, long block, string path, CancellationToken ct)
    {
        // Single-flight: concurrent readers of one missing block share one upstream fetch.
        // The shared fetch is not tied to any single reader's cancellation token.
        Task<byte[]> fetch = _inflight.GetOrAdd(path, _ => FetchAndStoreAsync(blobId, block, path));
        try
        {
            return await fetch.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (fetch.IsCompleted)
            {
                _inflight.TryRemove(new KeyValuePair<string, Task<byte[]>>(path, fetch));
            }
        }
    }

    private async Task<byte[]> FetchAndStoreAsync(string blobId, long block, string path)
    {
        Interlocked.Increment(ref _misses);
        HydrantMetrics.Shared.RecordCacheMiss();
        byte[] data = await _inner.ReadRangeAsync(blobId, block * BlockSize, BlockSize, CancellationToken.None).ConfigureAwait(false);
        if (data.Length > 0)
        {
            if (_writeQueue is null || Volatile.Read(ref _disposed) != 0 ||
                !_writeQueue.Writer.TryWrite(new PendingCacheWrite(null, path, block, 1, data, data.Length, ReturnToArrayPool: false)))
            {
                StoreBlock(path, data);
            }
        }
        return data;
    }

    /// <summary>
    /// Zero-allocation verified read of a cached block directly into <paramref name="destination"/>.
    /// Uses <see cref="RandomAccess.Read"/> into a pooled buffer and stack-allocated SHA-256 verification.
    /// </summary>
    private bool TryReadBlockInto(string path, int from, Span<byte> destination, out int bytesCopied, out bool isShortBlock)
    {
        bytesCopied = 0;
        isShortBlock = false;
        byte[] rented = ArrayPool<byte>.Shared.Rent(FullFileBytes);
        try
        {
            using SafeFileHandle handle = File.OpenHandle(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                FileOptions.SequentialScan);

            long fileLen = RandomAccess.GetLength(handle);
            if (fileLen <= TrailerBytes || fileLen > FullFileBytes)
            {
                handle.Dispose();
                DeleteBad(path, Math.Max(0, fileLen));
                return false;
            }

            int totalLen = (int)fileLen;
            int totalRead = 0;
            while (totalRead < totalLen)
            {
                int n = RandomAccess.Read(handle, rented.AsSpan(totalRead, totalLen - totalRead), totalRead);
                if (n == 0)
                {
                    break;
                }
                totalRead += n;
            }

            if (totalRead != totalLen)
            {
                handle.Dispose();
                DeleteBad(path, totalLen);
                return false;
            }

            int dataLen = totalLen - TrailerBytes;
            Span<byte> expected = stackalloc byte[TrailerBytes];
            SHA256.TryHashData(rented.AsSpan(0, dataLen), expected, out _);
            if (!CryptographicOperations.FixedTimeEquals(expected, rented.AsSpan(dataLen, TrailerBytes)))
            {
                handle.Dispose();
                Interlocked.Increment(ref _corruptRefetches);
                DeleteBad(path, totalLen);
                return false;
            }

            _knownBlocks[path] = DateTime.UtcNow.Ticks;
            isShortBlock = dataLen < BlockSize;
            if (from < dataLen)
            {
                int take = Math.Min(dataLen - from, destination.Length);
                rented.AsSpan(from, take).CopyTo(destination);
                bytesCopied = take;
            }
            return true;
        }
        catch (IOException)
        {
            _knownBlocks.TryRemove(path, out _);
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private void DeleteBad(string path, long size)
    {
        _knownBlocks.TryRemove(path, out _);
        try
        {
            File.Delete(path);
            Interlocked.Add(ref _currentBytes, -size);
        }
        catch (IOException)
        {
        }
    }

    private void StoreBlock(string path, ReadOnlySpan<byte> data)
    {
        int totalLen = data.Length + TrailerBytes;
        byte[] rented = ArrayPool<byte>.Shared.Rent(totalLen);
        try
        {
            data.CopyTo(rented);
            SHA256.TryHashData(data, rented.AsSpan(data.Length, TrailerBytes), out _);

            string tmp = string.Concat(path, ".", Environment.CurrentManagedThreadId.ToString("x"), ".", Random.Shared.Next().ToString("x"), ".tmp");
            using (SafeFileHandle handle = File.OpenHandle(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                RandomAccess.Write(handle, rented.AsSpan(0, totalLen), 0);
            }

            if (_knownBlocks.ContainsKey(path))
            {
                File.Delete(tmp);
                return;
            }

            try
            {
                File.Move(tmp, path);
            }
            catch (IOException)
            {
                try { File.Delete(tmp); } catch { }
                return;
            }

            _knownBlocks[path] = DateTime.UtcNow.Ticks;
            Interlocked.Add(ref _currentBytes, totalLen);
        }
        catch (IOException)
        {
            return; // cache is best-effort
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        if (Interlocked.Read(ref _currentBytes) > _maxBytes)
        {
            Evict();
        }
    }

    private void Evict()
    {
        lock (_evictLock)
        {
            if (Interlocked.Read(ref _currentBytes) <= _maxBytes)
            {
                return;
            }
            var files = new DirectoryInfo(_dir).EnumerateFiles("*.blk", SearchOption.AllDirectories)
                .OrderBy(f => _knownBlocks.TryGetValue(f.FullName, out long ts) ? ts : f.LastWriteTimeUtc.Ticks)
                .ThenBy(f => f.LastWriteTimeUtc)
                .ToList();
            long target = _maxBytes * 9 / 10;
            foreach (FileInfo f in files)
            {
                if (Interlocked.Read(ref _currentBytes) <= target)
                {
                    break;
                }
                try
                {
                    long len = f.Length;
                    f.Delete();
                    _knownBlocks.TryRemove(f.FullName, out _);
                    Interlocked.Add(ref _currentBytes, -len);
                    Interlocked.Increment(ref _evictions);
                    HydrantMetrics.Shared.RecordCacheEviction();
                }
                catch (IOException)
                {
                }
            }
        }
    }
}
