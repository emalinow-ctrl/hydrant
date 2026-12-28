using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Tracing;

namespace Hydrant.Core;

/// <summary>
/// NativeAOT-safe ETW / EventPipe observability provider for Hydrant.
/// Readable live with <c>dotnet-counters monitor --counters Hydrant-Provider</c>,
/// <c>dotnet-trace collect --providers Hydrant-Provider</c>, and PerfView.
/// </summary>
[EventSource(Name = ProviderName)]
public sealed class HydrantEventSource : EventSource
{
    public const string ProviderName = "Hydrant-Provider";

    public static readonly HydrantEventSource Log = new();

    private readonly EventCounter _transferLatencyMs;
    private readonly IncrementingEventCounter _bytesRequestedRate;
    private readonly IncrementingEventCounter _bytesTransferredRate;
    private readonly IncrementingEventCounter _bytesCancelledSkippedRate;
    private readonly IncrementingEventCounter _transferFailuresRate;
    private readonly PollingCounter _totalBytesRequestedCounter;
    private readonly PollingCounter _totalBytesTransferredCounter;
    private readonly PollingCounter _totalFetchesCounter;
    private readonly PollingCounter _totalCancelsCounter;

    private long _totalBytesRequested;
    private long _totalBytesTransferred;
    private long _totalFetches;
    private long _totalCancels;

    private HydrantEventSource()
    {
        _transferLatencyMs = new EventCounter("transfer-latency-ms", this)
        {
            DisplayName = "Transfer Latency",
            DisplayUnits = "ms",
        };
        _bytesRequestedRate = new IncrementingEventCounter("bytes-requested", this)
        {
            DisplayName = "Bytes Requested",
            DisplayUnits = "B",
            DisplayRateTimeScale = TimeSpan.FromSeconds(1),
        };
        _bytesTransferredRate = new IncrementingEventCounter("bytes-transferred", this)
        {
            DisplayName = "Bytes Transferred",
            DisplayUnits = "B",
            DisplayRateTimeScale = TimeSpan.FromSeconds(1),
        };
        _bytesCancelledSkippedRate = new IncrementingEventCounter("bytes-cancelled-skipped", this)
        {
            DisplayName = "Bytes Cancelled (Skipped)",
            DisplayUnits = "B",
            DisplayRateTimeScale = TimeSpan.FromSeconds(1),
        };
        _transferFailuresRate = new IncrementingEventCounter("transfer-failures", this)
        {
            DisplayName = "Transfer Failures",
            DisplayUnits = "count",
            DisplayRateTimeScale = TimeSpan.FromSeconds(1),
        };
        _totalBytesRequestedCounter = new PollingCounter("total-bytes-requested", this, () => Volatile.Read(ref _totalBytesRequested))
        {
            DisplayName = "Total Bytes Requested",
            DisplayUnits = "B",
        };
        _totalBytesTransferredCounter = new PollingCounter("total-bytes-transferred", this, () => Volatile.Read(ref _totalBytesTransferred))
        {
            DisplayName = "Total Bytes Transferred",
            DisplayUnits = "B",
        };
        _totalFetchesCounter = new PollingCounter("total-fetches", this, () => Volatile.Read(ref _totalFetches))
        {
            DisplayName = "Total Fetch Callbacks",
            DisplayUnits = "count",
        };
        _totalCancelsCounter = new PollingCounter("total-cancels", this, () => Volatile.Read(ref _totalCancels))
        {
            DisplayName = "Total Cancel Callbacks",
            DisplayUnits = "count",
        };
    }

    [NonEvent]
    public void Record(in HydrationEvent ev)
    {
        switch (ev.Kind)
        {
            case HydrationEventKind.FetchRequested:
            case HydrationEventKind.WholeFileFallback:
                Interlocked.Increment(ref _totalFetches);
                Interlocked.Add(ref _totalBytesRequested, ev.Requested.Length);
                _bytesRequestedRate.Increment(ev.Requested.Length);
                if (IsEnabled(EventLevel.Informational, EventKeywords.None))
                {
                    FetchRequested(ev.TransferKey, ev.Requested.Start, ev.Requested.Length, unchecked((int)ev.ProcessId));
                }
                break;

            case HydrationEventKind.Transferred:
                Interlocked.Add(ref _totalBytesTransferred, ev.Transferred.Length);
                _bytesTransferredRate.Increment(ev.Transferred.Length);
                _transferLatencyMs.WriteMetric(ev.ElapsedMs);
                if (IsEnabled(EventLevel.Informational, EventKeywords.None))
                {
                    TransferCompleted(ev.TransferKey, ev.Transferred.Start, ev.Transferred.Length, ev.ElapsedMs);
                }
                break;

            case HydrationEventKind.TransferFailed:
                _transferFailuresRate.Increment();
                if (IsEnabled(EventLevel.Warning, EventKeywords.None))
                {
                    TransferFailed(ev.TransferKey, ev.Transferred.Start, ev.Transferred.Length, ev.Status);
                }
                break;

            case HydrationEventKind.CancelRequested:
                Interlocked.Increment(ref _totalCancels);
                if (IsEnabled(EventLevel.Informational, EventKeywords.None))
                {
                    CancelRequested(ev.TransferKey, ev.Requested.Start, ev.Requested.Length);
                }
                break;

            case HydrationEventKind.CancelledSkip:
                _bytesCancelledSkippedRate.Increment(ev.Requested.Length);
                if (IsEnabled(EventLevel.Verbose, EventKeywords.None))
                {
                    CancelledSkip(ev.TransferKey, ev.Requested.Start, ev.Requested.Length);
                }
                break;

            case HydrationEventKind.PartialCancelTrim:
                if (IsEnabled(EventLevel.Informational, EventKeywords.None))
                {
                    PartialCancelTrim(ev.TransferKey, ev.Requested.Length, ev.Transferred.Length);
                }
                break;
        }
    }

    [Event(1, Level = EventLevel.Informational, Message = "FETCH tk={0} off={1} len={2} pid={3}")]
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode", Justification = "All event payload parameters are unmanaged primitive types.")]
    public unsafe void FetchRequested(long transferKey, long offset, long length, int processId)
    {
        if (!IsEnabled()) return;
        EventData* desc = stackalloc EventData[4];
        desc[0] = new EventData { DataPointer = (nint)(&transferKey), Size = sizeof(long) };
        desc[1] = new EventData { DataPointer = (nint)(&offset), Size = sizeof(long) };
        desc[2] = new EventData { DataPointer = (nint)(&length), Size = sizeof(long) };
        desc[3] = new EventData { DataPointer = (nint)(&processId), Size = sizeof(int) };
        WriteEventCore(1, 4, desc);
    }

    [Event(2, Level = EventLevel.Informational, Message = "XFER tk={0} off={1} len={2} ms={3}")]
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode", Justification = "All event payload parameters are unmanaged primitive types.")]
    public unsafe void TransferCompleted(long transferKey, long offset, long length, double elapsedMs)
    {
        if (!IsEnabled()) return;
        EventData* desc = stackalloc EventData[4];
        desc[0] = new EventData { DataPointer = (nint)(&transferKey), Size = sizeof(long) };
        desc[1] = new EventData { DataPointer = (nint)(&offset), Size = sizeof(long) };
        desc[2] = new EventData { DataPointer = (nint)(&length), Size = sizeof(long) };
        desc[3] = new EventData { DataPointer = (nint)(&elapsedMs), Size = sizeof(double) };
        WriteEventCore(2, 4, desc);
    }

    [Event(3, Level = EventLevel.Warning, Message = "FAIL tk={0} off={1} len={2} status=0x{3:X8}")]
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode", Justification = "All event payload parameters are unmanaged primitive types.")]
    public unsafe void TransferFailed(long transferKey, long offset, long length, int status)
    {
        if (!IsEnabled()) return;
        EventData* desc = stackalloc EventData[4];
        desc[0] = new EventData { DataPointer = (nint)(&transferKey), Size = sizeof(long) };
        desc[1] = new EventData { DataPointer = (nint)(&offset), Size = sizeof(long) };
        desc[2] = new EventData { DataPointer = (nint)(&length), Size = sizeof(long) };
        desc[3] = new EventData { DataPointer = (nint)(&status), Size = sizeof(int) };
        WriteEventCore(3, 4, desc);
    }

    [Event(4, Level = EventLevel.Informational, Message = "CANCEL tk={0} off={1} len={2}")]
    public void CancelRequested(long transferKey, long offset, long length)
    {
        if (!IsEnabled()) return;
        WriteEvent(4, transferKey, offset, length);
    }

    [Event(5, Level = EventLevel.Verbose, Message = "SKIP tk={0} off={1} len={2}")]
    public void CancelledSkip(long transferKey, long offset, long length)
    {
        if (!IsEnabled()) return;
        WriteEvent(5, transferKey, offset, length);
    }

    [Event(6, Level = EventLevel.Informational, Message = "TRIM tk={0} reqLen={1} survivingLen={2}")]
    public void PartialCancelTrim(long transferKey, long requestedLength, long survivingLength)
    {
        if (!IsEnabled()) return;
        WriteEvent(6, transferKey, requestedLength, survivingLength);
    }

    [Event(7, Level = EventLevel.Error, Message = "WORKER_FAULT tk={0} type={1} msg={2}")]
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode", Justification = "All event payload parameters are primitive types and strings.")]
    public unsafe void WorkerFault(long transferKey, string exceptionType, string message)
    {
        if (!IsEnabled()) return;
        exceptionType ??= string.Empty;
        message ??= string.Empty;
        fixed (char* typePtr = exceptionType)
        fixed (char* msgPtr = message)
        {
            EventData* desc = stackalloc EventData[3];
            desc[0] = new EventData { DataPointer = (nint)(&transferKey), Size = sizeof(long) };
            desc[1] = new EventData { DataPointer = (nint)typePtr, Size = (exceptionType.Length + 1) * sizeof(char) };
            desc[2] = new EventData { DataPointer = (nint)msgPtr, Size = (message.Length + 1) * sizeof(char) };
            WriteEventCore(7, 3, desc);
        }
    }

    [Event(8, Level = EventLevel.Informational, Message = "HOP demand={0:F3}ms wake={1:F3}ms ttfb={2:F3}ms body={3:F3}ms cfexec={4:F3}ms trace={5:F3}ms total={6:F3}ms bytes={7}")]
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode", Justification = "All event payload parameters are unmanaged primitive types.")]
    public unsafe void HopTiming(
        double demandAndEnqueueMs,
        double workerWakeupMs,
        double httpFirstByteMs,
        double bodyReadMs,
        double cfExecuteMs,
        double traceOverheadMs,
        double totalMs,
        int bytesTransferred)
    {
        if (!IsEnabled()) return;
        EventData* desc = stackalloc EventData[8];
        desc[0] = new EventData { DataPointer = (nint)(&demandAndEnqueueMs), Size = sizeof(double) };
        desc[1] = new EventData { DataPointer = (nint)(&workerWakeupMs), Size = sizeof(double) };
        desc[2] = new EventData { DataPointer = (nint)(&httpFirstByteMs), Size = sizeof(double) };
        desc[3] = new EventData { DataPointer = (nint)(&bodyReadMs), Size = sizeof(double) };
        desc[4] = new EventData { DataPointer = (nint)(&cfExecuteMs), Size = sizeof(double) };
        desc[5] = new EventData { DataPointer = (nint)(&traceOverheadMs), Size = sizeof(double) };
        desc[6] = new EventData { DataPointer = (nint)(&totalMs), Size = sizeof(double) };
        desc[7] = new EventData { DataPointer = (nint)(&bytesTransferred), Size = sizeof(int) };
        WriteEventCore(8, 8, desc);
    }

    protected override void Dispose(bool disposing)
    {
        _transferLatencyMs.Dispose();
        _bytesRequestedRate.Dispose();
        _bytesTransferredRate.Dispose();
        _bytesCancelledSkippedRate.Dispose();
        _transferFailuresRate.Dispose();
        _totalBytesRequestedCounter.Dispose();
        _totalBytesTransferredCounter.Dispose();
        _totalFetchesCounter.Dispose();
        _totalCancelsCounter.Dispose();
        base.Dispose(disposing);
    }
}
