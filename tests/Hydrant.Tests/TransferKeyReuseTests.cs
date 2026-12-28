using System.Security.Cryptography;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

/// <summary>
/// cldflt.sys reuses TransferKey values. Found by the live torture run on a hosted Windows
/// runner: a read still in flight for file A finished after the key had been handed to file B,
/// and Hydrant wrote A's bytes through B's transfer, leaving B with the wrong SHA-256.
/// </summary>
public sealed class TransferKeyReuseTests
{
    private sealed class Recorder : ICfExecutor
    {
        private readonly Lock _sync = new();
        public List<(string Sha, long Offset, byte[] Bytes)> Transfers { get; } = [];

        public int TransferData(TransferContext context, long offset, ReadOnlyMemory<byte> data)
        {
            lock (_sync)
            {
                Transfers.Add((context.Sha256Hex, offset, data.ToArray()));
            }
            return CloudStatus.STATUS_SUCCESS;
        }

        public int FailTransfer(TransferContext context, long offset, long length, int cloudStatus)
            => CloudStatus.STATUS_SUCCESS;
    }

    /// <summary>Holds reads of one blob until released; serves every other blob at once.</summary>
    private sealed class HoldOneBlobStore(Dictionary<string, byte[]> blobs, string heldSha) : IBlobStore
    {
        public TaskCompletionSource HeldReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<byte[]> ReadRangeAsync(string sha256Hex, long offset, int length, CancellationToken cancellationToken)
        {
            if (sha256Hex == heldSha)
            {
                HeldReadStarted.TrySetResult();
                try
                {
                    await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Behave like a store that ignores cancellation and returns data anyway,
                    // the worst case for a stale read.
                }
            }
            byte[] src = blobs[sha256Hex];
            int take = (int)Math.Min(length, Math.Max(0, src.Length - offset));
            return src.AsSpan((int)offset, take).ToArray();
        }
    }

    [Fact]
    public async Task ReusedTransferKeyNeverReceivesTheOldFilesBytes()
    {
        byte[] a = new byte[65_536];
        byte[] b = new byte[65_536];
        new Random(1).NextBytes(a);
        new Random(2).NextBytes(b);
        string shaA = Convert.ToHexStringLower(SHA256.HashData(a));
        string shaB = Convert.ToHexStringLower(SHA256.HashData(b));

        var store = new HoldOneBlobStore(new() { [shaA] = a, [shaB] = b }, shaA);
        var exec = new Recorder();
        await using var coordinator = new HydrationCoordinator(store, exec, new HydrationTraceLog(), maxConcurrency: 4, maxChunkSize: 65_536);

        const long SharedKey = 77;
        var ctxA = new TransferContext(1, SharedKey, 1, 0, a.Length, "a.bin", shaA, 1, 1);
        var ctxB = new TransferContext(1, SharedKey, 2, 0, b.Length, "b.bin", shaB, 2, 1);

        coordinator.EnqueueFetch(new HydrationRequest(ctxA, 0, a.Length, 0, a.Length));
        await store.HeldReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // A's handles close (no cancel arrives), and the kernel hands the same key to file B.
        coordinator.EnqueueFetch(new HydrationRequest(ctxB, 0, b.Length, 0, b.Length));
        store.Release.TrySetResult();
        await coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.DoesNotContain(exec.Transfers, t => t.Sha == shaA);
        byte[] hydratedB = new byte[b.Length];
        foreach (var t in exec.Transfers.Where(t => t.Sha == shaB))
        {
            t.Bytes.CopyTo(hydratedB, t.Offset);
        }
        Assert.Equal(b, hydratedB);
    }

    [Fact]
    public async Task CancelForTheOldFileDoesNotCancelTheNewFilesDemand()
    {
        byte[] b = new byte[8192];
        new Random(3).NextBytes(b);
        string shaB = Convert.ToHexStringLower(SHA256.HashData(b));
        var store = new HoldOneBlobStore(new() { [shaB] = b }, shaB);
        var exec = new Recorder();
        await using var coordinator = new HydrationCoordinator(store, exec, new HydrationTraceLog(), maxConcurrency: 2);

        var ctxB = new TransferContext(1, 88, 5, 0, b.Length, "b.bin", shaB, 2, 1);
        coordinator.EnqueueFetch(new HydrationRequest(ctxB, 0, b.Length, 0, b.Length));
        await store.HeldReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // A late cancel that belongs to the key's previous file.
        coordinator.Cancel(new CancelRequest(88, 0, b.Length, IsAborted: true, Sha256Hex: new string('0', 64)));
        store.Release.TrySetResult();
        await coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var t = Assert.Single(exec.Transfers);
        Assert.Equal(b, t.Bytes);
    }
}
