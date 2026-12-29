using System.Diagnostics;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class RateLimitedBlobStoreTests
{
    [Fact]
    public async Task EnforcesConfiguredMegabytesPerSecondAndPassesExactBytes()
    {
        byte[] payload = new byte[1024 * 1024]; // 1 MiB
        new Random(7).NextBytes(payload);
        var inner = new MemStore(payload);

        // Cap at 2 MB/s (burst = 256 KB..2 MB, actually burst = min(2MB, 4MB) = 2MB so let's cap at 0.5 MB/s -> burst = 256 KB)
        var limited = new RateLimitedBlobStore(inner, maxMegabytesPerSecond: 1.0);
        // Burst is 1 MiB for 1 MB/s; read 1.5 MiB total -> 0.5 MiB deficit -> ~500 ms wait
        byte[] buf = new byte[256 * 1024];
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 6; i++)
        {
            int off = (i % 4) * buf.Length;
            int got = await limited.ReadRangeAsync("id", off, buf.AsMemory(), CancellationToken.None);
            Assert.Equal(buf.Length, got);
            Assert.Equal(payload.AsSpan(off, buf.Length).ToArray(), buf);
        }
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds >= 350, $"Expected throttling >= 350ms for 0.5 MiB over 1 MB/s burst, got {sw.ElapsedMilliseconds}ms.");
        Assert.True(limited.TotalThrottledMilliseconds > 0);
        Assert.Equal(6L * buf.Length, limited.TotalBytesPassed);
    }

    [Fact]
    public void RejectsNonPositiveBandwidthLimit()
    {
        var inner = new MemStore([1, 2, 3]);
        Assert.Throws<ArgumentOutOfRangeException>(() => new RateLimitedBlobStore(inner, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RateLimitedBlobStore(inner, -5));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RateLimitedBlobStore(inner, double.NaN));
    }

    private sealed class MemStore(byte[] data) : IBlobStore
    {
        public ValueTask<byte[]> ReadRangeAsync(string sha256Hex, long offset, int length, CancellationToken cancellationToken)
        {
            byte[] buf = new byte[length];
            int n = ReadRangeAsync(sha256Hex, offset, buf.AsMemory(), cancellationToken).Result;
            if (n != buf.Length) Array.Resize(ref buf, n);
            return ValueTask.FromResult(buf);
        }

        public ValueTask<int> ReadRangeAsync(string sha256Hex, long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            int n = (int)Math.Min(destination.Length, Math.Max(0, data.Length - offset));
            data.AsSpan((int)offset, n).CopyTo(destination.Span);
            return ValueTask.FromResult(n);
        }
    }
}
