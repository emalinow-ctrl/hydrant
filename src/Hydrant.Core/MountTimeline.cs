using System.Diagnostics;

namespace Hydrant.Core;

/// <summary>
/// One-shot <see cref="Stopwatch.GetTimestamp"/> marks for the life of a mount: when the
/// connection warm-up started and finished, when the sync root connected, and when the first
/// <c>FETCH_DATA</c> callback arrived and was answered. On Windows the timestamps are raw
/// QueryPerformanceCounter values, which every process on the machine shares, so a benchmark
/// can line them up with its own clock to split a cold read into kernel and Hydrant time.
/// Each mark is written once; later calls are a single read of a field that is already set.
/// </summary>
public static class MountTimeline
{
    private static long s_warmUpStartTicks;
    private static long s_warmUpDoneTicks;
    private static long s_connectedTicks;
    private static long s_firstCallbackTicks;
    private static long s_firstTransferDoneTicks;

    public static void MarkWarmUpStart() => MarkOnce(ref s_warmUpStartTicks);

    public static void MarkWarmUpDone() => MarkOnce(ref s_warmUpDoneTicks);

    public static void MarkConnected() => MarkOnce(ref s_connectedTicks);

    public static void MarkFirstCallback() => MarkOnce(ref s_firstCallbackTicks);

    public static void MarkFirstTransferDone() => MarkOnce(ref s_firstTransferDoneTicks);

    public static MountTimelineDto Snapshot() => new()
    {
        Frequency = Stopwatch.Frequency,
        WarmUpStartTicks = Volatile.Read(ref s_warmUpStartTicks),
        WarmUpDoneTicks = Volatile.Read(ref s_warmUpDoneTicks),
        ConnectedTicks = Volatile.Read(ref s_connectedTicks),
        FirstCallbackTicks = Volatile.Read(ref s_firstCallbackTicks),
        FirstTransferDoneTicks = Volatile.Read(ref s_firstTransferDoneTicks),
    };

    /// <summary>Clears every mark. For tests only.</summary>
    internal static void Reset()
    {
        Volatile.Write(ref s_warmUpStartTicks, 0);
        Volatile.Write(ref s_warmUpDoneTicks, 0);
        Volatile.Write(ref s_connectedTicks, 0);
        Volatile.Write(ref s_firstCallbackTicks, 0);
        Volatile.Write(ref s_firstTransferDoneTicks, 0);
    }

    private static void MarkOnce(ref long field)
    {
        if (Volatile.Read(ref field) == 0)
        {
            Interlocked.CompareExchange(ref field, Stopwatch.GetTimestamp(), 0);
        }
    }
}

/// <summary>Raw timestamps from <see cref="MountTimeline"/>, reported by <c>hydrant ctl timing</c>.</summary>
public sealed class MountTimelineDto
{
    public long Frequency { get; set; }
    public long WarmUpStartTicks { get; set; }
    public long WarmUpDoneTicks { get; set; }
    public long ConnectedTicks { get; set; }
    public long FirstCallbackTicks { get; set; }
    public long FirstTransferDoneTicks { get; set; }
}
