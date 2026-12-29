using System.Buffers.Binary;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class FormatAwarePrefetchTests
{
    private sealed class LatencyCountingStore(byte[] data, int delayMs) : IBlobStore
    {
        public int Calls;

        public async ValueTask<byte[]> ReadRangeAsync(string sha256Hex, long offset, int length, CancellationToken cancellationToken)
        {
            byte[] buf = new byte[length];
            int n = await ReadRangeAsync(sha256Hex, offset, buf.AsMemory(), cancellationToken);
            if (n != buf.Length) Array.Resize(ref buf, n);
            return buf;
        }

        public async ValueTask<int> ReadRangeAsync(string sha256Hex, long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            if (delayMs > 0) await Task.Delay(delayMs, cancellationToken);
            int take = (int)Math.Min(destination.Length, Math.Max(0, data.Length - offset));
            data.AsSpan((int)offset, take).CopyTo(destination.Span);
            return take;
        }
    }

    [Fact]
    public async Task MediaContainer_PrefetchesMoovTailAndFirstGopInParallelWithHeader()
    {
        byte[] mp4 = new byte[4 * 1024 * 1024];
        new Random(123).NextBytes(mp4);

        var manifest = new StoreManifest
        {
            Files =
            [
                new StoreManifestEntry { RelativePath = "movie_4k.mp4", Size = mp4.Length, Sha256Hex = "aa11" },
            ],
        };
        var inner = new LatencyCountingStore(mp4, delayMs: 25);
        var smart = new FormatAwarePrefetchBlobStore(inner, manifest);

        // 1. Header read (offset 0, 64 KB) triggers parallel moov tail + first 1 MB GOP prefetch
        byte[] hdr = await smart.ReadRangeAsync("aa11", 0, 65_536, default);
        Assert.Equal(mp4.AsSpan(0, 65_536).ToArray(), hdr);

        // 2. moov tail read (EOF - 256 KB) must hit the already-in-flight prefetch
        byte[] moov = await smart.ReadRangeAsync("aa11", mp4.Length - 262_144, 262_144, default);
        Assert.Equal(mp4.AsSpan(mp4.Length - 262_144, 262_144).ToArray(), moov);

        // 3. First 1 MB GOP (offset 64 KB) in 256 KB chunks must hit the already-in-flight prefetch
        for (int i = 0; i < 4; i++)
        {
            int off = 65_536 + i * 262_144;
            byte[] gop = await smart.ReadRangeAsync("aa11", off, 262_144, default);
            Assert.Equal(mp4.AsSpan(off, 262_144).ToArray(), gop);
        }

        Assert.Equal(2, smart.PrefetchLaunched);
        Assert.Equal(5, smart.PrefetchHits);
        Assert.Equal(3, inner.Calls); // Only header + 2 prefetches, 0 extra round trips!
    }

    [Fact]
    public async Task Safetensors_ParsesHeaderLengthAndPrefetchesTensorIndex()
    {
        byte[] st = new byte[512 * 1024];
        new Random(456).NextBytes(st);
        BinaryPrimitives.WriteUInt64LittleEndian(st.AsSpan(0, 8), 120_000);

        var manifest = new StoreManifest
        {
            Files =
            [
                new StoreManifestEntry { RelativePath = "model.safetensors", Size = st.Length, Sha256Hex = "bb22" },
            ],
        };
        var inner = new LatencyCountingStore(st, delayMs: 10);
        var smart = new FormatAwarePrefetchBlobStore(inner, manifest);

        byte[] first = await smart.ReadRangeAsync("bb22", 0, 65_536, default);
        Assert.Equal(st.AsSpan(0, 65_536).ToArray(), first);

        // Remaining JSON header [65536 .. 120008] should be served from prefetch
        int remLen = 120_008 - 65_536;
        byte[] rest = await smart.ReadRangeAsync("bb22", 65_536, remLen, default);
        Assert.Equal(st.AsSpan(65_536, remLen).ToArray(), rest);
        Assert.Equal(1, smart.PrefetchHits);
        Assert.Equal(2, inner.Calls);
    }
}
