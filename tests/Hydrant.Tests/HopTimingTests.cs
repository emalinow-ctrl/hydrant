using System.Diagnostics.Tracing;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class HopTimingTests
{
    [Fact]
    public void HopTimingTracker_ComputesPercentilesAndEmitsEventSource()
    {
        int hopEventsSeen = 0;
        using var listener = new HopEventListener(() => Interlocked.Increment(ref hopEventsSeen));
        var tracker = new HopTimingTracker(capacity: 64, emitEventSource: true);

        for (int i = 1; i <= 100; i++)
        {
            tracker.Record(new HopTimingSample(
                DemandAndEnqueueMs: 0.01 * i,
                WorkerWakeupMs: 0.02 * i,
                HttpFirstByteMs: 0.10 * i,
                BodyReadMs: 0.05 * i,
                CfExecuteMs: 0.08 * i,
                TraceOverheadMs: 0.04 * i,
                TotalMs: 0.30 * i,
                BytesTransferred: 65_536));
        }

        TimingReportDto report = tracker.BuildReport();
        Assert.True(report.Enabled);
        Assert.Equal(64, report.SampleCount); // bounded ring buffer
        Assert.Equal(100L * 65_536, report.TotalBytesTransferred);
        Assert.Contains(report.Hops, h => h.Name == "demand_and_enqueue" && h.P50Ms > 0);
        Assert.Contains(report.Hops, h => h.Name == "cf_execute" && h.P99Ms >= h.P50Ms);
        Assert.Contains(report.Hops, h => h.Name == "total_in_hydrant");
        Assert.True(hopEventsSeen >= 100);

        string table = tracker.FormatTable();
        Assert.Contains("demand_and_enqueue", table);
        Assert.Contains("cf_execute", table);
    }

    private sealed class HopEventListener : EventListener
    {
        private readonly Action _onHop;
        public HopEventListener(Action onHop) => _onHop = onHop;

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == HydrantEventSource.ProviderName)
            {
                EnableEvents(eventSource, EventLevel.Informational);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventId == 8)
            {
                _onHop();
            }
        }
    }
}
