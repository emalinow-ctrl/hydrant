using System.Security.Cryptography;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

/// <summary>
/// cldflt.sys accepts an answer to FETCH_DATA only while some handle on the file is open. If the last
/// reader closes first, the answer fails with 0x8007018E but the request stays pending, and no later
/// read of that file ever gets a new FETCH_DATA. Found by the live torture run (Win32 426 on one file).
/// </summary>
public sealed class OrphanedRequestTests
{
    private const int HrRequestCanceled = unchecked((int)0x8007018E);

    private sealed class HandleAwareKernel(int fileSize, bool canReopen = true) : ICfExecutor
    {
        private readonly Lock _sync = new();
        private int _openHandles;

        public byte[] Disk { get; } = new byte[fileSize];
        public int PendingRequests { get; private set; }
        public int Rejected { get; private set; }
        public int FailuresDelivered { get; private set; }
        public int OpenHandles { get { lock (_sync) { return _openHandles; } } }

        public void ReaderAsks() { lock (_sync) { _openHandles++; PendingRequests++; } }

        public void ReaderCloses() { lock (_sync) { _openHandles--; } }

        public int TransferData(TransferContext context, long offset, ReadOnlyMemory<byte> data)
        {
            lock (_sync)
            {
                if (_openHandles == 0)
                {
                    Rejected++;
                    return HrRequestCanceled;
                }
                data.Span.CopyTo(Disk.AsSpan((int)offset));
                PendingRequests = 0;
                return CloudStatus.STATUS_SUCCESS;
            }
        }

        public int FailTransfer(TransferContext context, long offset, long length, int cloudStatus)
        {
            lock (_sync)
            {
                if (_openHandles == 0)
                {
                    Rejected++;
                    return HrRequestCanceled;
                }
                FailuresDelivered++;
                PendingRequests = 0;
                return CloudStatus.STATUS_SUCCESS;
            }
        }

        public IDisposable? HoldFileOpen(TransferContext context)
        {
            if (!canReopen)
            {
                return null;
            }
            lock (_sync) { _openHandles++; }
            return new Handle(this);
        }

        private sealed class Handle(HandleAwareKernel kernel) : IDisposable
        {
            public void Dispose() => kernel.ReaderCloses();
        }
    }

    private sealed class ClosingStore(byte[] data, Action beforeReturn, bool fail) : IBlobStore
    {
        public ValueTask<byte[]> ReadRangeAsync(string sha256Hex, long offset, int length, CancellationToken cancellationToken)
        {
            beforeReturn();
            if (fail)
            {
                throw new IOException("Simulated read error.");
            }
            return ValueTask.FromResult(data.AsSpan((int)offset, length).ToArray());
        }
    }

    private static async Task<(HandleAwareKernel Kernel, byte[] Data, HydrationTraceLog Trace)> RunAsync(
        bool dedicatedWorkers, long requestKey, bool fail = false, bool canReopen = true)
    {
        byte[] data = new byte[65_535];
        new Random(7).NextBytes(data);
        string sha = Convert.ToHexStringLower(SHA256.HashData(data));
        var kernel = new HandleAwareKernel(data.Length, canReopen);
        var trace = new HydrationTraceLog();

        // The only reader closes while the store read is running, and no CANCEL_FETCH_DATA arrives.
        var store = new ClosingStore(data, kernel.ReaderCloses, fail);
        await using var coordinator = new HydrationCoordinator(
            store, kernel, trace, maxConcurrency: 2, maxChunkSize: 65_536, useDedicatedWorkers: dedicatedWorkers);

        kernel.ReaderAsks();
        var ctx = new TransferContext(1, 5, requestKey, 0, data.Length, "orphan.bin", sha, 1, 1, FileId: 42);
        coordinator.EnqueueFetch(new HydrationRequest(ctx, 0, data.Length, 0, 0));
        await coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        return (kernel, data, trace);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(false, 77)]
    public async Task RequestWhoseLastReaderClosedIsStillAnswered(bool dedicatedWorkers, long requestKey)
    {
        var (kernel, data, trace) = await RunAsync(dedicatedWorkers, requestKey);

        Assert.Equal(1, kernel.Rejected);
        Assert.Equal(0, kernel.PendingRequests);
        Assert.Equal(data, kernel.Disk);
        Assert.Equal(0, kernel.OpenHandles);
        Assert.DoesNotContain(trace.Snapshot(), e => e.Kind == HydrationEventKind.TransferFailed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailureIsAlsoDeliveredAfterTheLastReaderClosed(bool dedicatedWorkers)
    {
        var (kernel, _, _) = await RunAsync(dedicatedWorkers, requestKey: 0, fail: true);

        Assert.Equal(1, kernel.FailuresDelivered);
        Assert.Equal(0, kernel.PendingRequests);
        Assert.Equal(0, kernel.OpenHandles);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FileThatCannotBeReopenedIsReportedAndNotRetried(bool dedicatedWorkers)
    {
        var (kernel, _, trace) = await RunAsync(dedicatedWorkers, requestKey: 0, canReopen: false);

        Assert.Equal(1, kernel.Rejected);
        Assert.Contains(trace.Snapshot(), e => e.Kind == HydrationEventKind.TransferFailed && e.Status == HrRequestCanceled);
    }
}
