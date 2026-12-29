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
    private const uint FsctlSetSparse = 0x000900C4;

    private readonly IBlobStore _inner;
    private readonly string _dir;
    private readonly long _maxBytes;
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
    public long CachedBytes => Interlocked.Read(ref _currentBytes);

    public SparseNvmeCacheBlobStore(IBlobStore inner, string cacheDirectory, long maxBytes, bool asyncWriteBehind = true)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, BlockSize);
        _inner = inner;
        _dir = Path.GetFullPath(cacheDirectory);
        _maxBytes = maxBytes;
        Directory.CreateDirectory(_dir);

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
                    PersistBlocksSync(item.Slot, item.StartBlock, item.Buffer.AsSpan(0, item.ValidBytes));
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
        RandomAccess.Write(slot.DataHandle, data, fileOffset);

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
            RandomAccess.Write(slot.IndexHandle, idxRec, b * IndexRecordBytes);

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
                int n = RandomAccess.Read(slot.DataHandle, readBuf[totalRead..], alignedOff + totalRead);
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

    private sealed class BlobSlot(SafeFileHandle dataHandle, SafeFileHandle indexHandle) : IDisposable
    {
        public readonly SafeFileHandle DataHandle = dataHandle;
        public readonly SafeFileHandle IndexHandle = indexHandle;
        private readonly ConcurrentDictionary<long, BlockMeta> _blocks = new();

        public long LoadExistingIndex()
        {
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
            DataHandle.Dispose();
            IndexHandle.Dispose();
        }
    }

    private readonly record struct BlockMeta(int ValidLen, byte[] Hash);
}
