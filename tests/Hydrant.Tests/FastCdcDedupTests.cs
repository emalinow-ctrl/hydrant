using System.Security.Cryptography;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class FastCdcDedupTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"hydrant-cdc-test-{Guid.NewGuid():N}");

    public FastCdcDedupTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void FastCdcChunkerIsShiftInvariantUnderFrontInsertion()
    {
        byte[] v1 = new byte[4 * 1024 * 1024];
        new Random(1234).NextBytes(v1);

        // Insert 37 KB near the start (shifts every fixed-block offset!)
        byte[] insert = new byte[37_000];
        new Random(5678).NextBytes(insert);
        byte[] v2 = new byte[v1.Length + insert.Length];
        v1.AsSpan(0, 65_536).CopyTo(v2);
        insert.CopyTo(v2.AsSpan(65_536));
        v1.AsSpan(65_536).CopyTo(v2.AsSpan(65_536 + insert.Length));

        var chunks1 = new List<(int Offset, int Length)>();
        FastCdcChunker.Chunk(v1, chunks1);
        var hashes1 = new HashSet<ChunkDigest>();
        Span<byte> h = stackalloc byte[32];
        foreach (var (off, len) in chunks1)
        {
            Assert.InRange(len, 1, FastCdcChunker.DefaultMaxSize);
            SHA256.TryHashData(v1.AsSpan(off, len), h, out _);
            hashes1.Add(ChunkDigest.FromSpan(h));
        }

        var chunks2 = new List<(int Offset, int Length)>();
        FastCdcChunker.Chunk(v2, chunks2);
        long reusedBytes = 0;
        foreach (var (off, len) in chunks2)
        {
            SHA256.TryHashData(v2.AsSpan(off, len), h, out _);
            if (hashes1.Contains(ChunkDigest.FromSpan(h)))
            {
                reusedBytes += len;
            }
        }

        double reuseRatio = (double)reusedBytes / v2.Length;
        Assert.True(reuseRatio >= 0.85, $"Expected >= 85% FastCDC reuse after 37 KB front insertion, got {reuseRatio:P2}.");
    }

    [Fact]
    public async Task SparseNvmeCacheDedupReusesChunksAcrossShiftedVersionsAndSurvivesRemount()
    {
        byte[] v1 = new byte[8 * 1024 * 1024];
        new Random(42).NextBytes(v1);

        // Build v2: insert 41 KB at offset 128 KB + mutate 64 KB at offset 4 MB
        byte[] insert = new byte[41_000];
        new Random(99).NextBytes(insert);
        byte[] v2 = new byte[v1.Length + insert.Length];
        v1.AsSpan(0, 131_072).CopyTo(v2);
        insert.CopyTo(v2.AsSpan(131_072));
        v1.AsSpan(131_072).CopyTo(v2.AsSpan(131_072 + insert.Length));
        new Random(777).NextBytes(v2.AsSpan(4 * 1024 * 1024, 65_536));

        var inner = new MultiBlobMemoryStore(new Dictionary<string, byte[]>
        {
            ["blob_v1"] = v1,
            ["blob_v2"] = v2,
        });

        string cacheDir = Path.Combine(_tempDir, "cache");
        string shaV1Expected = Convert.ToHexStringLower(SHA256.HashData(v1));
        string shaV2Expected = Convert.ToHexStringLower(SHA256.HashData(v2));

        // Mount 1: hydrate v1 in 2 MB spans
        using (var cache1 = new SparseNvmeCacheBlobStore(inner, cacheDir, maxBytes: 128L * 1024 * 1024, asyncWriteBehind: false, enableDedup: true))
        {
            byte[] readV1 = await ReadAllAsync(cache1, "blob_v1", v1.Length, 2 * 1024 * 1024);
            Assert.Equal(shaV1Expected, Convert.ToHexStringLower(SHA256.HashData(readV1)));
        }

        // Mount 2 (new instance, same cacheDir): hydrate v2 and verify >= 85% dedup reuse!
        using (var cache2 = new SparseNvmeCacheBlobStore(inner, cacheDir, maxBytes: 128L * 1024 * 1024, asyncWriteBehind: false, enableDedup: true))
        {
            byte[] readV2 = await ReadAllAsync(cache2, "blob_v2", v2.Length, 2 * 1024 * 1024);
            Assert.Equal(shaV2Expected, Convert.ToHexStringLower(SHA256.HashData(readV2)));

            double reuseRatio = (double)cache2.DedupBytesSaved / v2.Length;
            Assert.True(reuseRatio >= 0.85, $"Expected >= 85% cross-mount dedup reuse on v2, got {reuseRatio:P2} ({cache2.DedupBytesSaved:N0} / {v2.Length:N0} B).");

            // Physical pack file on NVMe should be far smaller than v1 + v2 combined!
            long packSize = new FileInfo(Path.Combine(cacheDir, "cdc-chunks.dat")).Length;
            Assert.True(packSize < (v1.Length + v2.Length) * 0.65,
                $"Expected deduped pack < 65% of combined size, got {packSize:N0} vs {v1.Length + v2.Length:N0}.");
        }

        // Mount 3 (remount after restart): both v1 and v2 serve 100% from NVMe with ZERO upstream reads!
        int upstreamBefore = inner.ReadCount;
        using (var cache3 = new SparseNvmeCacheBlobStore(inner, cacheDir, maxBytes: 128L * 1024 * 1024, asyncWriteBehind: false, enableDedup: true))
        {
            byte[] warmV1 = await ReadAllAsync(cache3, "blob_v1", v1.Length, 256 * 1024);
            byte[] warmV2 = await ReadAllAsync(cache3, "blob_v2", v2.Length, 256 * 1024);
            Assert.Equal(shaV1Expected, Convert.ToHexStringLower(SHA256.HashData(warmV1)));
            Assert.Equal(shaV2Expected, Convert.ToHexStringLower(SHA256.HashData(warmV2)));
            Assert.Equal(upstreamBefore, inner.ReadCount);
            Assert.True(cache3.Hits > 0);
            Assert.Equal(0, cache3.Misses);
        }
    }

    [Fact]
    public async Task DedupCacheDetectsCorruptChunkAndRefetchesFromUpstream()
    {
        byte[] data = new byte[512 * 1024];
        new Random(11).NextBytes(data);
        var inner = new MultiBlobMemoryStore(new Dictionary<string, byte[]> { ["blob_corrupt"] = data });
        string cacheDir = Path.Combine(_tempDir, "corrupt-cache");

        using (var cache1 = new SparseNvmeCacheBlobStore(inner, cacheDir, maxBytes: 32L * 1024 * 1024, asyncWriteBehind: false, enableDedup: true))
        {
            byte[] got = await ReadAllAsync(cache1, "blob_corrupt", data.Length, data.Length);
            Assert.Equal(data, got);
        }

        // Flip a byte in cdc-chunks.dat to simulate bit-rot / tampering
        string packPath = Path.Combine(cacheDir, "cdc-chunks.dat");
        byte[] raw = File.ReadAllBytes(packPath);
        raw[1024] ^= 0xFF;
        File.WriteAllBytes(packPath, raw);

        using (var cache2 = new SparseNvmeCacheBlobStore(inner, cacheDir, maxBytes: 32L * 1024 * 1024, asyncWriteBehind: false, enableDedup: true))
        {
            byte[] got = await ReadAllAsync(cache2, "blob_corrupt", data.Length, data.Length);
            Assert.Equal(data, got);
            Assert.True(cache2.CorruptRefetches >= 1);
        }
    }

    private static async Task<byte[]> ReadAllAsync(IBlobStore store, string id, int totalLen, int chunkSize)
    {
        byte[] output = new byte[totalLen];
        int pos = 0;
        while (pos < totalLen)
        {
            int want = Math.Min(chunkSize, totalLen - pos);
            int got = await store.ReadRangeAsync(id, pos, output.AsMemory(pos, want), CancellationToken.None);
            Assert.True(got > 0);
            pos += got;
        }
        return output;
    }

    private sealed class MultiBlobMemoryStore(Dictionary<string, byte[]> blobs) : IBlobStore
    {
        public int ReadCount;

        public ValueTask<byte[]> ReadRangeAsync(string sha256Hex, long offset, int length, CancellationToken cancellationToken)
        {
            byte[] buf = new byte[length];
            int n = ReadRangeAsync(sha256Hex, offset, buf.AsMemory(), cancellationToken).Result;
            if (n != buf.Length) Array.Resize(ref buf, n);
            return ValueTask.FromResult(buf);
        }

        public ValueTask<int> ReadRangeAsync(string sha256Hex, long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref ReadCount);
            byte[] src = blobs[sha256Hex];
            if (offset >= src.Length) return ValueTask.FromResult(0);
            int n = (int)Math.Min(destination.Length, src.Length - offset);
            src.AsSpan((int)offset, n).CopyTo(destination.Span);
            return ValueTask.FromResult(n);
        }
    }
}
