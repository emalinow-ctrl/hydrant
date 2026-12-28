using System.Collections.Concurrent;
using System.Text;

namespace Hydrant.Core;

public enum TuiBlockState : byte
{
    Sparse = 0,
    InFlight = 1,
    Hydrated = 2,
    Cached = 3,
    Verified = 4,
    Failed = 5,
}

/// <summary>
/// Pure cross-platform ANSI VT100 frame renderer for the live block-hydration heatmap (<c>--tui</c>).
/// Tracks per-file 64 KB block states (<c>░</c> sparse, <c>▒</c> in-flight, <c>█</c> hydrated,
/// <c>▓</c> NVMe-cached, <c>✓</c> PQ/Merkle-verified, <c>✕</c> failed) and P50/P99 latencies.
/// </summary>
public sealed class LiveTuiRenderer
{
    public const int BlockSize = 65_536;
    private const int MaxTrackedFiles = 8;
    private const int MaxSamples = 256;

    private readonly ConcurrentDictionary<string, FileHeatmap> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly double[] _latencies = new double[MaxSamples];
    private int _latencyIdx;
    private int _latencyCount;
    private readonly Lock _latencyLock = new();

    public void Observe(in HydrationEvent ev)
    {
        if (string.IsNullOrEmpty(ev.Path) || ev.Path.StartsWith("tk:", StringComparison.Ordinal))
        {
            return;
        }

        FileHeatmap map = _files.GetOrAdd(ev.Path, static p => new FileHeatmap(p));
        map.LastTouchUtc = DateTimeOffset.UtcNow;

        switch (ev.Kind)
        {
            case HydrationEventKind.FetchRequested:
            case HydrationEventKind.WholeFileFallback:
                map.MarkRange(ev.Transferred.IsEmpty ? ev.Requested : ev.Transferred, TuiBlockState.InFlight);
                break;
            case HydrationEventKind.Transferred:
                bool pqVerified = !string.IsNullOrEmpty(ev.Note) && ev.Note.Contains("verified", StringComparison.OrdinalIgnoreCase);
                bool nvmeCached = !string.IsNullOrEmpty(ev.Note) && ev.Note.Contains("cached", StringComparison.OrdinalIgnoreCase);
                TuiBlockState doneState = pqVerified
                    ? TuiBlockState.Verified
                    : nvmeCached ? TuiBlockState.Cached : TuiBlockState.Hydrated;
                map.MarkRange(ev.Transferred, doneState);
                RecordLatency(ev.ElapsedMs);
                break;
            case HydrationEventKind.TransferFailed:
                map.MarkRange(ev.Transferred.IsEmpty ? ev.Requested : ev.Transferred, TuiBlockState.Failed);
                break;
            case HydrationEventKind.CancelledSkip:
                map.MarkRange(ev.Requested, TuiBlockState.Sparse, onlyIfInFlight: true);
                break;
        }
    }

    public void MarkCached(string path, ByteRange range)
    {
        if (string.IsNullOrEmpty(path) || range.IsEmpty)
        {
            return;
        }
        FileHeatmap map = _files.GetOrAdd(path, static p => new FileHeatmap(p));
        map.LastTouchUtc = DateTimeOffset.UtcNow;
        map.MarkRange(range, TuiBlockState.Cached);
    }

    public void MarkVerified(string path, ByteRange range)
    {
        if (string.IsNullOrEmpty(path) || range.IsEmpty)
        {
            return;
        }
        FileHeatmap map = _files.GetOrAdd(path, static p => new FileHeatmap(p));
        map.LastTouchUtc = DateTimeOffset.UtcNow;
        map.MarkRange(range, TuiBlockState.Verified);
    }

    private void RecordLatency(double ms)
    {
        lock (_latencyLock)
        {
            _latencies[_latencyIdx] = ms;
            _latencyIdx = (_latencyIdx + 1) % MaxSamples;
            if (_latencyCount < MaxSamples)
            {
                _latencyCount++;
            }
        }
    }

    public (double P50, double P99) GetLatencyPercentiles()
    {
        double[] copy;
        lock (_latencyLock)
        {
            if (_latencyCount == 0)
            {
                return (0, 0);
            }
            copy = _latencies.AsSpan(0, _latencyCount).ToArray();
        }
        Array.Sort(copy);
        double p50 = copy[(int)((copy.Length - 1) * 0.50)];
        double p99 = copy[(int)((copy.Length - 1) * 0.99)];
        return (p50, p99);
    }

    public string RenderFrame(
        string policy,
        string mode,
        TimeSpan uptime,
        long requestedBytes,
        long transferredBytes,
        long cancelledSkippedBytes,
        long failures,
        int barWidth = 36,
        bool ansi = true,
        long cacheHits = 0,
        long cacheMisses = 0,
        long verifiedBlocks = 0)
    {
        string cReset = ansi ? "\x1b[0m" : string.Empty;
        string cBold = ansi ? "\x1b[1m" : string.Empty;
        string cCyan = ansi ? "\x1b[36m" : string.Empty;
        string cBlue = ansi ? "\x1b[94m" : string.Empty;
        string cMagenta = ansi ? "\x1b[95m" : string.Empty;
        string cGreen = ansi ? "\x1b[32m" : string.Empty;
        string cYellow = ansi ? "\x1b[33m" : string.Empty;
        string cRed = ansi ? "\x1b[31m" : string.Empty;
        string cDim = ansi ? "\x1b[90m" : string.Empty;

        var (p50, p99) = GetLatencyPercentiles();
        double mbPerSec = uptime.TotalSeconds > 0.1
            ? (transferredBytes / (1024.0 * 1024.0)) / uptime.TotalSeconds
            : 0.0;

        var sb = new StringBuilder(1280);
        sb.Append(cBold).Append(cCyan)
          .Append("HYDRANT LIVE BLOCK HEATMAP").Append(cReset)
          .Append($"   policy={policy}  mode={mode}  uptime={uptime:hh\\:mm\\:ss}").AppendLine();
        sb.Append(new string('─', 78)).AppendLine();
        sb.Append($"  Requested:   {requestedBytes,14:N0} B   ")
          .Append(cGreen).Append($"Transferred: {transferredBytes,14:N0} B").Append(cReset).AppendLine();
        sb.Append(cYellow).Append($"  CancelSaved: {cancelledSkippedBytes,14:N0} B").Append(cReset)
          .Append($"   Failures:    {(failures > 0 ? cRed : string.Empty)}{failures,14:N0}{(failures > 0 ? cReset : string.Empty)}").AppendLine();
        sb.Append($"  Throughput:  {mbPerSec,10:F2} MiB/s   ")
          .Append($"Latency P50={p50:F2} ms  P99={p99:F2} ms").AppendLine();
        sb.Append(cBlue).Append($"  NVMe Cache:  hits={cacheHits:N0} misses={cacheMisses:N0}").Append(cReset)
          .Append("   ").Append(cMagenta).Append($"PQ/Merkle Verified: {verifiedBlocks:N0} blk").Append(cReset).AppendLine();
        sb.AppendLine();
        sb.Append($"  Legend: {cDim}░{cReset} sparse  {cYellow}▒{cReset} in-flight  {cGreen}█{cReset} hydrated  {cBlue}▓{cReset} NVMe-cached  {cMagenta}✓{cReset} PQ-verified  {cRed}✕{cReset} failed").AppendLine();
        sb.Append(new string('─', 78)).AppendLine();

        var top = _files.Values
            .OrderByDescending(f => f.LastTouchUtc)
            .Take(MaxTrackedFiles)
            .ToList();

        if (top.Count == 0)
        {
            sb.Append(cDim).Append("  (waiting for cldflt.sys FETCH_DATA callbacks...)").Append(cReset).AppendLine();
        }
        else
        {
            foreach (FileHeatmap file in top)
            {
                string label = file.Path.Length > 34 ? "…" + file.Path[^33..] : file.Path;
                sb.Append($"  {label,-35} ");
                file.RenderBar(sb, barWidth, cDim, cYellow, cGreen, cBlue, cMagenta, cRed, cReset);
                sb.Append($" {file.HydratedCount} blk").AppendLine();
            }
        }

        return sb.ToString();
    }

    private sealed class FileHeatmap(string path)
    {
        private readonly Lock _sync = new();
        private readonly Dictionary<long, TuiBlockState> _blocks = [];
        private long _maxBlock = 1;

        public string Path { get; } = path;
        public DateTimeOffset LastTouchUtc { get; set; } = DateTimeOffset.UtcNow;
        public int HydratedCount { get; private set; }

        public void MarkRange(ByteRange range, TuiBlockState state, bool onlyIfInFlight = false)
        {
            if (range.IsEmpty)
            {
                return;
            }

            long startBlk = range.Start / BlockSize;
            long endBlk = (range.End - 1) / BlockSize;
            long cappedEnd = Math.Min(endBlk, startBlk + 512);

            lock (_sync)
            {
                if (endBlk > _maxBlock)
                {
                    _maxBlock = endBlk;
                }

                for (long b = startBlk; b <= cappedEnd; b++)
                {
                    if (onlyIfInFlight && (!_blocks.TryGetValue(b, out var cur) || cur != TuiBlockState.InFlight))
                    {
                        continue;
                    }
                    _blocks[b] = state;
                }

                HydratedCount = _blocks.Values.Count(s => s is TuiBlockState.Hydrated or TuiBlockState.Cached or TuiBlockState.Verified);
            }
        }

        public void RenderBar(
            StringBuilder sb,
            int width,
            string cDim,
            string cYellow,
            string cGreen,
            string cBlue,
            string cMagenta,
            string cRed,
            string cReset)
        {
            lock (_sync)
            {
                long span = Math.Max(1, _maxBlock + 1);
                for (int i = 0; i < width; i++)
                {
                    long lo = (i * span) / width;
                    long hi = Math.Max(lo, (((i + 1) * span) / width) - 1);
                    TuiBlockState cell = TuiBlockState.Sparse;

                    foreach (var (blk, st) in _blocks)
                    {
                        if (blk >= lo && blk <= hi && st > cell)
                        {
                            cell = st;
                        }
                    }

                    switch (cell)
                    {
                        case TuiBlockState.Hydrated:
                            sb.Append(cGreen).Append('█').Append(cReset);
                            break;
                        case TuiBlockState.Cached:
                            sb.Append(cBlue).Append('▓').Append(cReset);
                            break;
                        case TuiBlockState.Verified:
                            sb.Append(cMagenta).Append('✓').Append(cReset);
                            break;
                        case TuiBlockState.InFlight:
                            sb.Append(cYellow).Append('▒').Append(cReset);
                            break;
                        case TuiBlockState.Failed:
                            sb.Append(cRed).Append('✕').Append(cReset);
                            break;
                        default:
                            sb.Append(cDim).Append('░').Append(cReset);
                            break;
                    }
                }
            }
        }
    }
}
