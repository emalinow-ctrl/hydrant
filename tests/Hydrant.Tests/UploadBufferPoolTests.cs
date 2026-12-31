using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class UploadBufferPoolTests
{
    private const int MiB = 1024 * 1024;

    [Fact]
    public async Task HeldBytesNeverPassTheBudget()
    {
        var pool = new UploadBufferPool(8 * MiB);
        byte[] a = await pool.RentAsync(5 * MiB, default);
        ValueTask<byte[]> b = pool.RentAsync(5 * MiB, default);
        Assert.False(b.IsCompleted);
        Assert.Equal(5 * MiB, pool.Held);

        pool.Return(a, 5 * MiB);
        byte[] got = await b.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(got.Length >= 5 * MiB);
        Assert.Equal(5 * MiB, pool.Held);
        pool.Return(got, 5 * MiB);
        Assert.Equal(0, pool.Held);
    }

    [Fact]
    public async Task WaitersAreServedInOrderAndALargeOneIsNotStarved()
    {
        var pool = new UploadBufferPool(4 * MiB);
        byte[] first = await pool.RentAsync(3 * MiB, default);
        ValueTask<byte[]> big = pool.RentAsync(4 * MiB, default);
        ValueTask<byte[]> small = pool.RentAsync(1024, default); // would fit now, but must queue behind the big one
        Assert.False(big.IsCompleted);
        Assert.False(small.IsCompleted);

        pool.Return(first, 3 * MiB);
        byte[] b = await big.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(small.IsCompleted);
        pool.Return(b, 4 * MiB);
        pool.Return(await small.AsTask().WaitAsync(TimeSpan.FromSeconds(5)), 1024);
        Assert.Equal(0, pool.Held);
    }

    [Fact]
    public async Task ARequestLargerThanTheBudgetIsServedAlone()
    {
        var pool = new UploadBufferPool(2 * MiB);
        byte[] huge = await pool.RentAsync(6 * MiB, default);
        Assert.Equal(6 * MiB, pool.Held);
        pool.Return(huge, 6 * MiB);
        Assert.Equal(0, pool.Held);
    }

    [Fact]
    public async Task ACancelledWaiterGivesUpItsPlace()
    {
        var pool = new UploadBufferPool(2 * MiB);
        byte[] a = await pool.RentAsync(2 * MiB, default);
        using var cts = new CancellationTokenSource();
        ValueTask<byte[]> waiting = pool.RentAsync(2 * MiB, cts.Token);
        ValueTask<byte[]> next = pool.RentAsync(MiB, default);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.AsTask());
        pool.Return(a, 2 * MiB);
        pool.Return(await next.AsTask().WaitAsync(TimeSpan.FromSeconds(5)), MiB);
        Assert.Equal(0, pool.Held);
    }

    [Fact]
    public async Task LargeBuffersAreReused()
    {
        var pool = new UploadBufferPool(16 * MiB);
        byte[] a = await pool.RentAsync(5 * MiB, default);
        pool.Return(a, 5 * MiB);
        byte[] b = await pool.RentAsync(5 * MiB, default);
        Assert.Same(a, b);
        pool.Return(b, 5 * MiB);
    }
}
