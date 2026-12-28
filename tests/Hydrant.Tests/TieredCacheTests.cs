using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class TieredCacheTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hydrant-cache-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    private sealed class CountingStore(byte[] blob, int delayMs = 0) : IBlobStore
    {
        public int Calls;
        public async ValueTask<byte[]> ReadRangeAsync(string id, long offset, int length, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (delayMs > 0)
            {
                await Task.Delay(delayMs, ct);
            }
            if (offset >= blob.Length)
            {
                return [];
            }
            return blob.AsSpan((int)offset, (int)Math.Min(length, blob.Length - offset)).ToArray();
        }
    }

    private static byte[] Blob(int n)
    {
        byte[] d = new byte[n];
        new Random(n).NextBytes(d);
        return d;
    }

    [Fact]
    public async Task SecondReadIsServedFromDiskWithoutUpstreamTraffic()
    {
        byte[] blob = Blob(300_000);
        var inner = new CountingStore(blob);
        var cache = new TieredCacheBlobStore(inner, _dir, 10_000_000);

        byte[] a = await cache.ReadRangeAsync("abcd", 50_000, 100_000, default);
        Assert.Equal(blob.AsSpan(50_000, 100_000).ToArray(), a);
        int callsAfterFirst = inner.Calls;
        Assert.Equal(1, callsAfterFirst); // coalesced single upstream read covering blocks 0, 1 and 2

        byte[] b = await cache.ReadRangeAsync("abcd", 60_000, 80_000, default);
        Assert.Equal(blob.AsSpan(60_000, 80_000).ToArray(), b);
        Assert.Equal(callsAfterFirst, inner.Calls);
        Assert.True(cache.Hits >= 2);

        // Tail block shorter than 64 KB works too.
        byte[] tail = await cache.ReadRangeAsync("abcd", 290_000, 50_000, default);
        Assert.Equal(blob.AsSpan(290_000).ToArray(), tail);
    }

    [Fact]
    public async Task CacheSurvivesRestartAndDetectsCorruption()
    {
        byte[] blob = Blob(200_000);
        var inner1 = new CountingStore(blob);
        var c1 = new TieredCacheBlobStore(inner1, _dir, 10_000_000);
        await c1.ReadRangeAsync("feed", 0, 200_000, default);

        var inner2 = new CountingStore(blob);
        var c2 = new TieredCacheBlobStore(inner2, _dir, 10_000_000);
        Assert.Equal(blob, await c2.ReadRangeAsync("feed", 0, 200_000, default));
        Assert.Equal(0, inner2.Calls);

        string victim = Directory.EnumerateFiles(_dir, "*.blk", SearchOption.AllDirectories).First();
        byte[] raw = File.ReadAllBytes(victim);
        raw[10] ^= 0xFF;
        File.WriteAllBytes(victim, raw);

        var inner3 = new CountingStore(blob);
        var c3 = new TieredCacheBlobStore(inner3, _dir, 10_000_000);
        Assert.Equal(blob, await c3.ReadRangeAsync("feed", 0, 200_000, default));
        Assert.Equal(1, inner3.Calls);
        Assert.Equal(1, c3.CorruptRefetches);
    }

    [Fact]
    public async Task ConcurrentMissesAreCoalescedIntoOneUpstreamRead()
    {
        byte[] blob = Blob(65_536);
        var inner = new CountingStore(blob, delayMs: 100);
        var cache = new TieredCacheBlobStore(inner, _dir, 10_000_000);
        var tasks = Enumerable.Range(0, 32).Select(_ => cache.ReadRangeAsync("c0ffee", 0, 65_536, default).AsTask()).ToArray();
        byte[][] results = await Task.WhenAll(tasks);
        Assert.All(results, r => Assert.Equal(blob, r));
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task SizeIsBoundedByLruEviction()
    {
        byte[] blob = Blob(10 * 65_536);
        var inner = new CountingStore(blob);
        long max = 4 * (65_536 + 32);
        var cache = new TieredCacheBlobStore(inner, _dir, max);
        for (int i = 0; i < 10; i++)
        {
            await cache.ReadRangeAsync("beef", i * 65_536L, 65_536, default);
        }
        Assert.True(cache.CachedBytes <= max, $"{cache.CachedBytes} > {max}");
        Assert.True(cache.Evictions > 0);
        long onDisk = Directory.EnumerateFiles(_dir, "*.blk", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
        Assert.True(onDisk <= max);
    }
}
