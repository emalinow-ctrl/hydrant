using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Hydrant.Core;

/// <summary>
/// Persistent local block cache in front of any <see cref="IBlobStore"/>. Data is cached in aligned 64 KB blocks,
/// one file per block with a SHA-256 trailer so on-disk corruption/tampering is detected and refetched.
/// Concurrent misses for the same block are coalesced into one upstream read; total size is bounded with
/// least-recently-used eviction. Survives process restarts.
/// </summary>
public sealed class TieredCacheBlobStore : IBlobStore
{
    public const int BlockSize = 65_536;
    private const int TrailerBytes = 32;

    private readonly IBlobStore _inner;
    private readonly string _dir;
    private readonly long _maxBytes;
    private readonly ConcurrentDictionary<string, Task<byte[]>> _inflight = new();
    private readonly Lock _evictLock = new();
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

    public TieredCacheBlobStore(IBlobStore inner, string cacheDirectory, long maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, BlockSize);
        _inner = inner;
        _dir = Path.GetFullPath(cacheDirectory);
        _maxBytes = maxBytes;
        Directory.CreateDirectory(_dir);
        long total = 0;
        foreach (string f in Directory.EnumerateFiles(_dir, "*.blk", SearchOption.AllDirectories))
        {
            total += new FileInfo(f).Length;
        }
        _currentBytes = total;
    }

    private string BlockPath(string blobId, long block)
    {
        string safe = blobId.Length >= 2 ? blobId : blobId.PadRight(2, '0');
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            safe = safe.Replace(c, '_');
        }
        return Path.Combine(_dir, safe[..2], safe, block.ToString("x") + ".blk");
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

        long firstBlock = offset / BlockSize;
        long lastBlock = (offset + destination.Length - 1) / BlockSize;
        int written = 0;
        for (long b = firstBlock; b <= lastBlock; b++)
        {
            byte[] block = await GetBlockAsync(sha256Hex, b, cancellationToken).ConfigureAwait(false);
            long blockStart = b * BlockSize;
            int from = (int)Math.Max(0, offset - blockStart);
            if (from >= block.Length)
            {
                break;
            }
            int take = (int)Math.Min(block.Length - from, destination.Length - written);
            block.AsSpan(from, take).CopyTo(destination.Span[written..]);
            written += take;
            if (block.Length < BlockSize)
            {
                break;
            }
        }
        return written;
    }

    private async Task<byte[]> GetBlockAsync(string blobId, long block, CancellationToken ct)
    {
        string path = BlockPath(blobId, block);
        byte[]? cached = TryReadBlock(path);
        if (cached is not null)
        {
            Interlocked.Increment(ref _hits);
            HydrantMetrics.Shared.RecordCacheHit();
            return cached;
        }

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
            StoreBlock(path, data);
        }
        return data;
    }

    private byte[]? TryReadBlock(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }
            byte[] raw = File.ReadAllBytes(path);
            if (raw.Length <= TrailerBytes)
            {
                DeleteBad(path, raw.Length);
                return null;
            }
            int dataLen = raw.Length - TrailerBytes;
            byte[] expected = SHA256.HashData(raw.AsSpan(0, dataLen));
            if (!CryptographicOperations.FixedTimeEquals(expected, raw.AsSpan(dataLen)))
            {
                Interlocked.Increment(ref _corruptRefetches);
                DeleteBad(path, raw.Length);
                return null;
            }
            File.SetLastAccessTimeUtc(path, DateTime.UtcNow);
            return raw[..dataLen];
        }
        catch (IOException)
        {
            return null;
        }
    }

    private void DeleteBad(string path, long size)
    {
        try
        {
            File.Delete(path);
            Interlocked.Add(ref _currentBytes, -size);
        }
        catch (IOException)
        {
        }
    }

    private void StoreBlock(string path, byte[] data)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(data);
                fs.Write(SHA256.HashData(data));
            }
            long added = data.Length + TrailerBytes;
            if (File.Exists(path))
            {
                File.Delete(tmp);
                return;
            }
            File.Move(tmp, path);
            Interlocked.Add(ref _currentBytes, added);
        }
        catch (IOException)
        {
            return; // cache is best-effort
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
                .OrderBy(f => f.LastAccessTimeUtc).ThenBy(f => f.LastWriteTimeUtc).ToList();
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
