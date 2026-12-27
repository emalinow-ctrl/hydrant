using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class IntervalSetTests
{
    [Fact]
    public void AddMergesOverlappingAndAdjacentIntervals()
    {
        var set = new IntervalSet();
        set.Add(new ByteRange(0, 4096));
        set.Add(new ByteRange(8192, 16384));
        Assert.Equal(2, set.Count);

        set.Add(new ByteRange(4096, 8192));
        Assert.Equal(1, set.Count);
        Assert.Equal(new ByteRange(0, 16384), set.Snapshot()[0]);
    }

    [Fact]
    public void SubtractSplitsLeftMiddleRightAndWholeIntervals()
    {
        var set = new IntervalSet();
        set.Add(new ByteRange(0, 65536));

        // Carve out middle [16384..32768)
        Assert.True(set.Subtract(new ByteRange(16384, 32768)));
        Assert.Equal([new ByteRange(0, 16384), new ByteRange(32768, 65536)], set.Snapshot());

        // Carve out left prefix
        Assert.True(set.Subtract(new ByteRange(0, 4096)));
        Assert.Equal([new ByteRange(4096, 16384), new ByteRange(32768, 65536)], set.Snapshot());

        // Carve out right suffix
        Assert.True(set.Subtract(new ByteRange(61440, 65536)));
        Assert.Equal([new ByteRange(4096, 16384), new ByteRange(32768, 61440)], set.Snapshot());

        // Non-overlapping subtract is a no-op
        Assert.False(set.Subtract(new ByteRange(16384, 32768)));
        Assert.Equal(40960, set.TotalLength);
    }

    [Fact]
    public void FindFirstUncoveredSkipsInFlightSlices()
    {
        var demand = new IntervalSet();
        demand.Add(new ByteRange(0, 65536));
        demand.Add(new ByteRange(131072, 196608));

        var inFlight = new IntervalSet();
        inFlight.Add(new ByteRange(0, 32768));

        Assert.Equal(new ByteRange(32768, 65536), demand.FindFirstUncovered(inFlight));

        inFlight.Add(new ByteRange(32768, 65536));
        Assert.Equal(new ByteRange(131072, 196608), demand.FindFirstUncovered(inFlight));
    }
}
