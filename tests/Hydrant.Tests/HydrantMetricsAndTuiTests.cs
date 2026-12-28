using System.Diagnostics.Metrics;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class HydrantMetricsAndTuiTests
{
    [Fact]
    public void MeterEmitsCountersCacheAndCryptoMetricsFromTraceLog()
    {
        long bytesTransferred = 0;
        long bytesCancelled = 0;
        long fetches = 0;
        long cacheHits = 0;
        long verifiedBlocks = 0;
        double lastDuration = -1;

        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == HydrantMetrics.MeterName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((inst, value, _, _) =>
        {
            if (inst.Name == "hydrant.bytes.transferred") Interlocked.Add(ref bytesTransferred, value);
            if (inst.Name == "hydrant.bytes.cancelled_skipped") Interlocked.Add(ref bytesCancelled, value);
            if (inst.Name == "hydrant.fetches") Interlocked.Add(ref fetches, value);
            if (inst.Name == "hydrant.cache.hits") Interlocked.Add(ref cacheHits, value);
            if (inst.Name == "hydrant.crypto.verified_blocks") Interlocked.Add(ref verifiedBlocks, value);
        });
        listener.SetMeasurementEventCallback<double>((inst, value, _, _) =>
        {
            if (inst.Name == "hydrant.transfer.duration.ms") lastDuration = value;
        });
        listener.Start();

        var trace = new HydrationTraceLog();
        trace.Record(new HydrationEvent(DateTimeOffset.UtcNow, HydrationEventKind.FetchRequested, "m.bin", 1, new ByteRange(0, 8192), new ByteRange(0, 8192), 10, 0, 0));
        trace.Record(new HydrationEvent(DateTimeOffset.UtcNow, HydrationEventKind.Transferred, "m.bin", 1, new ByteRange(0, 8192), new ByteRange(0, 8192), 10, 4.25, 0));
        trace.Record(new HydrationEvent(DateTimeOffset.UtcNow, HydrationEventKind.CancelledSkip, "m.bin", 1, new ByteRange(8192, 12288), ByteRange.Empty, 10, 0.5, CloudStatus.STATUS_CLOUD_FILE_REQUEST_CANCELED));
        HydrantMetrics.Shared.RecordCacheHit();
        HydrantMetrics.Shared.RecordVerifiedBlock();

        Assert.True(fetches >= 1);
        Assert.True(bytesTransferred >= 8192);
        Assert.True(bytesCancelled >= 4096);
        Assert.True(cacheHits >= 1);
        Assert.True(verifiedBlocks >= 1);
        Assert.True(lastDuration >= 0);
    }

    [Fact]
    public void LiveTuiRendererDrawsAllBlockHeatmapStatesAndPercentilesWithoutTty()
    {
        var renderer = new LiveTuiRenderer();
        renderer.Observe(new HydrationEvent(DateTimeOffset.UtcNow, HydrationEventKind.FetchRequested, "models/shard.safetensors", 1, new ByteRange(0, 65_536), new ByteRange(0, 65_536), 42, 0, 0));
        renderer.Observe(new HydrationEvent(DateTimeOffset.UtcNow, HydrationEventKind.Transferred, "models/shard.safetensors", 1, new ByteRange(0, 65_536), new ByteRange(0, 65_536), 42, 2.5, 0));
        renderer.MarkCached("models/shard.safetensors", new ByteRange(65_536, 65_536 * 2));
        renderer.MarkVerified("models/shard.safetensors", new ByteRange(65_536 * 2, 65_536 * 3));
        renderer.Observe(new HydrationEvent(DateTimeOffset.UtcNow, HydrationEventKind.FetchRequested, "models/shard.safetensors", 1, new ByteRange(65_536 * 3, 65_536 * 4), new ByteRange(65_536 * 3, 65_536 * 4), 42, 0, 0));
        renderer.Observe(new HydrationEvent(DateTimeOffset.UtcNow, HydrationEventKind.TransferFailed, "models/shard.safetensors", 1, new ByteRange(65_536 * 4, 65_536 * 5), new ByteRange(65_536 * 4, 65_536 * 5), 42, 1.0, CloudStatus.STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE));

        string frame = renderer.RenderFrame(
            "partial",
            "Range",
            TimeSpan.FromSeconds(5),
            327_680,
            65_536,
            4096,
            1,
            barWidth: 20,
            ansi: false,
            cacheHits: 7,
            cacheMisses: 2,
            verifiedBlocks: 3);

        Assert.Contains("HYDRANT LIVE BLOCK HEATMAP", frame);
        Assert.Contains("models/shard.safetensors", frame);
        Assert.Contains("█", frame);
        Assert.Contains("▓", frame);
        Assert.Contains("✓", frame);
        Assert.Contains("▒", frame);
        Assert.Contains("✕", frame);
        Assert.Contains("hits=7 misses=2", frame);
        Assert.Contains("PQ/Merkle Verified: 3 blk", frame);
        Assert.Contains("P50=2.50 ms", frame);
    }
}
