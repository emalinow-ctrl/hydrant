using System.Diagnostics.Metrics;

namespace Hydrant.Core;

/// <summary>
/// OpenTelemetry-compatible <see cref="Meter"/> provider for Hydrant.
/// Plugs directly into <c>dotnet-counters</c>, OpenTelemetry .NET, Prometheus, Grafana, and .NET Aspire.
/// </summary>
public sealed class HydrantMetrics : IDisposable
{
    public const string MeterName = "Hydrant.Provider";
    public const string MeterVersion = "0.5.0";

    public static readonly HydrantMetrics Shared = new();

    private readonly Meter _meter;
    private readonly Counter<long> _bytesRequested;
    private readonly Counter<long> _bytesTransferred;
    private readonly Counter<long> _bytesCancelledSkipped;
    private readonly Counter<long> _failures;
    private readonly Counter<long> _fetches;
    private readonly Counter<long> _cancels;
    private readonly Counter<long> _cacheHits;
    private readonly Counter<long> _cacheMisses;
    private readonly Counter<long> _cacheEvictions;
    private readonly Counter<long> _verifiedBlocks;
    private readonly Histogram<double> _transferDurationMs;
    private long _totalVerifiedBlocks;

    public long TotalVerifiedBlocks => Interlocked.Read(ref _totalVerifiedBlocks);

    private HydrantMetrics()
    {
        _meter = new Meter(MeterName, MeterVersion);
        _bytesRequested = _meter.CreateCounter<long>("hydrant.bytes.requested", "By", "Total aligned bytes requested by cldflt.sys.");
        _bytesTransferred = _meter.CreateCounter<long>("hydrant.bytes.transferred", "By", "Total bytes transferred to cldflt.sys.");
        _bytesCancelledSkipped = _meter.CreateCounter<long>("hydrant.bytes.cancelled_skipped", "By", "Total bytes avoided due to CANCEL_FETCH_DATA.");
        _failures = _meter.CreateCounter<long>("hydrant.failures", "{error}", "Total failed transfer operations.");
        _fetches = _meter.CreateCounter<long>("hydrant.fetches", "{callback}", "Total FETCH_DATA callbacks received.");
        _cancels = _meter.CreateCounter<long>("hydrant.cancels", "{callback}", "Total CANCEL_FETCH_DATA callbacks received.");
        _cacheHits = _meter.CreateCounter<long>("hydrant.cache.hits", "{block}", "Total 64 KB NVMe cache block hits.");
        _cacheMisses = _meter.CreateCounter<long>("hydrant.cache.misses", "{block}", "Total 64 KB NVMe cache block misses.");
        _cacheEvictions = _meter.CreateCounter<long>("hydrant.cache.evictions", "{block}", "Total 64 KB NVMe cache blocks evicted by LRU.");
        _verifiedBlocks = _meter.CreateCounter<long>("hydrant.crypto.verified_blocks", "{block}", "Total 64 KB post-quantum or Merkle verified blocks.");
        _transferDurationMs = _meter.CreateHistogram<double>("hydrant.transfer.duration.ms", "ms", "Transfer completion latency in milliseconds.");
    }

    public void RecordCacheHit() => _cacheHits.Add(1);
    public void RecordCacheMiss() => _cacheMisses.Add(1);
    public void RecordCacheEviction() => _cacheEvictions.Add(1);

    public void RecordVerifiedBlock()
    {
        Interlocked.Increment(ref _totalVerifiedBlocks);
        _verifiedBlocks.Add(1);
    }

    public void Record(in HydrationEvent ev)
    {
        switch (ev.Kind)
        {
            case HydrationEventKind.FetchRequested:
            case HydrationEventKind.WholeFileFallback:
                _fetches.Add(1);
                if (ev.Requested.Length > 0)
                {
                    _bytesRequested.Add(ev.Requested.Length);
                }
                break;

            case HydrationEventKind.Transferred:
                if (ev.Transferred.Length > 0)
                {
                    _bytesTransferred.Add(ev.Transferred.Length);
                }
                if (ev.ElapsedMs >= 0)
                {
                    _transferDurationMs.Record(ev.ElapsedMs);
                }
                break;

            case HydrationEventKind.TransferFailed:
                _failures.Add(1);
                break;

            case HydrationEventKind.CancelRequested:
                _cancels.Add(1);
                break;

            case HydrationEventKind.CancelledSkip:
                if (ev.Requested.Length > 0)
                {
                    _bytesCancelledSkipped.Add(ev.Requested.Length);
                }
                break;
        }
    }

    public void Dispose() => _meter.Dispose();
}
