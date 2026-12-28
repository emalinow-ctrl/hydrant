using System.Diagnostics;
using System.Security.Cryptography;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using Hydrant.Core;

namespace Hydrant.Benchmarks;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Any(a => string.Equals(a, "--quick", StringComparison.OrdinalIgnoreCase)))
        {
            await RunQuickMarkdownReportAsync();
            return 0;
        }

        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
        return 0;
    }

    private static async Task RunQuickMarkdownReportAsync()
    {
        using var bench = new HydrantCoreBenchmarks();
        bench.Setup();

        // Warmup
        for (int i = 0; i < 64; i++)
        {
            bench.RangeMath_AlignAndValidate();
            bench.IntervalSet_CoalesceAndSubRangeCancel();
            await bench.Cas_LegacyAllocatingRead_64KB();
            await bench.Cas_PooledRandomAccessRead_64KB();
        }
        await bench.Coordinator_Hydrate16MiB_64KBChunks();

        Console.WriteLine("| Benchmark | Mean Latency | Throughput | Managed Alloc / Op |");
        Console.WriteLine("|---|---:|---:|---:|");

        MeasureSync("`RangeMath.AlignRequiredRange` + `IsValidTransferRange`", 200_000, 0, () => bench.RangeMath_AlignAndValidate());
        MeasureSync("`IntervalSet` 8-way coalesce + sub-range cancel", 50_000, 0, () => bench.IntervalSet_CoalesceAndSubRangeCancel());
        await MeasureAsync("`ContentAddressedStore` legacy `byte[]` read (64 KB)", 500, 65_536, () => bench.Cas_LegacyAllocatingRead_64KB());
        await MeasureAsync("`ContentAddressedStore` pooled `RandomAccess` read (64 KB)", 500, 65_536, () => bench.Cas_PooledRandomAccessRead_64KB());
        await MeasureAsync("`HydrationCoordinator` 16 MiB end-to-end (256 x 64 KB)", 10, 16L * 1024 * 1024, () => bench.Coordinator_Hydrate16MiB_64KBChunks(), multiThreaded: true);
    }

    private static void MeasureSync(string name, int iterations, long bytesPerOp, Action action)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < iterations; i++)
        {
            action();
        }
        TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
        long allocPerOp = (GC.GetAllocatedBytesForCurrentThread() - allocBefore) / iterations;
        PrintRow(name, elapsed.TotalNanoseconds / iterations, bytesPerOp, allocPerOp);
    }

    private static async Task MeasureAsync(string name, int iterations, long bytesPerOp, Func<Task> action, bool multiThreaded = false)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long allocBefore = multiThreaded ? GC.GetTotalAllocatedBytes(precise: true) : GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < iterations; i++)
        {
            await action();
        }
        TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
        long allocAfter = multiThreaded ? GC.GetTotalAllocatedBytes(precise: true) : GC.GetAllocatedBytesForCurrentThread();
        long allocPerOp = Math.Max(0, (allocAfter - allocBefore) / iterations);
        PrintRow(name, elapsed.TotalNanoseconds / iterations, bytesPerOp, allocPerOp);
    }

    private static void PrintRow(string name, double nsPerOp, long bytesPerOp, long allocBytes)
    {
        string latency = nsPerOp switch
        {
            < 1_000 => $"{nsPerOp:F1} ns",
            < 1_000_000 => $"{nsPerOp / 1_000.0:F2} us",
            _ => $"{nsPerOp / 1_000_000.0:F2} ms",
        };
        string throughput = bytesPerOp > 0
            ? $"{(bytesPerOp / (1024.0 * 1024.0 * 1024.0)) / (nsPerOp / 1_000_000_000.0):F2} GiB/s"
            : "—";
        string alloc = allocBytes < 1024 ? $"{allocBytes} B" : $"{allocBytes / 1024.0:F2} KiB";
        Console.WriteLine($"| {name} | {latency} | {throughput} | {alloc} |");
    }
}

[MemoryDiagnoser]
public class HydrantCoreBenchmarks : IDisposable
{
    private string _tempDir = string.Empty;
    private ContentAddressedStore _cas = null!;
    private string _blobSha = string.Empty;
    private byte[] _pooledDest = null!;
    private InMemoryZeroAllocStore _memStore = null!;
    private NullCfExecutor _nullExec = null!;

    [GlobalSetup]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"hydrant-bench-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _cas = new ContentAddressedStore(_tempDir);

        byte[] data = new byte[16 * 1024 * 1024];
        new Random(42).NextBytes(data);
        _blobSha = _cas.PutBytes(data);
        _pooledDest = new byte[65_536];
        _memStore = new InMemoryZeroAllocStore(data);
        _nullExec = new NullCfExecutor();
    }

    [GlobalCleanup]
    public void Dispose()
    {
        if (!string.IsNullOrEmpty(_tempDir) && Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Benchmark]
    public bool RangeMath_AlignAndValidate()
    {
        ByteRange r = RangeMath.AlignRequiredRange(42_905, 6_622, 73_729);
        return RangeMath.IsValidTransferRange(r.Start, r.Length, 73_729);
    }

    [Benchmark]
    public long IntervalSet_CoalesceAndSubRangeCancel()
    {
        var set = new IntervalSet();
        for (int i = 0; i < 8; i++)
        {
            set.Add(new ByteRange(i * 12_288L, i * 12_288L + 16_384L));
        }
        set.Subtract(RangeMath.SnapCancelInward(20_000, 30_000, 262_144));
        return set.TotalLength;
    }

    [Benchmark]
    public async Task<int> Cas_LegacyAllocatingRead_64KB()
    {
        byte[] bytes = await _cas.ReadRangeAsync(_blobSha, 65_536, 65_536, CancellationToken.None);
        return bytes.Length;
    }

    [Benchmark]
    public async Task<int> Cas_PooledRandomAccessRead_64KB()
    {
        return await _cas.ReadRangeAsync(_blobSha, 65_536, _pooledDest.AsMemory(), CancellationToken.None);
    }

    [Benchmark]
    public async Task Coordinator_Hydrate16MiB_64KBChunks()
    {
        var trace = new HydrationTraceLog();
        await using var coordinator = new HydrationCoordinator(_memStore, _nullExec, trace, maxConcurrency: 4, maxChunkSize: 65_536);
        var ctx = new TransferContext(1, 1, 0, 0, _memStore.Length, "bench.bin", _blobSha, 1, 1);
        coordinator.EnqueueFetch(new HydrationRequest(ctx, 0, _memStore.Length, 0, _memStore.Length));
        await coordinator.WaitForIdleAsync();
    }

    private sealed class InMemoryZeroAllocStore(byte[] blob) : IBlobStore
    {
        public int Length => blob.Length;

        public ValueTask<byte[]> ReadRangeAsync(string sha256Hex, long offset, int length, CancellationToken cancellationToken)
            => ValueTask.FromResult(blob.AsSpan((int)offset, length).ToArray());

        public ValueTask<int> ReadRangeAsync(string sha256Hex, long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            int take = (int)Math.Min(destination.Length, blob.Length - offset);
            blob.AsSpan((int)offset, take).CopyTo(destination.Span);
            return ValueTask.FromResult(take);
        }
    }

    private sealed class NullCfExecutor : ICfExecutor
    {
        public int TransferData(TransferContext context, long offset, ReadOnlyMemory<byte> data) => CloudStatus.STATUS_SUCCESS;
        public int FailTransfer(TransferContext context, long offset, long length, int cloudStatus) => CloudStatus.STATUS_SUCCESS;
    }
}
