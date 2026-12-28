using System.Threading.Channels;

namespace Hydrant.Core;

/// <summary>
/// Bounded ring-buffer hydration telemetry log.
/// Never grows unboundedly in long-running mounts and formats optional console output
/// asynchronously on a background reader so <c>OnFetchData</c> and transfer workers
/// never block on synchronous stdout locks or string formatting.
/// </summary>
public sealed class HydrationTraceLog : IDisposable
{
    public const int DefaultRingCapacity = 4_096;

    private readonly Action<string>? _consoleSink;
    private readonly Action<HydrationEvent>? _eventSink;
    private readonly HydrationEvent[] _ring;
    private readonly Lock _ringLock = new();
    private readonly Channel<HydrationEvent>? _consoleChannel;
    private readonly Task? _consoleTask;
    private int _ringWrite;
    private int _ringCount;
    private long _totalRequestedBytes;
    private long _totalTransferredBytes;
    private long _totalCancelledBytesSkipped;
    private long _totalFailures;
    private int _disposed;

    public HydrationTraceLog(
        Action<string>? consoleSink = null,
        Action<HydrationEvent>? eventSink = null,
        int ringCapacity = DefaultRingCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ringCapacity, 64);
        _consoleSink = consoleSink;
        _eventSink = eventSink;
        _ring = new HydrationEvent[ringCapacity];

        if (_consoleSink is not null)
        {
            _consoleChannel = Channel.CreateBounded<HydrationEvent>(new BoundedChannelOptions(1_024)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            });
            _consoleTask = Task.Run(DrainConsoleAsync);
        }
    }

    public long TotalRequestedBytes => Interlocked.Read(ref _totalRequestedBytes);
    public long TotalTransferredBytes => Interlocked.Read(ref _totalTransferredBytes);
    public long TotalCancelledBytesSkipped => Interlocked.Read(ref _totalCancelledBytesSkipped);
    public long TotalFailures => Interlocked.Read(ref _totalFailures);

    public IReadOnlyCollection<HydrationEvent> Snapshot()
    {
        lock (_ringLock)
        {
            if (_ringCount == 0)
            {
                return [];
            }

            var result = new HydrationEvent[_ringCount];
            if (_ringCount < _ring.Length)
            {
                Array.Copy(_ring, 0, result, 0, _ringCount);
            }
            else
            {
                int firstPart = _ring.Length - _ringWrite;
                Array.Copy(_ring, _ringWrite, result, 0, firstPart);
                Array.Copy(_ring, 0, result, firstPart, _ringWrite);
            }
            return result;
        }
    }

    public void Record(in HydrationEvent ev)
    {
        lock (_ringLock)
        {
            _ring[_ringWrite] = ev;
            _ringWrite = (_ringWrite + 1) % _ring.Length;
            if (_ringCount < _ring.Length)
            {
                _ringCount++;
            }
        }

        switch (ev.Kind)
        {
            case HydrationEventKind.FetchRequested:
            case HydrationEventKind.WholeFileFallback:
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

        _consoleChannel?.Writer.TryWrite(ev);
        _eventSink?.Invoke(ev);

        HydrantEventSource.Log.Record(in ev);
        HydrantMetrics.Shared.Record(in ev);
    }

    private async Task DrainConsoleAsync()
    {
        if (_consoleChannel is null || _consoleSink is null)
        {
            return;
        }

        try
        {
            await foreach (HydrationEvent ev in _consoleChannel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    _consoleSink(FormatEvent(ev));
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _consoleChannel?.Writer.TryComplete();
        try
        {
            _consoleTask?.Wait(TimeSpan.FromMilliseconds(500));
        }
        catch
        {
        }
    }
}
