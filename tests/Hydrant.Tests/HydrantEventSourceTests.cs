using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class HydrantEventSourceTests
{
    private sealed class CaptureListener : EventListener
    {
        public ConcurrentQueue<(int EventId, string? EventName, IReadOnlyList<object?> Payload)> Events { get; } = new();
        public ConcurrentDictionary<string, double> Counters { get; } = new(StringComparer.Ordinal);

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == HydrantEventSource.ProviderName)
            {
                EnableEvents(
                    eventSource,
                    EventLevel.Verbose,
                    EventKeywords.All,
                    new Dictionary<string, string?> { ["EventCounterIntervalSec"] = "1" });
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventName == "EventCounters" &&
                eventData.Payload is { Count: > 0 } &&
                eventData.Payload[0] is IDictionary<string, object> payload &&
                payload.TryGetValue("Name", out object? nameObj) &&
                nameObj is string name)
            {
                double value = 0;
                if (payload.TryGetValue("Mean", out object? meanObj)) value = Convert.ToDouble(meanObj);
                else if (payload.TryGetValue("Increment", out object? incObj)) value = Convert.ToDouble(incObj);
                Counters[name] = value;
                return;
            }

            Events.Enqueue((eventData.EventId, eventData.EventName, eventData.Payload?.ToArray() ?? []));
        }
    }

    [Fact]
    public void EventSourceManifestIsValidAndEmitsStructuredEvents()
    {
        using var listener = new CaptureListener();
        var log = new HydrationTraceLog();

        log.Record(new HydrationEvent(
            DateTimeOffset.UtcNow,
            HydrationEventKind.FetchRequested,
            "a.bin",
            TransferKey: 42,
            new ByteRange(0, 8192),
            new ByteRange(0, 8192),
            ProcessId: 9001,
            ElapsedMs: 0,
            CloudStatus.STATUS_SUCCESS));

        log.Record(new HydrationEvent(
            DateTimeOffset.UtcNow,
            HydrationEventKind.Transferred,
            "a.bin",
            TransferKey: 42,
            new ByteRange(0, 8192),
            new ByteRange(0, 8192),
            ProcessId: 9001,
            ElapsedMs: 3.5,
            CloudStatus.STATUS_SUCCESS));

        log.Record(new HydrationEvent(
            DateTimeOffset.UtcNow,
            HydrationEventKind.TransferFailed,
            "a.bin",
            TransferKey: 42,
            new ByteRange(8192, 16384),
            new ByteRange(8192, 16384),
            ProcessId: 9001,
            ElapsedMs: 1.2,
            CloudStatus.STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE));

        log.Record(new HydrationEvent(
            DateTimeOffset.UtcNow,
            HydrationEventKind.CancelRequested,
            "a.bin",
            TransferKey: 42,
            new ByteRange(4096, 8192),
            new ByteRange(4096, 8192),
            ProcessId: 9001,
            ElapsedMs: 0,
            CloudStatus.STATUS_SUCCESS));

        log.Record(new HydrationEvent(
            DateTimeOffset.UtcNow,
            HydrationEventKind.CancelledSkip,
            "a.bin",
            TransferKey: 42,
            new ByteRange(4096, 8192),
            ByteRange.Empty,
            ProcessId: 9001,
            ElapsedMs: 0.4,
            CloudStatus.STATUS_CLOUD_FILE_REQUEST_CANCELED));

        log.Record(new HydrationEvent(
            DateTimeOffset.UtcNow,
            HydrationEventKind.PartialCancelTrim,
            "a.bin",
            TransferKey: 42,
            new ByteRange(0, 16384),
            new ByteRange(0, 4096),
            ProcessId: 9001,
            ElapsedMs: 0.2,
            CloudStatus.STATUS_SUCCESS));

        HydrantEventSource.Log.WorkerFault(42, "InvalidOperationException", "boom");

        var events = listener.Events.ToArray();
        Assert.Contains(events, e => e.EventId == 1 && e.EventName == "FetchRequested");
        Assert.Contains(events, e => e.EventId == 2 && e.EventName == "TransferCompleted");
        Assert.Contains(events, e => e.EventId == 3 && e.EventName == "TransferFailed");
        Assert.Contains(events, e => e.EventId == 4 && e.EventName == "CancelRequested");
        Assert.Contains(events, e => e.EventId == 5 && e.EventName == "CancelledSkip");
        Assert.Contains(events, e => e.EventId == 6 && e.EventName == "PartialCancelTrim");
        Assert.Contains(events, e => e.EventId == 7 && e.EventName == "WorkerFault");
    }

    [Fact]
    public async Task EventCountersPublishMetricsForDotnetCounters()
    {
        using var listener = new CaptureListener();
        var log = new HydrationTraceLog();

        log.Record(new HydrationEvent(
            DateTimeOffset.UtcNow,
            HydrationEventKind.FetchRequested,
            "b.bin",
            TransferKey: 77,
            new ByteRange(0, 4096),
            new ByteRange(0, 4096),
            ProcessId: 1234,
            ElapsedMs: 0,
            CloudStatus.STATUS_SUCCESS));

        log.Record(new HydrationEvent(
            DateTimeOffset.UtcNow,
            HydrationEventKind.Transferred,
            "b.bin",
            TransferKey: 77,
            new ByteRange(0, 4096),
            new ByteRange(0, 4096),
            ProcessId: 1234,
            ElapsedMs: 2.5,
            CloudStatus.STATUS_SUCCESS));

        string[] expected = ["transfer-latency-ms", "bytes-requested", "bytes-transferred", "total-bytes-transferred"];
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && !expected.All(listener.Counters.ContainsKey))
        {
            await Task.Delay(50);
        }

        foreach (string name in expected)
        {
            Assert.True(listener.Counters.ContainsKey(name), $"Expected {name} counter");
        }
    }
}
