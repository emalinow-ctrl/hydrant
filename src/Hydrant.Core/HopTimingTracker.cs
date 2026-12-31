using System.Diagnostics;
using System.Text;

namespace Hydrant.Core;

/// <summary>
/// Per-hop <see cref="Stopwatch.GetTimestamp"/> measurements for a single transferred chunk.
/// </summary>
public readonly record struct HopTimingSample(
    double DemandAndEnqueueMs,
    double WorkerWakeupMs,
    double HttpFirstByteMs,
    double BodyReadMs,
    double CfExecuteMs,
    double TraceOverheadMs,
    double TotalMs,
    int BytesTransferred);

public sealed class HopStatDto
{
    public string Name { get; set; } = string.Empty;
    public double P50Ms { get; set; }
    public double P99Ms { get; set; }
    public double MeanMs { get; set; }
}

public sealed class TimingReportDto
{
    public bool Enabled { get; set; }
    public int SampleCount { get; set; }
    public long TotalBytesTransferred { get; set; }
    public long TotalAllocatedBytes { get; set; }
    public double AllocBytesPerRead { get; set; }
    public double CpuMs { get; set; }
    public double CpuMsPerMb { get; set; }
    public List<HopStatDto> Hops { get; set; } = [];

    /// <summary>The hops of the very first chunk this mount transferred (the cold read).</summary>
    public FirstChunkDto? FirstChunk { get; set; }

    /// <summary>Raw timestamps of the mount's warm-up, connect and first callback.</summary>
    public MountTimelineDto? Timeline { get; set; }
}

public sealed class FirstChunkDto
{
    public double DemandAndEnqueueMs { get; set; }
    public double WorkerWakeupMs { get; set; }
    public double HttpFirstByteMs { get; set; }
    public double BodyReadMs { get; set; }
    public double CfExecuteMs { get; set; }
    public double TraceOverheadMs { get; set; }
    public double TotalMs { get; set; }
    public int BytesTransferred { get; set; }
}

/// <summary>
/// Thread-local / async-flow carrier used only when <c>--trace-timing</c> is enabled so
/// <see cref="HttpRangeBlobStore"/> can stamp response-headers (first-byte) arrival without
/// changing the <see cref="IBlobStore"/> interface or allocating on the untimed hot path.
/// </summary>
public sealed class HttpTimingStamp
{
    private static readonly AsyncLocal<HttpTimingStamp?> CurrentLocal = new();

    [ThreadStatic]
    private static HttpTimingStamp? t_inlineStamp;

    public long FirstByteTicks;

    public static HttpTimingStamp? Current
    {
        get => t_inlineStamp ?? CurrentLocal.Value;
        set => CurrentLocal.Value = value;
    }

    public static HttpTimingStamp AcquireThreadLocal()
    {
        HttpTimingStamp? s = t_inlineStamp;
        if (s is null)
        {
            s = new HttpTimingStamp();
            t_inlineStamp = s;
        }
        s.FirstByteTicks = 0;
        return s;
    }

    public static void ReleaseThreadLocal()
    {
        if (t_inlineStamp is not null)
        {
            t_inlineStamp.FirstByteTicks = 0;
        }
    }
}

/// <summary>
/// Bounded ring-buffer collector of per-hop chunk timings for <c>--trace-timing</c>.
/// Computes P50, P99, and mean latency for every hop in the read pipeline alongside
/// process-wide managed allocation and CPU-time budgets.
/// </summary>
public sealed class HopTimingTracker
{
    public const int DefaultCapacity = 16_384;

    private readonly HopTimingSample[] _ring;
    private readonly Lock _lock = new();
    private readonly long _startAllocBytes;
    private readonly TimeSpan _startCpuTime;
    private int _writeIndex;
    private int _count;
    private long _totalBytes;
    private HopTimingSample _first;
    private bool _hasFirst;

    public bool EmitEventSource { get; }

    public HopTimingTracker(int capacity = DefaultCapacity, bool emitEventSource = true)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 16);
        _ring = new HopTimingSample[capacity];
        EmitEventSource = emitEventSource;
        _startAllocBytes = GC.GetTotalAllocatedBytes(precise: false);
        _startCpuTime = Process.GetCurrentProcess().TotalProcessorTime;
    }

    public static double TicksToMs(long deltaTicks)
        => deltaTicks <= 0 ? 0.0 : (deltaTicks * 1000.0) / Stopwatch.Frequency;

    public void Record(in HopTimingSample sample)
    {
        lock (_lock)
        {
            if (!_hasFirst)
            {
                _first = sample;
                _hasFirst = true;
            }
            _ring[_writeIndex] = sample;
            _writeIndex = (_writeIndex + 1) % _ring.Length;
            if (_count < _ring.Length)
            {
                _count++;
            }
            _totalBytes += sample.BytesTransferred;
        }

        if (EmitEventSource)
        {
            HydrantEventSource.Log.HopTiming(
                sample.DemandAndEnqueueMs,
                sample.WorkerWakeupMs,
                sample.HttpFirstByteMs,
                sample.BodyReadMs,
                sample.CfExecuteMs,
                sample.TraceOverheadMs,
                sample.TotalMs,
                sample.BytesTransferred);
        }
    }

    public TimingReportDto BuildReport()
    {
        HopTimingSample[] snap;
        long totalBytes;
        HopTimingSample first;
        bool hasFirst;
        lock (_lock)
        {
            snap = new HopTimingSample[_count];
            Array.Copy(_ring, 0, snap, 0, _count);
            totalBytes = _totalBytes;
            first = _first;
            hasFirst = _hasFirst;
        }

        long allocDelta = Math.Max(0, GC.GetTotalAllocatedBytes(precise: false) - _startAllocBytes);
        double cpuMs = Math.Max(0, (Process.GetCurrentProcess().TotalProcessorTime - _startCpuTime).TotalMilliseconds);
        double totalMb = totalBytes / (1024.0 * 1024.0);

        var report = new TimingReportDto
        {
            Enabled = true,
            SampleCount = snap.Length,
            TotalBytesTransferred = totalBytes,
            TotalAllocatedBytes = allocDelta,
            AllocBytesPerRead = snap.Length > 0 ? Math.Round((double)allocDelta / snap.Length, 1) : 0,
            CpuMs = Math.Round(cpuMs, 2),
            CpuMsPerMb = totalMb > 0.001 ? Math.Round(cpuMs / totalMb, 3) : 0,
            Timeline = MountTimeline.Snapshot(),
            FirstChunk = hasFirst
                ? new FirstChunkDto
                {
                    DemandAndEnqueueMs = Math.Round(first.DemandAndEnqueueMs, 3),
                    WorkerWakeupMs = Math.Round(first.WorkerWakeupMs, 3),
                    HttpFirstByteMs = Math.Round(first.HttpFirstByteMs, 3),
                    BodyReadMs = Math.Round(first.BodyReadMs, 3),
                    CfExecuteMs = Math.Round(first.CfExecuteMs, 3),
                    TraceOverheadMs = Math.Round(first.TraceOverheadMs, 3),
                    TotalMs = Math.Round(first.TotalMs, 3),
                    BytesTransferred = first.BytesTransferred,
                }
                : null,
        };

        if (snap.Length > 0)
        {
            report.Hops.Add(ComputeStat("demand_and_enqueue", snap, static s => s.DemandAndEnqueueMs));
            report.Hops.Add(ComputeStat("worker_wakeup", snap, static s => s.WorkerWakeupMs));
            report.Hops.Add(ComputeStat("http_first_byte", snap, static s => s.HttpFirstByteMs));
            report.Hops.Add(ComputeStat("body_read", snap, static s => s.BodyReadMs));
            report.Hops.Add(ComputeStat("cf_execute", snap, static s => s.CfExecuteMs));
            report.Hops.Add(ComputeStat("trace_overhead", snap, static s => s.TraceOverheadMs));
            report.Hops.Add(ComputeStat("total_in_hydrant", snap, static s => s.TotalMs));
        }

        return report;
    }

    public string FormatTable()
    {
        TimingReportDto r = BuildReport();
        var sb = new StringBuilder();
        sb.AppendLine($"Per-hop timing breakdown ({r.SampleCount:N0} chunks, {r.TotalBytesTransferred:N0} B transferred):");
        sb.AppendLine($"  Allocations: {r.AllocBytesPerRead:N1} B/chunk ({r.TotalAllocatedBytes:N0} B total) | CPU: {r.CpuMs:F1} ms ({r.CpuMsPerMb:F3} ms/MB)");
        sb.AppendLine("  Hop                   |   P50 (ms) |   P99 (ms) |  Mean (ms)");
        sb.AppendLine("  ----------------------+------------+------------+-----------");
        foreach (HopStatDto h in r.Hops)
        {
            sb.AppendLine($"  {h.Name,-21} | {h.P50Ms,10:F3} | {h.P99Ms,10:F3} | {h.MeanMs,9:F3}");
        }
        return sb.ToString();
    }

    private static HopStatDto ComputeStat(string name, HopTimingSample[] samples, Func<HopTimingSample, double> selector)
    {
        double[] values = new double[samples.Length];
        double sum = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double v = selector(samples[i]);
            values[i] = v;
            sum += v;
        }
        Array.Sort(values);
        double p50 = values[(int)((values.Length - 1) * 0.50)];
        double p99 = values[(int)((values.Length - 1) * 0.99)];
        return new HopStatDto
        {
            Name = name,
            P50Ms = Math.Round(p50, 3),
            P99Ms = Math.Round(p99, 3),
            MeanMs = Math.Round(sum / values.Length, 3),
        };
    }
}
