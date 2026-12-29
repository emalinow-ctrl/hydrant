using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace Hydrant.Core;

/// <summary>
/// High-throughput persistent NVMe block cache backed by one NTFS sparse file (<c>FSCTL_SET_SPARSE</c>)
/// plus a compact SHA-256 block index per blob.
/// Replaces 16 separate 64 KB file open/write/close cycles per MiB with a single <see cref="RandomAccess"/>
/// syscall on one open handle, while preserving per-64 KB SHA-256 tamper detection and sparse disk usage.
/// </summary>
public sealed partial class SparseNvmeCacheBlobStore : IBlobStore, IDisposable
{
    public const int BlockSize = 65_536;
    private const int HashBytes = 32;
    private const int IndexRecordBytes = 4 + HashBytes; // int32 validLen + 32-byte SHA-256
    private const int RecipeRecordBytes = 8 + 4 + HashBytes; // int64 blobOffset + int32 len + 32-byte SHA-256
    private const uint FsctlSetSparse = 0x000900C4;

    private readonly IBlobStore _inner;
    private readonly string _dir;
    private readonly long _maxBytes;
    private readonly bool _enableDedup;
    private readonly FastCdcDedupPool? _dedupPool;
    private readonly ConcurrentDictionary<string, BlobSlot> _blobs = new(StringComparer.Ordinal);
    private readonly Channel<PendingWrite>? _writeQueue;
    private readonly Task[]? _writeWorkers;
    private int _disposed;
    private long _currentBytes;
    private long _hits;
    private long _misses;
    private long _corruptRefetches;

    public long Hits => Interlocked.Read(ref _hits);
    public long Misses => Interlocked.Read(ref _misses);
    public long CorruptRefetches => Interlocked.Read(ref _corruptRefetches);
    public long CachedBytes => _dedupPool is not null ? _dedupPool.UniqueBytesStored : Interlocked.Read(ref _currentBytes);
    public bool DedupEnabled => _enableDedup;
    public long DedupChunksReused => _dedupPool?.DedupChunksReused ?? 0;
    public long DedupBytesSaved => _dedupPool?.DedupBytesSaved ?? 0;
    public long DedupUniqueChunks => _dedupPool?.UniqueChunksStored ?? 0;
    public long DedupUniqueBytes => _dedupPool?.UniqueBytesStored ?? 0;

    public SparseNvmeCacheBlobStore(
        IBlobStore inner,
        string cacheDirectory,
        long maxBytes,
        bool asyncWriteBehind = true,
        bool enableDedup = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, BlockSize);
        _inner = inner;
        _dir = Path.GetFullPath(cacheDirectory);
        _maxBytes = maxBytes;
        _enableDedup = enableDedup;
        Directory.CreateDirectory(_dir);

        if (enableDedup)
        {
            _dedupPool = new FastCdcDedupPool(_dir);
        }

        if (asyncWriteBehind)
        {
            _writeQueue = Channel.CreateBounded<PendingWrite>(new BoundedChannelOptions(32)
            {
                SingleReader = false,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
            });
            _writeWorkers = new Task[2];
            for (int i = 0; i < _writeWorkers.Length; i++)
            {
                _writeWorkers[i] = Task.Run(WriteBehindLoopAsync);
            }
        }
    }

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

        BlobSlot slot = GetOrOpenBlob(sha256Hex);
        if (_enableDedup)
        {
            return await ReadRangeDedupAsync(slot, sha256Hex, offset, destination, cancellationToken).ConfigureAwait(false);
        }

        long firstBlock = offset / BlockSize;
        long lastBlock = (offset + destination.Length - 1) / BlockSize;

        // Fast path: entire requested range is already cached -> ONE RandomAccess.Read syscall + SHA-256 verify!
        if (slot.AreAllBlocksPresent(firstBlock, lastBlock))
        {
            if (TryReadVerifiedRange(slot, firstBlock, lastBlock, offset, destination.Span, out int hitBytes))
            {
                long count = lastBlock - firstBlock + 1;
                Interlocked.Add(ref _hits, count);
                for (long i = 0; i < count; i++)
                {
                    HydrantMetrics.Shared.RecordCacheHit();
                }
                return hitBytes;
            }
        }

        // Cache miss (full or partial): fetch directly from upstream in ONE call!
        // If already block-aligned, read straight into destination with zero extra copy.
        bool alignedStart = (offset % BlockSize) == 0;
        bool alignedLen = (destination.Length % BlockSize) == 0;
        long blockCount = lastBlock - firstBlock + 1;
        Interlocked.Add(ref _misses, blockCount);
        for (long i = 0; i < blockCount; i++)
        {
            HydrantMetrics.Shared.RecordCacheMiss();
        }

        if (alignedStart && alignedLen)
        {
            int fetched = await _inner.ReadRangeAsync(sha256Hex, offset, destination, cancellationToken).ConfigureAwait(false);
            if (fetched > 0)
            {
                EnqueueOrPersist(slot, firstBlock, destination.Span[..fetched]);
            }
            return fetched;
        }

        // Unaligned miss: fetch enclosing 64 KB-aligned span so full blocks can be SHA-256 cached.
        long alignedOff = firstBlock * BlockSize;
        int alignedBytes = (int)(blockCount * BlockSize);
        byte[] tmp = ArrayPool<byte>.Shared.Rent(alignedBytes);
        bool handedOff = false;
        try
        {
            int fetched = await _inner.ReadRangeAsync(sha256Hex, alignedOff, tmp.AsMemory(0, alignedBytes), cancellationToken).ConfigureAwait(false);
            if (fetched <= 0)
            {
                return 0;
            }

            int copyFrom = (int)(offset - alignedOff);
            int copied = 0;
            if (copyFrom < fetched)
            {
                copied = Math.Min(fetched - copyFrom, destination.Length);
                tmp.AsSpan(copyFrom, copied).CopyTo(destination.Span);
            }

            if (TryEnqueueOwnedBuffer(slot, firstBlock, tmp, fetched))
            {
                handedOff = true;
            }
            else
            {
                PersistBlocksSync(slot, firstBlock, tmp.AsSpan(0, fetched));
            }

            return copied;
        }
        finally
        {
            if (!handedOff)
            {
                ArrayPool<byte>.Shared.Return(tmp);
            }
        }
    }

    private void EnqueueOrPersist(BlobSlot slot, long startBlock, ReadOnlySpan<byte> data)
    {
        if (Interlocked.Read(ref _currentBytes) >= _maxBytes)
        {
            return;
        }

        if (_writeQueue is not null && Volatile.Read(ref _disposed) == 0)
        {
            byte[] copy = ArrayPool<byte>.Shared.Rent(data.Length);
            data.CopyTo(copy);
            if (_writeQueue.Writer.TryWrite(new PendingWrite(slot, startBlock, copy, data.Length)))
            {
                return;
            }
            ArrayPool<byte>.Shared.Return(copy);
            // Queue is temporarily saturated under peak burst — skip caching this chunk rather than
            // stalling the read hot path on synchronous disk I/O.
            return;
        }

        PersistBlocksSync(slot, startBlock, data);
    }

    private bool TryEnqueueOwnedBuffer(BlobSlot slot, long startBlock, byte[] pooledBuf, int validLen)
    {
        if (Interlocked.Read(ref _currentBytes) >= _maxBytes)
        {
            return false;
        }

        if (_writeQueue is not null && Volatile.Read(ref _disposed) == 0)
        {
            return _writeQueue.Writer.TryWrite(new PendingWrite(slot, startBlock, pooledBuf, validLen));
        }

        return false;
    }

    private async Task WriteBehindLoopAsync()
    {
        ChannelReader<PendingWrite> reader = _writeQueue!.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (reader.TryRead(out PendingWrite item))
            {
                try
                {
                    if (_enableDedup)
                    {
                        PersistDedupSpanSync(item.Slot, item.StartBlock, item.Buffer.AsSpan(0, item.ValidBytes));
                    }
                    else
                    {
                        PersistBlocksSync(item.Slot, item.StartBlock, item.Buffer.AsSpan(0, item.ValidBytes));
                    }
                }
                catch
                {
                    // Best-effort persistence; read already succeeded.
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(item.Buffer);
                }
            }
        }
    }

    private void PersistBlocksSync(BlobSlot slot, long startBlock, ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        long fileOffset = startBlock * BlockSize;
        // 1 single RandomAccess.Write syscall for the entire contiguous span (e.g. 1 MiB)!
        RandomAccess.Write(slot.DataHandle!, data, fileOffset);

        int offset = 0;
        long b = startBlock;
        Span<byte> hashBuf = stackalloc byte[HashBytes];
        Span<byte> idxRec = stackalloc byte[IndexRecordBytes];
        while (offset < data.Length)
        {
            int len = Math.Min(BlockSize, data.Length - offset);
            SHA256.TryHashData(data.Slice(offset, len), hashBuf, out _);

            BitConverter.TryWriteBytes(idxRec[..4], len);
            hashBuf.CopyTo(idxRec[4..]);
            RandomAccess.Write(slot.IndexHandle!, idxRec, b * IndexRecordBytes);

            if (slot.RecordBlock(b, len, hashBuf))
            {
                Interlocked.Add(ref _currentBytes, len);
            }

            offset += len;
            b++;
        }
    }

    private bool TryReadVerifiedRange(
        BlobSlot slot,
        long firstBlock,
        long lastBlock,
        long offset,
        Span<byte> destination,
        out int bytesCopied)
    {
        bytesCopied = 0;
        long blockCount = lastBlock - firstBlock + 1;
        long alignedOff = firstBlock * BlockSize;
        int totalAligned = (int)(blockCount * BlockSize);

        // Compute expected total valid bytes from the in-memory index
        int expectedValidTotal = 0;
        for (long b = firstBlock; b <= lastBlock; b++)
        {
            if (!slot.TryGetBlockMeta(b, out int bLen, out _))
            {
                return false;
            }
            expectedValidTotal += bLen;
            if (bLen < BlockSize)
            {
                break;
            }
        }

        bool alignedDirect = (offset == alignedOff) && (destination.Length >= expectedValidTotal);
        byte[]? rented = alignedDirect ? null : ArrayPool<byte>.Shared.Rent(totalAligned);
        try
        {
            Span<byte> readBuf = alignedDirect
                ? destination[..expectedValidTotal]
                : rented!.AsSpan(0, expectedValidTotal);

            // ONE RandomAccess.Read syscall for the entire range (e.g. 1 MiB)!
            int totalRead = 0;
            while (totalRead < expectedValidTotal)
            {
                int n = RandomAccess.Read(slot.DataHandle!, readBuf[totalRead..], alignedOff + totalRead);
                if (n == 0)
                {
                    break;
                }
                totalRead += n;
            }

            if (totalRead != expectedValidTotal)
            {
                slot.InvalidateRange(firstBlock, lastBlock);
                Interlocked.Increment(ref _corruptRefetches);
                return false;
            }

            // Verify every 64 KB block's SHA-256 against the index (hardware SHA-NI accelerated)
            Span<byte> actualHash = stackalloc byte[HashBytes];
            int pos = 0;
            for (long b = firstBlock; b <= lastBlock && pos < totalRead; b++)
            {
                if (!slot.TryGetBlockMeta(b, out int bLen, out byte[] expectedHash))
                {
                    return false;
                }
                int sliceLen = Math.Min(bLen, totalRead - pos);
                SHA256.TryHashData(readBuf.Slice(pos, sliceLen), actualHash, out _);
                if (!CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
                {
                    slot.InvalidateBlock(b);
                    Interlocked.Increment(ref _corruptRefetches);
                    return false;
                }
                pos += sliceLen;
                if (bLen < BlockSize)
                {
                    break;
                }
            }

            if (alignedDirect)
            {
                bytesCopied = expectedValidTotal;
            }
            else
            {
                int copyFrom = (int)(offset - alignedOff);
                if (copyFrom < totalRead)
                {
                    bytesCopied = Math.Min(totalRead - copyFrom, destination.Length);
                    readBuf.Slice(copyFrom, bytesCopied).CopyTo(destination);
                }
            }

            return true;
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private BlobSlot GetOrOpenBlob(string blobId)
    {
        return _blobs.GetOrAdd(blobId, id =>
        {
            string safe = id.Length >= 2 ? id : id.PadRight(2, '0');
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                if (safe.IndexOf(c) >= 0) safe = safe.Replace(c, '_');
            }
            string dir = Path.Combine(_dir, safe[..2], safe);
            Directory.CreateDirectory(dir);

            if (_enableDedup)
            {
                string recipePath = Path.Combine(dir, "cdc.recipe");
                SafeFileHandle recipeHandle = File.OpenHandle(
                    recipePath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.ReadWrite | FileShare.Delete,
                    FileOptions.RandomAccess);
                var dedupSlot = new BlobSlot(recipeHandle);
                dedupSlot.LoadExistingRecipe();
                return dedupSlot;
            }

            string dataPath = Path.Combine(dir, "data.sparse");
            string idxPath = Path.Combine(dir, "hashes.idx");

            SafeFileHandle dataHandle = File.OpenHandle(
                dataPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete,
                FileOptions.RandomAccess);

            if (OperatingSystem.IsWindows())
            {
                TryMarkSparse(dataHandle);
            }

            SafeFileHandle idxHandle = File.OpenHandle(
                idxPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete,
                FileOptions.RandomAccess);

            var slot = new BlobSlot(dataHandle, idxHandle);
            long restoredBytes = slot.LoadExistingIndex();
            if (restoredBytes > 0)
            {
                Interlocked.Add(ref _currentBytes, restoredBytes);
            }
            return slot;
        });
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
        foreach (BlobSlot slot in _blobs.Values)
        {
            slot.Dispose();
        }
        _blobs.Clear();
        _dedupPool?.Dispose();
    }

    private async ValueTask<int> ReadRangeDedupAsync(
        BlobSlot slot,
        string sha256Hex,
        long offset,
        Memory<byte> destination,
        CancellationToken cancellationToken)
    {
        if (TryReadDedupRange(slot, offset, destination.Span, out int hitBytes))
        {
            Interlocked.Increment(ref _hits);
            HydrantMetrics.Shared.RecordCacheHit();
            return hitBytes;
        }

        Interlocked.Increment(ref _misses);
        HydrantMetrics.Shared.RecordCacheMiss();

        int fetched = await _inner.ReadRangeAsync(sha256Hex, offset, destination, cancellationToken).ConfigureAwait(false);
        if (fetched > 0)
        {
            EnqueueOrPersistDedup(slot, offset, destination.Span[..fetched]);
        }
        return fetched;
    }

    private bool TryReadDedupRange(BlobSlot slot, long offset, Span<byte> destination, out int bytesCopied)
    {
        bytesCopied = 0;
        FastCdcDedupPool pool = _dedupPool!;
        if (!slot.TryCollectCoveringSegments(offset, destination.Length, out List<CdcSegment>? segments) || segments is null || segments.Count == 0)
        {
            return false;
        }

        byte[] chunkBuf = ArrayPool<byte>.Shared.Rent(FastCdcChunker.DefaultMaxSize);
        try
        {
            long cursor = offset;
            int destPos = 0;
            foreach (CdcSegment seg in segments)
            {
                if (seg.BlobOffset > cursor)
                {
                    return false;
                }
                if (seg.Length > chunkBuf.Length)
                {
                    ArrayPool<byte>.Shared.Return(chunkBuf);
                    chunkBuf = ArrayPool<byte>.Shared.Rent(seg.Length);
                }
                if (!pool.TryReadVerifiedChunk(seg.Digest, chunkBuf.AsSpan(0, seg.Length), out int chunkRead) || chunkRead != seg.Length)
                {
                    Interlocked.Increment(ref _corruptRefetches);
                    return false;
                }

                int skip = (int)(cursor - seg.BlobOffset);
                int avail = chunkRead - skip;
                int take = Math.Min(avail, destination.Length - destPos);
                if (take > 0)
                {
                    chunkBuf.AsSpan(skip, take).CopyTo(destination.Slice(destPos, take));
                    destPos += take;
                    cursor += take;
                }
                if (destPos >= destination.Length)
                {
                    break;
                }
            }

            if (destPos == destination.Length)
            {
                bytesCopied = destPos;
                return true;
            }
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunkBuf);
        }
    }

    private void EnqueueOrPersistDedup(BlobSlot slot, long blobOffset, ReadOnlySpan<byte> data)
    {
        if (_dedupPool is null || _dedupPool.UniqueBytesStored >= _maxBytes)
        {
            return;
        }

        if (_writeQueue is not null && Volatile.Read(ref _disposed) == 0)
        {
            byte[] copy = ArrayPool<byte>.Shared.Rent(data.Length);
            data.CopyTo(copy);
            if (_writeQueue.Writer.TryWrite(new PendingWrite(slot, blobOffset, copy, data.Length)))
            {
                return;
            }
            ArrayPool<byte>.Shared.Return(copy);
            return;
        }

        PersistDedupSpanSync(slot, blobOffset, data);
    }

    private void PersistDedupSpanSync(BlobSlot slot, long blobOffset, ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty || _dedupPool is null)
        {
            return;
        }

        int pos = 0;
        while (pos < data.Length)
        {
            int cutLen = FastCdcChunker.FindCutPoint(data[pos..]);
            ReadOnlySpan<byte> slice = data.Slice(pos, cutLen);
            _dedupPool.PutChunk(slice, out ChunkDigest digest, out _);
            slot.RecordRecipeSegment(blobOffset + pos, cutLen, digest);
            pos += cutLen;
        }
    }

    private static void TryMarkSparse(SafeFileHandle handle)
    {
        _ = DeviceIoControl(handle, FsctlSetSparse, nint.Zero, 0, nint.Zero, 0, out _, nint.Zero);
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        nint lpInBuffer,
        uint nInBufferSize,
        nint lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        nint lpOverlapped);

    private readonly record struct PendingWrite(
        BlobSlot Slot,
        long StartBlock,
        byte[] Buffer,
        int ValidBytes);

    private readonly record struct CdcSegment(long BlobOffset, int Length, ChunkDigest Digest);

    private sealed class BlobSlot : IDisposable
    {
        public readonly SafeFileHandle? DataHandle;
        public readonly SafeFileHandle? IndexHandle;
        public readonly SafeFileHandle? RecipeHandle;
        private readonly ConcurrentDictionary<long, BlockMeta> _blocks = new();
        private readonly Lock _recipeLock = new();
        private readonly List<CdcSegment> _recipe = [];
        private long _nextRecipeOffset;

        public BlobSlot(SafeFileHandle dataHandle, SafeFileHandle indexHandle)
        {
            DataHandle = dataHandle;
            IndexHandle = indexHandle;
        }

        public BlobSlot(SafeFileHandle recipeHandle)
        {
            RecipeHandle = recipeHandle;
        }

        public void LoadExistingRecipe()
        {
            if (RecipeHandle is null) return;
            long len = RandomAccess.GetLength(RecipeHandle);
            long count = len / RecipeRecordBytes;
            _nextRecipeOffset = count * RecipeRecordBytes;
            if (count == 0) return;

            byte[] buf = ArrayPool<byte>.Shared.Rent((int)Math.Min(len, 1024 * 1024));
            try
            {
                long pos = 0;
                long rem = count;
                lock (_recipeLock)
                {
                    while (rem > 0)
                    {
                        int batch = (int)Math.Min(rem, buf.Length / RecipeRecordBytes);
                        int n = RandomAccess.Read(RecipeHandle, buf.AsSpan(0, batch * RecipeRecordBytes), pos);
                        int recs = n / RecipeRecordBytes;
                        if (recs <= 0) break;
                        for (int i = 0; i < recs; i++)
                        {
                            int off = i * RecipeRecordBytes;
                            long blobOff = BitConverter.ToInt64(buf, off);
                            int segLen = BitConverter.ToInt32(buf, off + 8);
                            ChunkDigest digest = ChunkDigest.FromSpan(buf.AsSpan(off + 12, HashBytes));
                            if (blobOff >= 0 && segLen > 0)
                            {
                                _recipe.Add(new CdcSegment(blobOff, segLen, digest));
                            }
                        }
                        pos += (long)recs * RecipeRecordBytes;
                        rem -= recs;
                    }
                    _recipe.Sort(static (a, b) => a.BlobOffset.CompareTo(b.BlobOffset));
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        public void RecordRecipeSegment(long blobOffset, int length, ChunkDigest digest)
        {
            if (RecipeHandle is null) return;
            Span<byte> rec = stackalloc byte[RecipeRecordBytes];
            BitConverter.TryWriteBytes(rec[0..8], blobOffset);
            BitConverter.TryWriteBytes(rec[8..12], length);
            digest.WriteTo(rec[12..]);

            lock (_recipeLock)
            {
                RandomAccess.Write(RecipeHandle, rec, _nextRecipeOffset);
                _nextRecipeOffset += RecipeRecordBytes;

                var seg = new CdcSegment(blobOffset, length, digest);
                if (_recipe.Count == 0 || _recipe[^1].BlobOffset <= blobOffset)
                {
                    _recipe.Add(seg);
                }
                else
                {
                    int idx = BinarySearchStart(blobOffset);
                    _recipe.Insert(idx, seg);
                }
            }
        }

        public bool TryCollectCoveringSegments(long offset, int length, out List<CdcSegment>? result)
        {
            result = null;
            long end = offset + length;
            lock (_recipeLock)
            {
                if (_recipe.Count == 0)
                {
                    return false;
                }

                // Find first segment whose end > offset
                int idx = BinarySearchStart(offset);
                if (idx > 0 && _recipe[idx - 1].BlobOffset + _recipe[idx - 1].Length > offset)
                {
                    idx--;
                }

                long cursor = offset;
                var list = new List<CdcSegment>(4);
                while (idx < _recipe.Count && cursor < end)
                {
                    CdcSegment seg = _recipe[idx];
                    if (seg.BlobOffset > cursor)
                    {
                        return false; // Gap!
                    }
                    long segEnd = seg.BlobOffset + seg.Length;
                    if (segEnd > cursor)
                    {
                        list.Add(seg);
                        cursor = segEnd;
                    }
                    idx++;
                }

                if (cursor < end)
                {
                    return false;
                }
                result = list;
                return true;
            }
        }

        private int BinarySearchStart(long blobOffset)
        {
            int lo = 0, hi = _recipe.Count;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (_recipe[mid].BlobOffset < blobOffset)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            return lo;
        }

        public long LoadExistingIndex()
        {
            if (IndexHandle is null) return 0;
            long idxLen = RandomAccess.GetLength(IndexHandle);
            if (idxLen < IndexRecordBytes)
            {
                return 0;
            }
            long count = idxLen / IndexRecordBytes;
            byte[] buf = ArrayPool<byte>.Shared.Rent((int)Math.Min(idxLen, 1024 * 1024));
            long totalDataBytes = 0;
            try
            {
                long filePos = 0;
                long blockIdx = 0;
                while (blockIdx < count)
                {
                    int toRead = (int)Math.Min(buf.Length - (buf.Length % IndexRecordBytes), (count - blockIdx) * IndexRecordBytes);
                    int n = RandomAccess.Read(IndexHandle, buf.AsSpan(0, toRead), filePos);
                    if (n < IndexRecordBytes) break;
                    int records = n / IndexRecordBytes;
                    for (int i = 0; i < records; i++)
                    {
                        int off = i * IndexRecordBytes;
                        int validLen = BitConverter.ToInt32(buf, off);
                        if (validLen > 0 && validLen <= BlockSize)
                        {
                            byte[] hash = buf.AsSpan(off + 4, HashBytes).ToArray();
                            _blocks[blockIdx + i] = new BlockMeta(validLen, hash);
                            totalDataBytes += validLen;
                        }
                    }
                    filePos += (long)records * IndexRecordBytes;
                    blockIdx += records;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
            return totalDataBytes;
        }

        public bool AreAllBlocksPresent(long first, long last)
        {
            for (long b = first; b <= last; b++)
            {
                if (!_blocks.ContainsKey(b))
                {
                    return false;
                }
            }
            return true;
        }

        public bool TryGetBlockMeta(long block, out int validLen, out byte[] hash)
        {
            if (_blocks.TryGetValue(block, out BlockMeta meta))
            {
                validLen = meta.ValidLen;
                hash = meta.Hash;
                return true;
            }
            validLen = 0;
            hash = [];
            return false;
        }

        public bool RecordBlock(long block, int validLen, ReadOnlySpan<byte> hash)
        {
            bool isNew = !_blocks.ContainsKey(block);
            _blocks[block] = new BlockMeta(validLen, hash.ToArray());
            return isNew;
        }

        public void InvalidateBlock(long block)
        {
            _blocks.TryRemove(block, out _);
            if (IndexHandle is null) return;
            Span<byte> zero = stackalloc byte[4];
            zero.Clear();
            try { RandomAccess.Write(IndexHandle, zero, block * IndexRecordBytes); } catch { }
        }

        public void InvalidateRange(long first, long last)
        {
            for (long b = first; b <= last; b++)
            {
                InvalidateBlock(b);
            }
        }

        public void Dispose()
        {
            DataHandle?.Dispose();
            IndexHandle?.Dispose();
            RecipeHandle?.Dispose();
        }
    }

    private readonly record struct BlockMeta(int ValidLen, byte[] Hash);
}
