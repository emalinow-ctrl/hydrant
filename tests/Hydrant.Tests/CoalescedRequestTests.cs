using System.Security.Cryptography;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

/// <summary>
/// Overlapping FETCH_DATA requests share one demand set, but CfExecute names a single RequestKey.
/// Found by the live torture run: when the request whose key was used had been cancelled,
/// cldflt.sys rejected the transfer, Hydrant dropped the slice, and the other readers waiting
/// on the same bytes timed out.
/// </summary>
public sealed class CoalescedRequestTests
{
    private const int HrRequestCanceled = unchecked((int)0x8007018E);

    /// <summary>Rejects transfers sent under cancelled RequestKeys, like cldflt.sys does.</summary>
    private sealed class KernelLikeExecutor(HashSet<long> cancelledKeys, long fileSize) : ICfExecutor
    {
        private readonly Lock _sync = new();
        public byte[] Disk { get; } = new byte[fileSize];
        public bool[] Present { get; } = new bool[fileSize];
        public List<long> RejectedKeys { get; } = [];
        public List<(long RequestKey, long Offset, long Length)> Failures { get; } = [];

        public int TransferData(TransferContext context, long offset, ReadOnlyMemory<byte> data)
        {
            lock (_sync)
            {
                if (cancelledKeys.Contains(context.RequestKey))
                {
                    RejectedKeys.Add(context.RequestKey);
                    return HrRequestCanceled;
                }
                data.Span.CopyTo(Disk.AsSpan((int)offset));
                Array.Fill(Present, true, (int)offset, data.Length);
                return CloudStatus.STATUS_SUCCESS;
            }
        }

        public int FailTransfer(TransferContext context, long offset, long length, int cloudStatus)
        {
            lock (_sync)
            {
                if (cancelledKeys.Contains(context.RequestKey))
                {
                    RejectedKeys.Add(context.RequestKey);
                    return HrRequestCanceled;
                }
                Failures.Add((context.RequestKey, offset, length));
                return CloudStatus.STATUS_SUCCESS;
            }
        }
    }

    private sealed class GatedStore(byte[] data) : IBlobStore
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Fail { get; init; }

        public async ValueTask<byte[]> ReadRangeAsync(string sha256Hex, long offset, int length, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (Fail)
            {
                throw new IOException("Simulated disk read error.");
            }
            int take = (int)Math.Min(length, data.Length - offset);
            return data.AsSpan((int)offset, take).ToArray();
        }
    }

    private static (byte[] Data, string Sha) Blob(int size)
    {
        byte[] data = new byte[size];
        new Random(size).NextBytes(data);
        return (data, Convert.ToHexStringLower(SHA256.HashData(data)));
    }

    [Fact]
    public async Task TransferRejectedForACancelledRequestIsResentForTheReaderStillWaiting()
    {
        var (data, sha) = Blob(65_536);
        var store = new GatedStore(data);
        var cancelled = new HashSet<long>();
        var exec = new KernelLikeExecutor(cancelled, data.Length);
        await using var coordinator = new HydrationCoordinator(store, exec, new HydrationTraceLog(), maxConcurrency: 2, maxChunkSize: 65_536);

        // Reader 2 asks for the first 16 KB and its chunk is claimed under its key. Reader 1 then
        // asks for the whole file, so the first 16 KB are owed to both readers.
        var reader1 = new TransferContext(1, 5, RequestKey: 101, 0, data.Length, "shared.bin", sha, 1, 1);
        var reader2 = new TransferContext(1, 5, RequestKey: 202, 0, data.Length, "shared.bin", sha, 2, 1);
        coordinator.EnqueueFetch(new HydrationRequest(reader2, 0, 16_384, 0, 16_384));
        await store.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        coordinator.EnqueueFetch(new HydrationRequest(reader1, 0, data.Length, 0, data.Length));

        // Reader 2 goes away inside the kernel. No CANCEL reaches Hydrant before the transfer.
        lock (cancelled)
        {
            cancelled.Add(202);
        }
        store.Release.SetResult();
        await coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.All(exec.Present, Assert.True);
        Assert.Equal(data, exec.Disk);
    }

    [Fact]
    public async Task CancelFromOneReaderKeepsBytesAnotherReaderStillNeeds()
    {
        var (data, sha) = Blob(65_536);
        var store = new GatedStore(data);
        var exec = new KernelLikeExecutor([], data.Length);
        await using var coordinator = new HydrationCoordinator(store, exec, new HydrationTraceLog(), maxConcurrency: 2, maxChunkSize: 65_536);

        var reader1 = new TransferContext(1, 7, RequestKey: 301, 0, data.Length, "shared.bin", sha, 1, 1);
        var reader2 = new TransferContext(1, 7, RequestKey: 302, 0, data.Length, "shared.bin", sha, 2, 1);
        coordinator.EnqueueFetch(new HydrationRequest(reader1, 0, data.Length, 0, data.Length));
        await store.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        coordinator.EnqueueFetch(new HydrationRequest(reader2, 0, data.Length, 0, data.Length));

        // Only reader 2 cancels. Reader 1 still needs every byte.
        coordinator.Cancel(new CancelRequest(7, 0, data.Length, IsAborted: true, RequestKey: 302, Sha256Hex: sha));
        store.Release.SetResult();
        await coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.All(exec.Present, Assert.True);
        Assert.Equal(data, exec.Disk);
    }

    [Fact]
    public async Task CancelFromTheOnlyReaderStillAbortsTheRead()
    {
        var (data, sha) = Blob(65_536);
        var store = new GatedStore(data);
        var exec = new KernelLikeExecutor([], data.Length);
        await using var coordinator = new HydrationCoordinator(store, exec, new HydrationTraceLog(), maxConcurrency: 2, maxChunkSize: 65_536);

        var reader = new TransferContext(1, 8, RequestKey: 401, 0, data.Length, "solo.bin", sha, 1, 1);
        coordinator.EnqueueFetch(new HydrationRequest(reader, 0, data.Length, 0, data.Length));
        await store.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        coordinator.Cancel(new CancelRequest(8, 0, data.Length, IsAborted: true, RequestKey: 401, Sha256Hex: sha));
        await coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.DoesNotContain(exec.Present, b => b);
    }

    [Fact]
    public async Task FailureRejectedForACancelledRequestIsResentForTheReaderStillWaiting()
    {
        var (data, sha) = Blob(8192);
        var store = new GatedStore(data) { Fail = true };
        var cancelled = new HashSet<long>();
        var exec = new KernelLikeExecutor(cancelled, data.Length);
        await using var coordinator = new HydrationCoordinator(store, exec, new HydrationTraceLog(), maxConcurrency: 1);

        var reader1 = new TransferContext(1, 6, RequestKey: 11, 0, data.Length, "f.bin", sha, 1, 1);
        var reader2 = new TransferContext(1, 6, RequestKey: 22, 0, data.Length, "f.bin", sha, 2, 1);
        coordinator.EnqueueFetch(new HydrationRequest(reader2, 0, 8192, 0, 8192));
        await store.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        coordinator.EnqueueFetch(new HydrationRequest(reader1, 0, 8192, 0, 8192));
        lock (cancelled)
        {
            cancelled.Add(22);
        }
        store.Release.SetResult();
        await coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var failure = Assert.Single(exec.Failures);
        Assert.Equal(11, failure.RequestKey);
    }

    [Fact]
    public async Task UnkeyedCancelFromOneReaderKeepsBytesAnotherUnkeyedReaderStillNeeds()
    {
        var (data, sha) = Blob(65_536);
        var store = new GatedStore(data);
        var exec = new KernelLikeExecutor([], data.Length);
        await using var coordinator = new HydrationCoordinator(store, exec, new HydrationTraceLog(), maxConcurrency: 2, maxChunkSize: 65_536);

        // Real cldflt.sys sends RequestKey == 0 for both FETCH_DATA and CANCEL_FETCH_DATA.
        var reader1 = new TransferContext(1, 20, RequestKey: 0, 0, data.Length, "shared.bin", sha, 1, 1);
        var reader2 = new TransferContext(1, 20, RequestKey: 0, 0, data.Length, "shared.bin", sha, 2, 1);
        coordinator.EnqueueFetch(new HydrationRequest(reader1, 0, data.Length, 0, data.Length));
        await store.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        coordinator.EnqueueFetch(new HydrationRequest(reader2, 0, data.Length, 0, data.Length));

        // Reader 1 cancels; reader 2 still needs every byte.
        coordinator.Cancel(new CancelRequest(20, 0, data.Length, IsAborted: true, RequestKey: 0, Sha256Hex: sha));
        store.Release.SetResult();
        await coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.All(exec.Present, Assert.True);
        Assert.Equal(data, exec.Disk);
    }

    [Fact]
    public async Task UnkeyedCancelFromOnlyReaderStillAbortsInFlightRead()
    {
        var (data, sha) = Blob(65_536);
        var store = new GatedStore(data);
        var exec = new KernelLikeExecutor([], data.Length);
        await using var coordinator = new HydrationCoordinator(store, exec, new HydrationTraceLog(), maxConcurrency: 2, maxChunkSize: 65_536);

        var reader = new TransferContext(1, 21, RequestKey: 0, 0, data.Length, "solo.bin", sha, 1, 1);
        coordinator.EnqueueFetch(new HydrationRequest(reader, 0, data.Length, 0, data.Length));
        await store.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        coordinator.Cancel(new CancelRequest(21, 0, data.Length, IsAborted: true, RequestKey: 0, Sha256Hex: sha));
        await coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.DoesNotContain(exec.Present, b => b);
    }

    /// <summary>Returns one error for the first transfer under a key, and accepts everything else.</summary>
    private sealed class RejectOnceExecutor(long rejectedKey, int error) : ICfExecutor
    {
        private readonly Lock _sync = new();
        private bool _rejected;
        public List<(long RequestKey, long Offset)> Accepted { get; } = [];

        public int TransferData(TransferContext context, long offset, ReadOnlyMemory<byte> data)
        {
            lock (_sync)
            {
                if (context.RequestKey == rejectedKey && !_rejected)
                {
                    _rejected = true;
                    return error;
                }
                Accepted.Add((context.RequestKey, offset));
                return CloudStatus.STATUS_SUCCESS;
            }
        }

        public int FailTransfer(TransferContext context, long offset, long length, int cloudStatus) => CloudStatus.STATUS_SUCCESS;
    }

    [Theory]
    [InlineData(unchecked((int)0x8007018E), true)]  // 398 ERROR_CLOUD_FILE_REQUEST_CANCELED
    [InlineData(unchecked((int)0x80070189), true)]  // 393 ERROR_CLOUD_FILE_REQUEST_ABORTED
    [InlineData(unchecked((int)0x8007018B), false)] // 395 ERROR_CLOUD_FILE_ACCESS_DENIED
    public async Task OnlyCanceledAndAbortedTransfersDropTheRequest(int error, bool requestGone)
    {
        const int chunk = 65_536;
        var (data, sha) = Blob(2 * chunk);
        var store = new GatedStore(data);
        var exec = new RejectOnceExecutor(rejectedKey: 502, error);
        var trace = new HydrationTraceLog();
        await using var coordinator = new HydrationCoordinator(store, exec, trace, maxConcurrency: 1, maxChunkSize: chunk);

        var reader1 = new TransferContext(1, 30, RequestKey: 501, 0, data.Length, "shared.bin", sha, 1, 1);
        var reader2 = new TransferContext(1, 30, RequestKey: 502, 0, data.Length, "shared.bin", sha, 2, 1);
        coordinator.EnqueueFetch(new HydrationRequest(reader2, 0, data.Length, 0, data.Length));
        await store.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        coordinator.EnqueueFetch(new HydrationRequest(reader1, 0, data.Length, 0, data.Length));
        store.Release.SetResult();
        await coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // Reader 2's first chunk is rejected. It is offered the second one only if it is still waiting.
        Assert.Contains((501L, 0L), exec.Accepted);
        Assert.Contains((501L, (long)chunk), exec.Accepted);
        Assert.Equal(!requestGone, exec.Accepted.Contains((502L, (long)chunk)));

        HydrationEvent rejected = Assert.Single(trace.Snapshot(), e => e.Kind == HydrationEventKind.TransferFailed);
        Assert.Equal(error, rejected.Status);
        Assert.Equal(requestGone ? "request 502 already gone" : null, rejected.Note);
    }
}

public sealed class PerFileOrderTests
{
    private sealed class OrderRecorder : ICfExecutor
    {
        private readonly Lock _sync = new();
        public List<long> Offsets { get; } = [];

        public int TransferData(TransferContext context, long offset, ReadOnlyMemory<byte> data)
        {
            lock (_sync)
            {
                Offsets.Add(offset);
            }
            return CloudStatus.STATUS_SUCCESS;
        }

        public int FailTransfer(TransferContext context, long offset, long length, int cloudStatus) => CloudStatus.STATUS_SUCCESS;
    }

    /// <summary>The first chunk is the slowest, so parallel workers would transfer later chunks first.</summary>
    private sealed class SlowStartStore(byte[] data) : IBlobStore
    {
        public async ValueTask<byte[]> ReadRangeAsync(string sha256Hex, long offset, int length, CancellationToken cancellationToken)
        {
            await Task.Delay(offset == 0 ? 200 : 1, cancellationToken).ConfigureAwait(false);
            int take = (int)Math.Min(length, data.Length - offset);
            return data.AsSpan((int)offset, take).ToArray();
        }
    }

    [Fact]
    public async Task ChunksOfOneFileAreTransferredInFileOrder()
    {
        byte[] data = new byte[4 * 65_536 + 123];
        new Random(9).NextBytes(data);
        string sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data));
        var exec = new OrderRecorder();
        await using var coordinator = new HydrationCoordinator(new SlowStartStore(data), exec, new HydrationTraceLog(), maxConcurrency: 8, maxChunkSize: 65_536);

        var ctx = new TransferContext(1, 9, 900, 0, data.Length, "big.bin", sha, 1, 1);
        coordinator.EnqueueFetch(new HydrationRequest(ctx, 0, RangeMath.CfEof, 0, RangeMath.CfEof));
        await coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal([0L, 65_536L, 131_072L, 196_608L, 262_144L], exec.Offsets);
    }
}
