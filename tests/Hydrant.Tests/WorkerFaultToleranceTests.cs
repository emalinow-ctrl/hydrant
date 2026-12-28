using System.Security.Cryptography;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

/// <summary>
/// Regression tests for the worker crash: an exception the coordinator did not plan for
/// (an ordinary IOException from the store, a timeout, or a throwing CfExecute wrapper)
/// used to end the worker loop for good. The reader waiting on that range was never failed,
/// and once every worker had died, later healthy requests hung forever.
/// </summary>
public sealed class WorkerFaultToleranceTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);

    private sealed class RecordingExecutor : ICfExecutor
    {
        private readonly Lock _sync = new();
        private readonly Dictionary<long, byte[]> _disk = [];
        private readonly Dictionary<long, bool[]> _present = [];
        private int _transferThrowsRemaining;

        public List<(long TransferKey, long Offset, long Length, int Status)> Failures { get; } = [];
        public List<string> AlignmentViolations { get; } = [];

        public void RegisterFile(long transferKey, long size)
        {
            lock (_sync)
            {
                _disk[transferKey] = new byte[size];
                _present[transferKey] = new bool[size];
            }
        }

        public void ThrowOnNextTransfers(int count) => Volatile.Write(ref _transferThrowsRemaining, count);

        public int TransferData(TransferContext context, long offset, ReadOnlyMemory<byte> data)
        {
            if (Interlocked.Decrement(ref _transferThrowsRemaining) >= 0)
            {
                throw new InvalidOperationException("Simulated CfExecute wrapper failure.");
            }

            lock (_sync)
            {
                if (!RangeMath.IsValidTransferRange(offset, data.Length, context.FileSize))
                {
                    AlignmentViolations.Add($"TRANSFER tk={context.TransferKey} off={offset} len={data.Length}");
                    return CloudStatus.STATUS_CLOUD_FILE_INVALID_REQUEST;
                }
                data.Span.CopyTo(_disk[context.TransferKey].AsSpan((int)offset, data.Length));
                Array.Fill(_present[context.TransferKey], true, (int)offset, data.Length);
            }
            return CloudStatus.STATUS_SUCCESS;
        }

        public int FailTransfer(TransferContext context, long offset, long length, int cloudStatus)
        {
            lock (_sync)
            {
                if (!RangeMath.IsValidTransferRange(offset, length, context.FileSize))
                {
                    AlignmentViolations.Add($"FAIL tk={context.TransferKey} off={offset} len={length}");
                    return CloudStatus.STATUS_CLOUD_FILE_INVALID_REQUEST;
                }
                Failures.Add((context.TransferKey, offset, length, cloudStatus));
            }
            return CloudStatus.STATUS_SUCCESS;
        }

        public bool IsFullyHydrated(long transferKey)
        {
            lock (_sync)
            {
                return _present[transferKey].All(b => b);
            }
        }

        public byte[] GetFileBytes(long transferKey)
        {
            lock (_sync)
            {
                return _disk[transferKey].ToArray();
            }
        }
    }

    /// <summary>Throws the given exception for the first <c>failCount</c> reads, then serves bytes.</summary>
    private sealed class FlakyStore(Dictionary<string, byte[]> blobs, int failCount, Func<Exception> makeException) : IBlobStore
    {
        private int _failuresLeft = failCount;

        public ValueTask<byte[]> ReadRangeAsync(string sha256Hex, long offset, int length, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Decrement(ref _failuresLeft) >= 0)
            {
                throw makeException();
            }
            byte[] src = blobs[sha256Hex];
            int take = (int)Math.Min(length, Math.Max(0, src.Length - offset));
            return ValueTask.FromResult(src.AsSpan((int)offset, take).ToArray());
        }
    }

    /// <summary>Seeded mix of IOExceptions, cloud errors and latency, switchable off for the final verify pass.</summary>
    private sealed class ChaosStore(Dictionary<string, byte[]> blobs, int seed) : IBlobStore
    {
        private readonly Lock _rngLock = new();
        private readonly Random _rng = new(seed);
        public volatile bool FaultsEnabled = true;

        public async ValueTask<byte[]> ReadRangeAsync(string sha256Hex, long offset, int length, CancellationToken cancellationToken)
        {
            double roll;
            int delay;
            lock (_rngLock)
            {
                roll = _rng.NextDouble();
                delay = _rng.Next(0, 3);
            }

            if (delay > 0)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();

            if (FaultsEnabled)
            {
                if (roll < 0.10)
                {
                    throw new IOException($"Simulated disk read error at offset={offset}.");
                }
                if (roll < 0.15)
                {
                    throw new CloudStoreException(CloudStatus.STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE, "Simulated network drop.");
                }
            }

            byte[] src = blobs[sha256Hex];
            int take = (int)Math.Min(length, Math.Max(0, src.Length - offset));
            return src.AsSpan((int)offset, take).ToArray();
        }
    }

    private static (string Sha, byte[] Data) MakeBlob(int size, int seed)
    {
        byte[] data = new byte[size];
        new Random(seed).NextBytes(data);
        return (Convert.ToHexStringLower(SHA256.HashData(data)), data);
    }

    private static TransferContext Ctx(long tk, string sha, long size, long requestKey = 0)
        => new(1, tk, requestKey, 0, size, $"file-{tk}.bin", sha, 4321, 8);

    [Fact]
    public async Task UnexpectedStoreExceptionFailsTheReadAndKeepsWorkersAlive()
    {
        var (sha, data) = MakeBlob(16_384, 1);
        var store = new FlakyStore(new() { [sha] = data }, failCount: 2, () => new IOException("Simulated disk read error."));
        var exec = new RecordingExecutor();
        exec.RegisterFile(10, data.Length);
        exec.RegisterFile(11, data.Length);
        exec.RegisterFile(12, data.Length);

        await using var coordinator = new HydrationCoordinator(store, exec, new HydrationTraceLog(), maxConcurrency: 2);

        // Two bad reads: with two workers this used to kill both of them.
        coordinator.EnqueueFetch(new HydrationRequest(Ctx(10, sha, data.Length), 0, 4096, 0, 4096));
        await coordinator.WaitForIdleAsync().WaitAsync(WaitLimit);
        coordinator.EnqueueFetch(new HydrationRequest(Ctx(11, sha, data.Length), 0, 4096, 0, 4096));
        await coordinator.WaitForIdleAsync().WaitAsync(WaitLimit);

        // A healthy request afterwards must still be served.
        coordinator.EnqueueFetch(new HydrationRequest(Ctx(12, sha, data.Length), 0, RangeMath.CfEof, 0, RangeMath.CfEof));
        await coordinator.WaitForIdleAsync().WaitAsync(WaitLimit);

        Assert.Empty(exec.AlignmentViolations);
        Assert.Equal(2, exec.Failures.Count);
        Assert.All(exec.Failures, f => Assert.Equal(CloudStatus.STATUS_CLOUD_FILE_UNSUCCESSFUL, f.Status));
        Assert.Contains(exec.Failures, f => f.TransferKey == 10 && f.Offset == 0 && f.Length == 4096);
        Assert.Contains(exec.Failures, f => f.TransferKey == 11 && f.Offset == 0 && f.Length == 4096);
        Assert.True(exec.IsFullyHydrated(12));
        Assert.Equal(data, exec.GetFileBytes(12));
    }

    [Fact]
    public async Task StoreTimeoutThatHydrantDidNotRequestIsReportedInsteadOfRetriedForever()
    {
        var (sha, data) = MakeBlob(8192, 2);
        var store = new FlakyStore(new() { [sha] = data }, failCount: int.MaxValue, () => new TaskCanceledException("HTTP request timed out."));
        var exec = new RecordingExecutor();
        exec.RegisterFile(20, data.Length);

        await using var coordinator = new HydrationCoordinator(store, exec, new HydrationTraceLog(), maxConcurrency: 1);

        coordinator.EnqueueFetch(new HydrationRequest(Ctx(20, sha, data.Length), 0, 8192, 0, 8192));
        await coordinator.WaitForIdleAsync().WaitAsync(WaitLimit);

        var failure = Assert.Single(exec.Failures);
        Assert.Equal(CloudStatus.STATUS_CLOUD_FILE_REQUEST_TIMEOUT, failure.Status);
        Assert.Equal(0, failure.Offset);
        Assert.Equal(8192, failure.Length);
    }

    [Fact]
    public async Task ThrowingExecutorFailsThatSliceAndKeepsWorkersAlive()
    {
        var (sha, data) = MakeBlob(12_288, 3);
        var store = new FlakyStore(new() { [sha] = data }, failCount: 0, () => new IOException());
        var exec = new RecordingExecutor();
        exec.RegisterFile(30, data.Length);
        exec.RegisterFile(31, data.Length);
        exec.ThrowOnNextTransfers(1);

        await using var coordinator = new HydrationCoordinator(store, exec, new HydrationTraceLog(), maxConcurrency: 1);

        coordinator.EnqueueFetch(new HydrationRequest(Ctx(30, sha, data.Length), 0, RangeMath.CfEof, 0, RangeMath.CfEof));
        await coordinator.WaitForIdleAsync().WaitAsync(WaitLimit);

        coordinator.EnqueueFetch(new HydrationRequest(Ctx(31, sha, data.Length), 0, RangeMath.CfEof, 0, RangeMath.CfEof));
        await coordinator.WaitForIdleAsync().WaitAsync(WaitLimit);

        var failure = Assert.Single(exec.Failures);
        Assert.Equal(30, failure.TransferKey);
        Assert.Equal(CloudStatus.STATUS_CLOUD_FILE_UNSUCCESSFUL, failure.Status);
        Assert.True(exec.IsFullyHydrated(31));
        Assert.Equal(data, exec.GetFileBytes(31));
    }

    [Fact]
    [Trait("Category", "Stress")]
    public async Task SixtyFourReadersSurviveRandomDiskAndNetworkErrorsThenVerifyExactSha256()
    {
        int[] sizes = [1, 4095, 4096, 4097, 65_537, 131_071, 262_147, 524_293];
        var blobs = new Dictionary<string, byte[]>();
        var files = new List<(long Tk, string Sha, byte[] Data)>();
        var exec = new RecordingExecutor();
        for (int i = 0; i < sizes.Length; i++)
        {
            var (sha, data) = MakeBlob(sizes[i], 500 + i);
            blobs[sha] = data;
            long tk = 1000 + i;
            exec.RegisterFile(tk, data.Length);
            files.Add((tk, sha, data));
        }

        var store = new ChaosStore(blobs, seed: 42);
        var trace = new HydrationTraceLog();
        await using var coordinator = new HydrationCoordinator(store, exec, trace, maxConcurrency: 8, maxChunkSize: 32_768);

        // Phase 1: 64 readers, unaligned reads, 35% racing cancels, 15% of store reads fail.
        var readers = new Task[64];
        for (int r = 0; r < readers.Length; r++)
        {
            int readerId = r;
            readers[r] = Task.Run(() =>
            {
                var rng = new Random(7000 + readerId);
                for (int op = 0; op < 20; op++)
                {
                    var f = files[rng.Next(files.Count)];
                    long offset = rng.Next(0, f.Data.Length);
                    long len = Math.Min(1 + rng.Next(0, 90_000), f.Data.Length - offset);
                    coordinator.EnqueueFetch(new HydrationRequest(Ctx(f.Tk, f.Sha, f.Data.Length, readerId * 1000L + op), offset, len, 0, f.Data.Length));
                    if (rng.NextDouble() < 0.35)
                    {
                        coordinator.Cancel(new CancelRequest(f.Tk, rng.Next(0, f.Data.Length), 1 + rng.Next(0, 65_536), IsAborted: true));
                    }
                }
            });
        }

        await Task.WhenAll(readers);
        await coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(trace.TotalFailures > 0, "The chaos store should have produced some failures.");

        // Phase 2: faults off; every worker must still be alive to serve a full verify pass.
        store.FaultsEnabled = false;
        foreach (var f in files)
        {
            coordinator.EnqueueFetch(new HydrationRequest(Ctx(f.Tk, f.Sha, f.Data.Length, 999_000 + f.Tk), 0, RangeMath.CfEof, 0, RangeMath.CfEof));
        }
        await coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Empty(exec.AlignmentViolations);
        Assert.All(exec.Failures, f => Assert.True(CloudStatus.IsCloudFileStatus(f.Status)));
        foreach (var f in files)
        {
            Assert.True(exec.IsFullyHydrated(f.Tk), $"tk={f.Tk} ({f.Data.Length} B) was not fully hydrated");
            Assert.Equal(SHA256.HashData(f.Data), SHA256.HashData(exec.GetFileBytes(f.Tk)));
        }
    }
}
