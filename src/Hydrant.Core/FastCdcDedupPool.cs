using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Hydrant.Core;

/// <summary>
/// Allocation-free 256-bit SHA-256 digest value type used as a dictionary key in <see cref="FastCdcDedupPool"/>.
/// </summary>
public readonly record struct ChunkDigest(ulong A, ulong B, ulong C, ulong D)
{
    public static ChunkDigest FromSpan(ReadOnlySpan<byte> sha256Bytes)
    {
        if (sha256Bytes.Length < 32)
        {
            throw new ArgumentException("Expected 32-byte SHA-256 digest.", nameof(sha256Bytes));
        }
        return new ChunkDigest(
            BitConverter.ToUInt64(sha256Bytes[0..8]),
            BitConverter.ToUInt64(sha256Bytes[8..16]),
            BitConverter.ToUInt64(sha256Bytes[16..24]),
            BitConverter.ToUInt64(sha256Bytes[24..32]));
    }

    public void WriteTo(Span<byte> destination)
    {
        BitConverter.TryWriteBytes(destination[0..8], A);
        BitConverter.TryWriteBytes(destination[8..16], B);
        BitConverter.TryWriteBytes(destination[16..24], C);
        BitConverter.TryWriteBytes(destination[24..32], D);
    }

    public bool MatchesBytes(ReadOnlySpan<byte> sha256Bytes)
    {
        Span<byte> expected = stackalloc byte[32];
        WriteTo(expected);
        return CryptographicOperations.FixedTimeEquals(expected, sha256Bytes);
    }
}

public readonly record struct ChunkLocation(long PackOffset, int Length);

/// <summary>
/// Shared cross-mount content-addressed NVMe chunk pack (<c>cdc-chunks.dat</c> + <c>cdc-chunks.idx</c>).
/// Deduplicates identical FastCDC chunks across different blobs, versions, and remounts by SHA-256.
/// </summary>
public sealed class FastCdcDedupPool : IDisposable, IChunkStore
{
    private const int IndexRecordBytes = 32 + 8 + 4; // 32B SHA-256 + 8B pack offset + 4B length

    private readonly SafeFileHandle _packHandle;
    private readonly SafeFileHandle _indexHandle;
    private readonly ConcurrentDictionary<ChunkDigest, ChunkLocation> _index = new();
    private readonly Lock _appendLock = new();
    private long _nextPackOffset;
    private long _nextIndexOffset;
    private long _uniqueChunks;
    private long _uniqueBytes;
    private long _reusedChunks;
    private long _reusedBytes;
    private int _disposed;

    public long UniqueChunksStored => Interlocked.Read(ref _uniqueChunks);
    public long UniqueBytesStored => Interlocked.Read(ref _uniqueBytes);
    public long DedupChunksReused => Interlocked.Read(ref _reusedChunks);
    public long DedupBytesSaved => Interlocked.Read(ref _reusedBytes);

    public FastCdcDedupPool(string cacheDirectory)
    {
        Directory.CreateDirectory(cacheDirectory);
        string packPath = Path.Combine(cacheDirectory, "cdc-chunks.dat");
        string idxPath = Path.Combine(cacheDirectory, "cdc-chunks.idx");

        _packHandle = File.OpenHandle(
            packPath,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete,
            FileOptions.RandomAccess);

        _indexHandle = File.OpenHandle(
            idxPath,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete,
            FileOptions.RandomAccess);

        LoadExistingIndex();
    }

    private void LoadExistingIndex()
    {
        long idxLen = RandomAccess.GetLength(_indexHandle);
        long packLen = RandomAccess.GetLength(_packHandle);
        long recordCount = idxLen / IndexRecordBytes;
        _nextIndexOffset = recordCount * IndexRecordBytes;
        _nextPackOffset = packLen;

        if (recordCount == 0)
        {
            return;
        }

        byte[] buf = ArrayPool<byte>.Shared.Rent((int)Math.Min(idxLen, 1024 * 1024));
        try
        {
            long pos = 0;
            long remaining = recordCount;
            while (remaining > 0)
            {
                int maxRecs = buf.Length / IndexRecordBytes;
                int batch = (int)Math.Min(remaining, maxRecs);
                int n = RandomAccess.Read(_indexHandle, buf.AsSpan(0, batch * IndexRecordBytes), pos);
                int gotRecs = n / IndexRecordBytes;
                if (gotRecs <= 0)
                {
                    break;
                }

                for (int i = 0; i < gotRecs; i++)
                {
                    int off = i * IndexRecordBytes;
                    ChunkDigest digest = ChunkDigest.FromSpan(buf.AsSpan(off, 32));
                    long packOff = BitConverter.ToInt64(buf, off + 32);
                    int len = BitConverter.ToInt32(buf, off + 40);
                    if (len > 0 && packOff >= 0 && packOff + len <= packLen)
                    {
                        if (_index.TryAdd(digest, new ChunkLocation(packOff, len)))
                        {
                            Interlocked.Increment(ref _uniqueChunks);
                            Interlocked.Add(ref _uniqueBytes, len);
                        }
                    }
                }

                pos += (long)gotRecs * IndexRecordBytes;
                remaining -= gotRecs;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    public ChunkLocation PutChunk(ReadOnlySpan<byte> chunkData, out ChunkDigest digest, out bool wasDedupHit)
    {
        Span<byte> hashBuf = stackalloc byte[32];
        SHA256.TryHashData(chunkData, hashBuf, out _);
        digest = ChunkDigest.FromSpan(hashBuf);

        if (_index.TryGetValue(digest, out ChunkLocation existing))
        {
            wasDedupHit = true;
            Interlocked.Increment(ref _reusedChunks);
            Interlocked.Add(ref _reusedBytes, chunkData.Length);
            return existing;
        }

        lock (_appendLock)
        {
            if (_index.TryGetValue(digest, out existing))
            {
                wasDedupHit = true;
                Interlocked.Increment(ref _reusedChunks);
                Interlocked.Add(ref _reusedBytes, chunkData.Length);
                return existing;
            }

            long packOff = _nextPackOffset;
            RandomAccess.Write(_packHandle, chunkData, packOff);
            _nextPackOffset = packOff + chunkData.Length;

            Span<byte> rec = stackalloc byte[IndexRecordBytes];
            hashBuf.CopyTo(rec[0..32]);
            BitConverter.TryWriteBytes(rec[32..40], packOff);
            BitConverter.TryWriteBytes(rec[40..44], chunkData.Length);
            RandomAccess.Write(_indexHandle, rec, _nextIndexOffset);
            _nextIndexOffset += IndexRecordBytes;

            var loc = new ChunkLocation(packOff, chunkData.Length);
            _index[digest] = loc;
            Interlocked.Increment(ref _uniqueChunks);
            Interlocked.Add(ref _uniqueBytes, chunkData.Length);
            wasDedupHit = false;
            return loc;
        }
    }

    public bool TryGetLocation(ChunkDigest digest, out ChunkLocation location)
        => _index.TryGetValue(digest, out location);

    bool IChunkStore.Contains(ChunkDigest digest) => _index.ContainsKey(digest);

    ChunkDigest IChunkStore.Put(ReadOnlySpan<byte> chunk, out bool alreadyStored)
    {
        PutChunk(chunk, out ChunkDigest digest, out alreadyStored);
        return digest;
    }

    bool IChunkStore.TryRead(ChunkDigest digest, Span<byte> destination, out int bytesRead)
        => TryReadVerifiedChunk(digest, destination, out bytesRead);

    public bool TryReadVerifiedChunk(ChunkDigest digest, Span<byte> destination, out int bytesRead)
    {
        bytesRead = 0;
        if (!_index.TryGetValue(digest, out ChunkLocation loc) || loc.Length > destination.Length)
        {
            return false;
        }

        int total = 0;
        while (total < loc.Length)
        {
            int n = RandomAccess.Read(_packHandle, destination.Slice(total, loc.Length - total), loc.PackOffset + total);
            if (n == 0)
            {
                return false;
            }
            total += n;
        }

        Span<byte> actualHash = stackalloc byte[32];
        SHA256.TryHashData(destination[..loc.Length], actualHash, out _);
        if (!digest.MatchesBytes(actualHash))
        {
            return false;
        }

        bytesRead = loc.Length;
        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _packHandle.Dispose();
        _indexHandle.Dispose();
    }
}
