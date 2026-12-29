using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class SparseNvmeCacheTests : IDisposable
{
    private readonly string _dir;

    public SparseNvmeCacheTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hydrant-sparse-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class CountingStore(byte[] data) : IBlobStore
    {
        public int Calls;

        public ValueTask<byte[]> ReadRangeAsync(string sha256Hex, long offset, int length, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            int take = (int)Math.Min(length, Math.Max(0, data.Length - offset));
            return ValueTask.FromResult(data.AsSpan((int)offset, take).ToArray());
        }

        public ValueTask<int> ReadRangeAsync(string sha256Hex, long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            int take = (int)Math.Min(destination.Length, Math.Max(0, data.Length - offset));
            data.AsSpan((int)offset, take).CopyTo(destination.Span);
            return ValueTask.FromResult(take);
        }
    }

    [Fact]
    public async Task SparseCache_PersistsAcrossRestartsAndDetectsTampering()
    {
        byte[] blob = new byte[256 * 1024 + 123];
        new Random(77).NextBytes(blob);

        var inner1 = new CountingStore(blob);
        using (var c1 = new SparseNvmeCacheBlobStore(inner1, _dir, 10_000_000, asyncWriteBehind: false))
        {
            byte[] first = await c1.ReadRangeAsync("deadbeef", 0, blob.Length, default);
            Assert.Equal(blob, first);
            Assert.Equal(1, inner1.Calls);
        }

        // Remount: must serve 100% from sparse NVMe file with 0 upstream calls
        var inner2 = new CountingStore(blob);
        using (var c2 = new SparseNvmeCacheBlobStore(inner2, _dir, 10_000_000, asyncWriteBehind: false))
        {
            byte[] second = await c2.ReadRangeAsync("deadbeef", 0, blob.Length, default);
            Assert.Equal(blob, second);
            Assert.Equal(0, inner2.Calls);
        }

        // Flip 1 byte in data.sparse -> SHA-256 verification must catch it and refetch cleanly!
        string dataFile = Directory.EnumerateFiles(_dir, "data.sparse", SearchOption.AllDirectories).Single();
        byte[] raw = File.ReadAllBytes(dataFile);
        raw[70_000] ^= 0xFF;
        File.WriteAllBytes(dataFile, raw);

        var inner3 = new CountingStore(blob);
        using (var c3 = new SparseNvmeCacheBlobStore(inner3, _dir, 10_000_000, asyncWriteBehind: false))
        {
            byte[] third = await c3.ReadRangeAsync("deadbeef", 0, blob.Length, default);
            Assert.Equal(blob, third);
            Assert.Equal(1, inner3.Calls);
            Assert.True(c3.CorruptRefetches >= 1);
        }
    }

    [Fact]
    public async Task SparseCache_AsyncWriteBehindFlushesOnDispose()
    {
        byte[] blob = new byte[512 * 1024];
        new Random(99).NextBytes(blob);

        var inner1 = new CountingStore(blob);
        using (var c1 = new SparseNvmeCacheBlobStore(inner1, _dir, 10_000_000, asyncWriteBehind: true))
        {
            byte[] first = await c1.ReadRangeAsync("cafebabe", 0, blob.Length, default);
            Assert.Equal(blob, first);
        }

        var inner2 = new CountingStore(blob);
        using (var c2 = new SparseNvmeCacheBlobStore(inner2, _dir, 10_000_000, asyncWriteBehind: false))
        {
            byte[] second = await c2.ReadRangeAsync("cafebabe", 0, blob.Length, default);
            Assert.Equal(blob, second);
            Assert.Equal(0, inner2.Calls);
        }
    }
}
