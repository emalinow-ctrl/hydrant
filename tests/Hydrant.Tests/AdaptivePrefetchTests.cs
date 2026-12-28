using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class AdaptivePrefetchTests
{
    private sealed class RecordingStore(int blockCount) : IBlobStore
    {
        public readonly Lock Sync = new();
        public readonly List<long> BlockOffsets = [];

        public ValueTask<byte[]> ReadRangeAsync(string id, long offset, int length, CancellationToken ct)
        {
            lock (Sync)
            {
                BlockOffsets.Add(offset);
            }
            if (offset >= blockCount * (long)AdaptivePrefetchBlobStore.BlockSize)
            {
                return ValueTask.FromResult<byte[]>([]);
            }
            return ValueTask.FromResult(new byte[Math.Min(length, AdaptivePrefetchBlobStore.BlockSize)]);
        }

        public ValueTask<int> ReadRangeAsync(string id, long offset, Memory<byte> destination, CancellationToken ct)
        {
            lock (Sync)
            {
                BlockOffsets.Add(offset);
            }
            if (offset >= blockCount * (long)AdaptivePrefetchBlobStore.BlockSize)
            {
                return ValueTask.FromResult(0);
            }
            int take = Math.Min(destination.Length, AdaptivePrefetchBlobStore.BlockSize);
            destination.Span[..take].Fill(0x5A);
            return ValueTask.FromResult(take);
        }
    }

    [Fact]
    public async Task SequentialReadsTriggerBoundedAheadPrefetch()
    {
        var inner = new RecordingStore(blockCount: 16);
        await using var prefetch = new AdaptivePrefetchBlobStore(inner, prefetchWindow: 2, maxConcurrency: 1);
        byte[] buf = new byte[AdaptivePrefetchBlobStore.BlockSize];

        // Blocks 0, 1, 2 -> stride=1 streak hits 2 on block 2 -> prefetches blocks 3 and 4
        for (int i = 0; i < 3; i++)
        {
            await prefetch.ReadRangeAsync("seq-blob", i * (long)AdaptivePrefetchBlobStore.BlockSize, buf.AsMemory(), default);
        }

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline && prefetch.PrefetchesCompleted < 2)
        {
            await Task.Delay(20);
        }

        Assert.True(prefetch.PrefetchesScheduled >= 2);
        Assert.True(prefetch.PrefetchesCompleted >= 2);
        lock (inner.Sync)
        {
            Assert.Contains(3L * AdaptivePrefetchBlobStore.BlockSize, inner.BlockOffsets);
            Assert.Contains(4L * AdaptivePrefetchBlobStore.BlockSize, inner.BlockOffsets);
        }
    }

    [Fact]
    public async Task RandomReadsDoNotTriggerPrefetch()
    {
        var inner = new RecordingStore(blockCount: 32);
        await using var prefetch = new AdaptivePrefetchBlobStore(inner, prefetchWindow: 3, maxConcurrency: 1);
        byte[] buf = new byte[AdaptivePrefetchBlobStore.BlockSize];

        foreach (int b in new[] { 2, 15, 7, 29, 1, 20 })
        {
            await prefetch.ReadRangeAsync("rnd-blob", b * (long)AdaptivePrefetchBlobStore.BlockSize, buf.AsMemory(), default);
        }

        await Task.Delay(50);
        Assert.Equal(0, prefetch.PrefetchesScheduled);
    }
}
