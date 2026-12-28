using System.Collections.Concurrent;
using System.Security.Cryptography;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class HydrationCoordinatorTests
{
    private sealed class MockCfExecutor : ICfExecutor
    {
        private readonly Lock _sync = new();
        public List<(long TransferKey, long Offset, int Length)> Transfers { get; } = [];
        public List<(long TransferKey, long Offset, long Length, int Status)> Failures { get; } = [];
        public List<string> AlignmentViolations { get; } = [];
        public ConcurrentDictionary<(long TransferKey, long Offset), byte[]> HydratedBlocks { get; } = new();
        private readonly Dictionary<long, byte[]> _virtualDisk = [];
        private readonly Dictionary<long, bool[]> _present = [];

        public void RegisterFile(long transferKey, long fileSize)
        {
            lock (_sync)
            {
                _virtualDisk[transferKey] = new byte[fileSize];
                _present[transferKey] = new bool[fileSize];
            }
        }

        public int TransferData(TransferContext context, long offset, ReadOnlyMemory<byte> data)
        {
            if (!RangeMath.IsValidTransferRange(offset, data.Length, context.FileSize))
            {
                lock (_sync)
                {
                    AlignmentViolations.Add($"TRANSFER tk={context.TransferKey} off={offset} len={data.Length} size={context.FileSize}");
                }
                return CloudStatus.STATUS_CLOUD_FILE_INVALID_REQUEST;
            }

            lock (_sync)
            {
                Transfers.Add((context.TransferKey, offset, data.Length));
                if (_virtualDisk.TryGetValue(context.TransferKey, out byte[]? disk))
                {
                    data.Span.CopyTo(disk.AsSpan((int)offset, data.Length));
                    Array.Fill(_present[context.TransferKey], true, (int)offset, data.Length);
                }
            }
            return CloudStatus.STATUS_SUCCESS;
        }

        public int FailTransfer(TransferContext context, long offset, long length, int cloudStatus)
        {
            if (!RangeMath.IsValidTransferRange(offset, length, context.FileSize))
            {
                lock (_sync)
                {
                    AlignmentViolations.Add($"FAIL tk={context.TransferKey} off={offset} len={length} size={context.FileSize}");
                }
                return CloudStatus.STATUS_CLOUD_FILE_INVALID_REQUEST;
            }

            lock (_sync)
            {
                Assert.True(CloudStatus.IsCloudFileStatus(cloudStatus));
                Failures.Add((context.TransferKey, offset, length, cloudStatus));
            }
            return CloudStatus.STATUS_SUCCESS;
        }

        public byte[] GetFileBytes(long transferKey)
        {
            lock (_sync)
            {
                return _virtualDisk[transferKey];
            }
        }

        public bool IsFullyHydrated(long transferKey)
        {
            lock (_sync)
            {
                return _present[transferKey].All(b => b);
            }
        }
    }

    private sealed class GatedBlobStore(Dictionary<string, byte[]> blobs) : IBlobStore
    {
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<byte[]> ReadRangeAsync(string sha256Hex, long offset, int length, CancellationToken cancellationToken)
        {
            ReadStarted.TrySetResult();
            await ReleaseRead.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            byte[] src = blobs[sha256Hex];
            int take = (int)Math.Min(length, src.Length - offset);
            return src.AsSpan((int)offset, take).ToArray();
        }
    }

    private sealed class MemoryBlobStore(Dictionary<string, byte[]> blobs) : IBlobStore
    {
        public ValueTask<byte[]> ReadRangeAsync(string sha256Hex, long offset, int length, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] src = blobs[sha256Hex];
            int take = (int)Math.Min(length, Math.Max(0, src.Length - offset));
            return ValueTask.FromResult(src.AsSpan((int)offset, take).ToArray());
        }
    }

    [Fact]
    public async Task SubRangeCancelSkipsCancelledMiddleWhileCompletingUncancelledSiblings()
    {
        byte[] content = new byte[65_536];
        new Random(7).NextBytes(content);
        string sha = Convert.ToHexStringLower(SHA256.HashData(content));

        var gated = new GatedBlobStore(new() { [sha] = content });
        var exec = new MockCfExecutor();
        exec.RegisterFile(transferKey: 1, content.Length);
        var trace = new HydrationTraceLog();

        await using var coordinator = new HydrationCoordinator(gated, exec, trace, maxConcurrency: 4, maxChunkSize: 65_536);
        var ctx = new TransferContext(1, 1, 100, 0, content.Length, "video.bin", sha, 1234, 8);

        coordinator.EnqueueFetch(new HydrationRequest(ctx, 0, 65_536, 0, 65_536));
        await gated.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Cancel strictly the middle [16KB..32KB) while the 64KB store read is in flight.
        coordinator.Cancel(new CancelRequest(TransferKey: 1, FileOffset: 16_384, Length: 16_384, IsAborted: true));
        gated.ReleaseRead.SetResult();
        await coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(exec.AlignmentViolations);
        // Must have transferred [0..16384) and [32768..65536), NOT [16384..32768)!
        Assert.Contains(exec.Transfers, t => t.Offset == 0 && t.Length == 16_384);
        Assert.Contains(exec.Transfers, t => t.Offset == 32_768 && t.Length == 32_768);
        Assert.DoesNotContain(exec.Transfers, t => t.Offset < 32_768 && t.Offset + t.Length > 16_384);

        byte[] disk = exec.GetFileBytes(1);
        Assert.Equal(content.AsSpan(0, 16_384).ToArray(), disk.AsSpan(0, 16_384).ToArray());
        Assert.Equal(content.AsSpan(32_768, 32_768).ToArray(), disk.AsSpan(32_768, 32_768).ToArray());
        Assert.Contains(trace.Snapshot(), e => e.Kind == HydrationEventKind.PartialCancelTrim);
    }

    [Fact]
    public async Task FullCancelAbortsInFlightReadAndTransfersZeroBytes()
    {
        byte[] content = new byte[65_536];
        new Random(9).NextBytes(content);
        string sha = Convert.ToHexStringLower(SHA256.HashData(content));

        var gated = new GatedBlobStore(new() { [sha] = content });
        var exec = new MockCfExecutor();
        exec.RegisterFile(transferKey: 2, content.Length);
        var trace = new HydrationTraceLog();

        await using var coordinator = new HydrationCoordinator(gated, exec, trace, maxConcurrency: 2, maxChunkSize: 65_536);
        var ctx = new TransferContext(1, 2, 200, 0, content.Length, "cancel.bin", sha, 1234, 8);

        coordinator.EnqueueFetch(new HydrationRequest(ctx, 0, 65_536, 0, 65_536));
        await gated.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        coordinator.Cancel(new CancelRequest(TransferKey: 2, FileOffset: 0, Length: 65_536, IsTimeout: true));
        await coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(exec.Transfers);
        Assert.Empty(exec.AlignmentViolations);
        Assert.Contains(trace.Snapshot(), e => e.Kind == HydrationEventKind.CancelledSkip);
    }

    [Fact]
    public async Task PreArrivalCancelSuppressesMatchingOutOfOrderFetch()
    {
        byte[] content = new byte[8192];
        string sha = Convert.ToHexStringLower(SHA256.HashData(content));
        var store = new MemoryBlobStore(new() { [sha] = content });
        var exec = new MockCfExecutor();
        var trace = new HydrationTraceLog();

        await using var coordinator = new HydrationCoordinator(store, exec, trace);
        var ctx = new TransferContext(1, 3, RequestKey: 999, 0, content.Length, "race.bin", sha, 5, 5);

        coordinator.Cancel(new CancelRequest(TransferKey: 3, FileOffset: 0, Length: 8192, RequestKey: 999));
        coordinator.EnqueueFetch(new HydrationRequest(ctx, 0, 8192, 0, 8192));
        await coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(exec.Transfers);
    }

    [Fact]
    public async Task FaultInjectionPropagatesCloudFileStatusWithValidAlignedRange()
    {
        byte[] content = new byte[5000]; // deliberately unaligned EOF
        new Random(11).NextBytes(content);
        string sha = Convert.ToHexStringLower(SHA256.HashData(content));
        var inner = new MemoryBlobStore(new() { [sha] = content });
        var faulty = new FaultInjectingStore(inner, new FaultInjectionOptions(
            LatencyMs: 0,
            FailRate: 1.0,
            FailStatus: CloudStatus.STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE));
        var exec = new MockCfExecutor();
        var trace = new HydrationTraceLog();

        await using var coordinator = new HydrationCoordinator(faulty, exec, trace);
        var ctx = new TransferContext(1, 4, 400, 0, content.Length, "fault.bin", sha, 7, 1);

        coordinator.EnqueueFetch(new HydrationRequest(ctx, 4097, 500, 0, content.Length));
        await coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(exec.AlignmentViolations);
        Assert.Empty(exec.Transfers);
        Assert.Single(exec.Failures);
        Assert.Equal(4096, exec.Failures[0].Offset);
        Assert.Equal(904, exec.Failures[0].Length); // ends exactly at EOF 5000
        Assert.Equal(CloudStatus.STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE, exec.Failures[0].Status);
    }

    [Fact]
    [Trait("Category", "Stress")]
    public async Task SixtyFourConcurrentReadersWithRandomCancelsEndWithExactSha256()
    {
        int[] sizes = [0, 1, 4095, 4096, 4097, 131_071, 262_147, 524_293];
        var rng = new Random(42);
        var blobs = new Dictionary<string, byte[]>();
        var files = new List<(long Tk, string Sha, byte[] Expected, string Name)>();
        var exec = new MockCfExecutor();

        for (int i = 0; i < sizes.Length; i++)
        {
            byte[] data = new byte[sizes[i]];
            rng.NextBytes(data);
            string sha = Convert.ToHexStringLower(SHA256.HashData(data));
            blobs[sha] = data;
            long tk = 100 + i;
            exec.RegisterFile(tk, data.Length);
            files.Add((tk, sha, data, $"torture-{i}-{sizes[i]}b.dat"));
        }

        var store = new FaultInjectingStore(
            new MemoryBlobStore(blobs),
            new FaultInjectionOptions(LatencyMs: 0, JitterMs: 2, FailRate: 0.0, Seed: 42));
        var trace = new HydrationTraceLog();

        await using var coordinator = new HydrationCoordinator(store, exec, trace, maxConcurrency: 16, maxChunkSize: 32_768);

        // Phase 1: 64 concurrent readers issuing unaligned reads + racing sub-range cancels.
        var tasks = new Task[64];
        for (int r = 0; r < 64; r++)
        {
            int readerId = r;
            tasks[r] = Task.Run(() =>
            {
                var localRng = new Random(1000 + readerId);
                for (int op = 0; op < 20; op++)
                {
                    var f = files[localRng.Next(files.Count)];
                    long offset = f.Expected.Length == 0 ? 0 : localRng.Next(0, f.Expected.Length);
                    long len = f.Expected.Length == 0 ? 0 : Math.Min(1 + localRng.Next(0, 90_000), f.Expected.Length - offset);
                    var ctx = new TransferContext(1, f.Tk, readerId * 1000L + op, 0, f.Expected.Length, f.Name, f.Sha, (uint)(2000 + readerId), (byte)(op % 16));
                    coordinator.EnqueueFetch(new HydrationRequest(ctx, offset, len, 0, f.Expected.Length));

                    if (localRng.NextDouble() < 0.35 && f.Expected.Length > 0)
                    {
                        long cancelOff = localRng.Next(0, f.Expected.Length);
                        long cancelLen = 1 + localRng.Next(0, 65_536);
                        coordinator.Cancel(new CancelRequest(f.Tk, cancelOff, cancelLen, IsAborted: true));
                    }
                }
            });
        }

        await Task.WhenAll(tasks);
        await coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(15));

        // Phase 2: Full uncancelled read pass (mirrors final SHA-256 verification sweep).
        foreach (var f in files)
        {
            var ctx = new TransferContext(1, f.Tk, 999_000 + f.Tk, 0, f.Expected.Length, f.Name, f.Sha, 9999, 15);
            coordinator.EnqueueFetch(new HydrationRequest(ctx, 0, f.Expected.Length == 0 ? 0 : RangeMath.CfEof, 0, RangeMath.CfEof));
        }

        await coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Empty(exec.AlignmentViolations);
        Assert.Empty(exec.Failures);
        foreach (var f in files)
        {
            Assert.True(exec.IsFullyHydrated(f.Tk), $"{f.Name} was not fully hydrated");
            byte[] actual = exec.GetFileBytes(f.Tk);
            Assert.Equal(SHA256.HashData(f.Expected), SHA256.HashData(actual));
        }
    }
}
