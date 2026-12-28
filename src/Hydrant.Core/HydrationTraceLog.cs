using System.Collections.Concurrent;

namespace Hydrant.Core;

public sealed class HydrationTraceLog
{
    private readonly Action<string>? _consoleSink;
    private readonly Action<HydrationEvent>? _eventSink;
    private readonly ConcurrentQueue<HydrationEvent> _events = new();
    private long _totalRequestedBytes;
    private long _totalTransferredBytes;
    private long _totalCancelledBytesSkipped;
    private long _totalFailures;

    public HydrationTraceLog(Action<string>? consoleSink = null, Action<HydrationEvent>? eventSink = null)
    {
        _consoleSink = consoleSink;
        _eventSink = eventSink;
    }

    public long TotalRequestedBytes => Interlocked.Read(ref _totalRequestedBytes);
    public long TotalTransferredBytes => Interlocked.Read(ref _totalTransferredBytes);
    public long TotalCancelledBytesSkipped => Interlocked.Read(ref _totalCancelledBytesSkipped);
    public long TotalFailures => Interlocked.Read(ref _totalFailures);
    public IReadOnlyCollection<HydrationEvent> Snapshot() => _events.ToArray();

    public void Record(HydrationEvent ev)
    {
        _events.Enqueue(ev);
        switch (ev.Kind)
        {
            case HydrationEventKind.FetchRequested:
                Interlocked.Add(ref _totalRequestedBytes, ev.Requested.Length);
                break;
            case HydrationEventKind.Transferred:
                Interlocked.Add(ref _totalTransferredBytes, ev.Transferred.Length);
                break;
            case HydrationEventKind.CancelledSkip:
                Interlocked.Add(ref _totalCancelledBytesSkipped, ev.Requested.Length);
                break;
            case HydrationEventKind.TransferFailed:
                Interlocked.Increment(ref _totalFailures);
                break;
        }

        if (_consoleSink is not null)
        {
            _consoleSink(FormatEvent(ev));
        }
        _eventSink?.Invoke(ev);

        HydrantEventSource.Log.Record(in ev);
        HydrantMetrics.Shared.Record(in ev);
    }

    public static string FormatEvent(HydrationEvent ev)
    {
        string ts = ev.TimestampUtc.ToString("HH:mm:ss.fff");
        string tag = ev.Kind switch
        {
            HydrationEventKind.FetchRequested => "FETCH ",
            HydrationEventKind.Transferred => "XFER  ",
            HydrationEventKind.TransferFailed => "FAIL  ",
            HydrationEventKind.CancelRequested => "CANCEL",
            HydrationEventKind.CancelledSkip => "SKIP  ",
            HydrationEventKind.PartialCancelTrim => "TRIM  ",
            HydrationEventKind.WholeFileFallback => "FULL  ",
            _ => "EVENT ",
        };

        string statusPart = ev.Status == 0 ? string.Empty : $" status={CloudStatus.Format(ev.Status)}";
        string notePart = string.IsNullOrEmpty(ev.Note) ? string.Empty : $" ({ev.Note})";
        return $"[{ts}] {tag} {ev.Path} req={ev.Requested} xfer={ev.Transferred} pid={ev.ProcessId} {ev.ElapsedMs:F2}ms{statusPart}{notePart}";
    }
}
