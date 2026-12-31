using System.Security.Cryptography;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class SequentialReadAheadTests
{
    private const long Mib = 1024 * 1024;
    private const long Kib512 = 512 * 1024;

    private sealed class RecordingExecutor : ICfExecutor
    {
        private readonly Lock _sync = new();
        private readonly byte[] _disk;

        public RecordingExecutor(long fileSize) => _disk = new byte[fileSize];

        public List<(long Offset, int Length)> Transfers { get; } = [];
        public List<string> Violations { get; } = [];

        public int TransferData(TransferContext context, long offset, ReadOnlyMemory<byte> data)
        {
            lock (_sync)
            {
                if (!RangeMath.IsValidTransferRange(offset, data.Length, context.FileSize))
                {
                    Violations.Add($"off={offset} len={data.Length}");
                    return CloudStatus.STATUS_CLOUD_FILE_INVALID_REQUEST;
                }
                Transfers.Add((offset, data.Length));
                data.Span.CopyTo(_disk.AsSpan((int)offset, data.Length));
            }
            return CloudStatus.STATUS_SUCCESS;
        }

        public int FailTransfer(TransferContext context, long offset, long length, int cloudStatus) =>
            CloudStatus.STATUS_SUCCESS;

        public byte[] Disk()
        {
            lock (_sync)
            {
                return _disk.ToArray();
            }
        }
    }

    private sealed class MemoryBlobStore(byte[] content) : IBlobStore
    {
        public ValueTask<byte[]> ReadRangeAsync(string sha256Hex, long offset, int length, CancellationToken cancellationToken)
        {
            int take = (int)Math.Min(length, Math.Max(0, content.Length - offset));
            return ValueTask.FromResult(content.AsSpan((int)offset, take).ToArray());
        }
    }

    private static (byte[] Content, TransferContext Ctx) MakeFile(long size, long requestKey = 0)
    {
        byte[] content = new byte[size];
        new Random(3).NextBytes(content);
        string sha = Convert.ToHexStringLower(SHA256.HashData(content));
        return (content, new TransferContext(1, 7, requestKey, 0, size, "seq.bin", sha, 1, 8));
    }

    private static HydrationCoordinator Make(IBlobStore store, ICfExecutor exec, bool readAhead) =>
        new(store, exec, new HydrationTraceLog(), maxConcurrency: 2, maxChunkSize: 65_536,
            maxSequentialChunkSize: 4 * Mib, sequentialReadAhead: readAhead);

    private static async Task Fetch(HydrationCoordinator c, TransferContext ctx, long offset, long length)
    {
        c.EnqueueFetch(new HydrationRequest(ctx, offset, length, offset, length));
        await c.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ContinuingSequentialRequestIsWidenedToOneLargeTransfer()
    {
        var (content, ctx) = MakeFile(16 * Mib);
        var exec = new RecordingExecutor(content.Length);
        await using var c = Make(new MemoryBlobStore(content), exec, readAhead: true);

        await Fetch(c, ctx, 0, Kib512);
        await Fetch(c, ctx, Kib512, Kib512);
        await Fetch(c, ctx, Mib, Kib512);

        Assert.Empty(exec.Violations);
        Assert.Equal((0L, (int)Kib512), exec.Transfers[0]);
        Assert.Equal((Kib512, (int)Kib512), exec.Transfers[1]); // still under the 1 MiB run
        Assert.Equal((Mib, (int)(4 * Mib)), exec.Transfers[2]);
        Assert.Equal(content.AsSpan(0, (int)(5 * Mib)).ToArray(), exec.Disk().AsSpan(0, (int)(5 * Mib)).ToArray());
    }

    [Fact]
    public async Task SequentialScanNeedsFarFewerTransfers()
    {
        var (content, ctx) = MakeFile(32 * Mib);

        async Task<int> Scan(bool readAhead)
        {
            var exec = new RecordingExecutor(content.Length);
            await using var c = Make(new MemoryBlobStore(content), exec, readAhead);
            var hydrated = new IntervalSet();
            for (long pos = 0; pos < content.Length; pos += Kib512)
            {
                var want = new IntervalSet();
                want.Add(new ByteRange(pos, Math.Min(content.Length, pos + Kib512)));
                ByteRange missing = want.FindFirstUncovered(hydrated);
                if (missing.IsEmpty)
                {
                    continue; // Windows serves this from the placeholder without asking.
                }
                await Fetch(c, ctx, missing.Start, missing.Length);
                foreach (var t in exec.Transfers)
                {
                    hydrated.Add(ByteRange.FromOffsetLength(t.Offset, t.Length));
                }
            }
            Assert.Empty(exec.Violations);
            Assert.Equal(content, exec.Disk());
            return exec.Transfers.Count;
        }

        int without = await Scan(readAhead: false);
        int with = await Scan(readAhead: true);
        Assert.Equal(64, without);
        Assert.True(with <= 12, $"expected at most 12 transfers with read-ahead, got {with}");
    }

    [Fact]
    public async Task SplitSmallReadIsNotWidened()
    {
        var (content, ctx) = MakeFile(16 * Mib);
        var exec = new RecordingExecutor(content.Length);
        await using var c = Make(new MemoryBlobStore(content), exec, readAhead: true);

        // One 64 KB read that Windows hands over as two back-to-back requests.
        await Fetch(c, ctx, 8 * Mib, 32_768);
        await Fetch(c, ctx, 8 * Mib + 32_768, 32_768);

        Assert.All(exec.Transfers, t => Assert.Equal(32_768, t.Length));
    }

    [Fact]
    public async Task RandomReadsAreNotWidened()
    {
        var (content, ctx) = MakeFile(16 * Mib);
        var exec = new RecordingExecutor(content.Length);
        await using var c = Make(new MemoryBlobStore(content), exec, readAhead: true);

        await Fetch(c, ctx, 8 * Mib, 65_536);
        await Fetch(c, ctx, 2 * Mib, 65_536);
        await Fetch(c, ctx, 12 * Mib, 65_536);

        Assert.All(exec.Transfers, t => Assert.Equal(65_536, t.Length));
    }

    [Fact]
    public async Task WideningStopsAtDeliveredData()
    {
        long size = 3 * Mib + 5000;
        var (content, ctx) = MakeFile(size);
        var exec = new RecordingExecutor(content.Length);
        await using var c = Make(new MemoryBlobStore(content), exec, readAhead: true);

        await Fetch(c, ctx, 2 * Mib, 65_536);          // a random read lands first
        await Fetch(c, ctx, 0, Kib512);
        await Fetch(c, ctx, Kib512, Kib512);
        await Fetch(c, ctx, Mib, Kib512);              // widened, but must stop at 2 MiB
        Assert.Equal((Mib, (int)Mib), exec.Transfers[^1]);

        await Fetch(c, ctx, 2 * Mib + 65_536, 65_536); // after the random read: a new run, not widened
        Assert.Equal((2 * Mib + 65_536, 65_536), exec.Transfers[^1]);

        Assert.Empty(exec.Violations);
        int read = (int)(2 * Mib + 2 * 65_536);
        Assert.Equal(content.AsSpan(0, read).ToArray(), exec.Disk().AsSpan(0, read).ToArray());
    }

    [Fact]
    public async Task WideningStopsAtUnalignedEndOfFile()
    {
        long size = 2 * Mib + 5000;
        var (content, ctx) = MakeFile(size);
        var exec = new RecordingExecutor(content.Length);
        await using var c = Make(new MemoryBlobStore(content), exec, readAhead: true);

        await Fetch(c, ctx, 0, Kib512);
        await Fetch(c, ctx, Kib512, Kib512);
        await Fetch(c, ctx, Mib, Kib512);

        Assert.Equal((Mib, (int)(size - Mib)), exec.Transfers[^1]);
        Assert.Empty(exec.Violations);
        Assert.Equal(content, exec.Disk());
    }

    [Fact]
    public async Task RepeatRequestInsideThePlannedWindowKeepsTheRun()
    {
        var (content, ctx) = MakeFile(16 * Mib);
        var exec = new RecordingExecutor(content.Length);
        await using var c = Make(new MemoryBlobStore(content), exec, readAhead: true);

        await Fetch(c, ctx, 0, Kib512);
        await Fetch(c, ctx, Kib512, Kib512);
        await Fetch(c, ctx, Kib512 / 2, 65_536);       // Windows asks again inside the run
        await Fetch(c, ctx, Mib, Kib512);

        Assert.Equal((Mib, (int)(4 * Mib)), exec.Transfers[^1]);
    }

    [Fact]
    public async Task OffByDefault()
    {
        var (content, ctx) = MakeFile(16 * Mib);
        var exec = new RecordingExecutor(content.Length);
        await using var c = Make(new MemoryBlobStore(content), exec, readAhead: false);

        await Fetch(c, ctx, 0, Kib512);
        await Fetch(c, ctx, Kib512, Kib512);

        Assert.Equal((Kib512, (int)Kib512), exec.Transfers[1]);
    }
}
