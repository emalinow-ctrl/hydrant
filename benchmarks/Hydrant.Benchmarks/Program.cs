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

        if (args.Any(a => string.Equals(a, "--fastcdc", StringComparison.OrdinalIgnoreCase)))
        {
            await RunFastCdcBenchmarkAsync();
            return 0;
        }

        if (args.Any(a => string.Equals(a, "--wan-http", StringComparison.OrdinalIgnoreCase)))
        {
            string url = "https://storage.googleapis.com/gtv-videos-bucket/sample/BigBuckBunny.mp4";
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], "--url", StringComparison.OrdinalIgnoreCase))
                {
                    url = args[i + 1];
                }
            }
            await RunWanHttpBenchmarkAsync(new Uri(url, UriKind.Absolute));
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

    private static async Task RunFastCdcBenchmarkAsync()
    {
        const int sizeMb = 64;
        int totalBytes = sizeMb * 1024 * 1024;
        byte[] v1 = new byte[totalBytes];
        new Random(42).NextBytes(v1);

        // v2: 37 KB inserted at 128 KB (shifts every fixed block!) + 1 MB mutated at 32 MB
        byte[] insert = new byte[37_000];
        new Random(99).NextBytes(insert);
        byte[] v2 = new byte[v1.Length + insert.Length];
        v1.AsSpan(0, 131_072).CopyTo(v2);
        insert.CopyTo(v2.AsSpan(131_072));
        v1.AsSpan(131_072).CopyTo(v2.AsSpan(131_072 + insert.Length));
        new Random(777).NextBytes(v2.AsSpan(32 * 1024 * 1024, 1024 * 1024));

        // 1. Raw FastCDC chunking speed
        var chunks = new List<(int Offset, int Length)>(2048);
        FastCdcChunker.Chunk(v1.AsSpan(0, 4 * 1024 * 1024), chunks); // warmup
        chunks.Clear();
        long t0 = Stopwatch.GetTimestamp();
        FastCdcChunker.Chunk(v1, chunks);
        double cdcSec = Stopwatch.GetElapsedTime(t0).TotalSeconds;
        double cdcMbps = (v1.Length / (1024.0 * 1024.0)) / cdcSec;

        // 2. Cross-mount NVMe dedup benchmark
        string tempDir = Path.Combine(Path.GetTempPath(), $"hydrant-cdc-bench-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var upstream = new BenchMultiBlobStore(new Dictionary<string, byte[]> { ["ckpt_v1"] = v1, ["ckpt_v2"] = v2 });
            string sha1 = Convert.ToHexStringLower(SHA256.HashData(v1));
            string sha2 = Convert.ToHexStringLower(SHA256.HashData(v2));

            using (var c1 = new SparseNvmeCacheBlobStore(upstream, tempDir, maxBytes: 512L * 1024 * 1024, asyncWriteBehind: false, enableDedup: true))
            {
                byte[] buf = new byte[2 * 1024 * 1024];
                using var h1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                for (int off = 0; off < v1.Length; off += buf.Length)
                {
                    int want = Math.Min(buf.Length, v1.Length - off);
                    int got = await c1.ReadRangeAsync("ckpt_v1", off, buf.AsMemory(0, want), CancellationToken.None);
                    h1.AppendData(buf, 0, got);
                }
                if (!string.Equals(Convert.ToHexStringLower(h1.GetHashAndReset()), sha1, StringComparison.Ordinal))
                    throw new InvalidOperationException("v1 SHA mismatch");
            }

            long dedupSavedBytes;
            long dedupChunksReused;
            long uniquePackBytes;
            long tV2 = Stopwatch.GetTimestamp();
            using (var c2 = new SparseNvmeCacheBlobStore(upstream, tempDir, maxBytes: 512L * 1024 * 1024, asyncWriteBehind: false, enableDedup: true))
            {
                byte[] buf = new byte[2 * 1024 * 1024];
                using var h2 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                for (int off = 0; off < v2.Length; off += buf.Length)
                {
                    int want = Math.Min(buf.Length, v2.Length - off);
                    int got = await c2.ReadRangeAsync("ckpt_v2", off, buf.AsMemory(0, want), CancellationToken.None);
                    h2.AppendData(buf, 0, got);
                }
                if (!string.Equals(Convert.ToHexStringLower(h2.GetHashAndReset()), sha2, StringComparison.Ordinal))
                    throw new InvalidOperationException("v2 SHA mismatch");
                dedupSavedBytes = c2.DedupBytesSaved;
                dedupChunksReused = c2.DedupChunksReused;
                uniquePackBytes = c2.DedupUniqueBytes;
            }
            double v2Sec = Stopwatch.GetElapsedTime(tV2).TotalSeconds;

            // 3. Remount warm read speed of v2 from deduped NVMe pack
            long tWarm = Stopwatch.GetTimestamp();
            using var c3 = new SparseNvmeCacheBlobStore(upstream, tempDir, maxBytes: 512L * 1024 * 1024, asyncWriteBehind: false, enableDedup: true);
            byte[] warmBuf = new byte[1024 * 1024];
            using var hWarm = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (int off = 0; off < v2.Length; off += warmBuf.Length)
            {
                int want = Math.Min(warmBuf.Length, v2.Length - off);
                int got = await c3.ReadRangeAsync("ckpt_v2", off, warmBuf.AsMemory(0, want), CancellationToken.None);
                hWarm.AppendData(warmBuf, 0, got);
            }
            double warmSec = Stopwatch.GetElapsedTime(tWarm).TotalSeconds;
            bool ok = string.Equals(Convert.ToHexStringLower(hWarm.GetHashAndReset()), sha2, StringComparison.Ordinal);

            double reusePct = 100.0 * dedupSavedBytes / v2.Length;
            double warmMbps = (v2.Length / (1024.0 * 1024.0)) / warmSec;
            double combinedMb = (v1.Length + v2.Length) / (1024.0 * 1024.0);
            double packMb = uniquePackBytes / (1024.0 * 1024.0);

            Console.WriteLine($"FastCDC Chunker Speed:       {cdcMbps:F1} MB/s ({chunks.Count} chunks, avg {v1.Length / chunks.Count:N0} B)");
            Console.WriteLine($"Cross-Mount v2 Dedup Reuse:  {reusePct:F2}% ({dedupChunksReused} chunks / {dedupSavedBytes / (1024.0 * 1024.0):F2} MiB saved)");
            Console.WriteLine($"NVMe Pack Size (v1 + v2):    {packMb:F2} MiB vs {combinedMb:F2} MiB logical ({100.0 * packMb / combinedMb:F1}% of logical)");
            Console.WriteLine($"Remount Warm Read (v2):      {warmMbps:F1} MB/s (hits={c3.Hits}, misses={c3.Misses}, AllBytesOK={ok})");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class BenchMultiBlobStore(Dictionary<string, byte[]> blobs) : IBlobStore
    {
        public ValueTask<byte[]> ReadRangeAsync(string sha256Hex, long offset, int length, CancellationToken cancellationToken)
        {
            byte[] buf = new byte[length];
            int n = ReadRangeAsync(sha256Hex, offset, buf.AsMemory(), cancellationToken).Result;
            if (n != buf.Length) Array.Resize(ref buf, n);
            return ValueTask.FromResult(buf);
        }

        public ValueTask<int> ReadRangeAsync(string sha256Hex, long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            byte[] src = blobs[sha256Hex];
            if (offset >= src.Length) return ValueTask.FromResult(0);
            int n = (int)Math.Min(destination.Length, src.Length - offset);
            src.AsSpan((int)offset, n).CopyTo(destination.Span);
            return ValueTask.FromResult(n);
        }
    }

    private static async Task RunWanHttpBenchmarkAsync(Uri url)
    {
        Console.WriteLine($"WAN HTTP Benchmark Target: {url}");
        Console.WriteLine($"QUIC/MsQuic Supported: {System.Net.Quic.QuicConnection.IsSupported}");
        Console.WriteLine();
        Console.WriteLine("| Mode | Negotiated | Cold 64KB (ms) | 16x Parallel Cold Seeks (ms) | 16x256KB Seq (MB/s) | AllBytesOK |");
        Console.WriteLine("|---|---|---:|---:|---:|---|");

        var modes = new[]
        {
            HttpClientMode.Raw,
            HttpClientMode.Sockets,
            HttpClientMode.Http2,
            HttpClientMode.Http3,
            HttpClientMode.Http3Exact,
        };

        // Pre-probe size once so all modes use identical offsets and don't include probe in cold timing.
        long fileSize;
        string entryId;
        using (var probeStore = await HttpRangeBlobStore.FromSingleUrlAsync(url, clientMode: HttpClientMode.Http2))
        {
            fileSize = probeStore.Manifest.Files[0].Size;
            entryId = probeStore.Manifest.Files[0].Sha256Hex;
        }

        const int seekLen = 65_536;
        const int seekCount = 16;
        var rng = new Random(42);
        long[] seekOffsets = new long[seekCount];
        long maxSlot = Math.Max(1, (fileSize - seekLen) / 4096);
        for (int i = 0; i < seekCount; i++)
        {
            seekOffsets[i] = (rng.NextInt64(maxSlot)) * 4096;
        }
        long coldOffset = ((fileSize / 2) / 4096) * 4096;
        const int seqChunks = 16;
        const int seqChunkSize = 262_144;
        long seqStart = ((fileSize / 4) / 4096) * 4096;

        string? referenceSha = null;
        var entry = new RemoteHttpResolvedEntry(entryId, "bench.bin", url, fileSize, StrongETag: null);

        foreach (HttpClientMode mode in modes)
        {
            try
            {
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                // 1. Cold 64 KB first read (fresh client, cold TLS/QUIC)
                double coldMs;
                using (var coldStore = HttpRangeBlobStore.FromResolved([entry], bearerToken: null, clientMode: mode))
                {
                    byte[] coldBuf = new byte[seekLen];
                    long t0 = Stopwatch.GetTimestamp();
                    int got = await coldStore.ReadRangeAsync(entry.IdHex, coldOffset, coldBuf, CancellationToken.None);
                    coldMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    sha.AppendData(coldBuf, 0, got);
                }

                // 2. 16x concurrent cold seeks (fresh client — tests multiplexing vs N TLS handshakes)
                double parallelColdMs;
                string negotiated;
                using (var parStore = HttpRangeBlobStore.FromResolved([entry], bearerToken: null, clientMode: mode))
                {
                    byte[][] bufs = Enumerable.Range(0, seekCount).Select(_ => new byte[seekLen]).ToArray();
                    long t0 = Stopwatch.GetTimestamp();
                    Task<int>[] tasks = new Task<int>[seekCount];
                    for (int i = 0; i < seekCount; i++)
                    {
                        int idx = i;
                        tasks[idx] = Task.Run(() => parStore.ReadRangeAsync(entry.IdHex, seekOffsets[idx], bufs[idx], CancellationToken.None).AsTask());
                    }
                    int[] counts = await Task.WhenAll(tasks);
                    parallelColdMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    for (int i = 0; i < seekCount; i++)
                    {
                        sha.AppendData(bufs[i], 0, counts[i]);
                    }

                    // 3. 16x 256 KB sequential reads (4 MiB) on warm connection
                    byte[] seqBuf = new byte[seqChunkSize];
                    long totalSeq = 0;
                    long tSeq = Stopwatch.GetTimestamp();
                    for (int c = 0; c < seqChunks; c++)
                    {
                        int n = await parStore.ReadRangeAsync(entry.IdHex, seqStart + (long)c * seqChunkSize, seqBuf, CancellationToken.None);
                        sha.AppendData(seqBuf, 0, n);
                        totalSeq += n;
                    }
                    double seqSec = Stopwatch.GetElapsedTime(tSeq).TotalSeconds;
                    double seqMbps = (totalSeq / (1024.0 * 1024.0)) / Math.Max(0.0001, seqSec);
                    negotiated = parStore.LastNegotiatedVersion is { } v ? $"HTTP/{v.Major}.{v.Minor}" : "n/a";

                    string hashHex = Convert.ToHexStringLower(sha.GetHashAndReset());
                    referenceSha ??= hashHex;
                    bool ok = string.Equals(hashHex, referenceSha, StringComparison.Ordinal);

                    Console.WriteLine($"| `{mode}` | {negotiated} | {coldMs:F1} | {parallelColdMs:F1} | {seqMbps:F1} | {ok} |");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"| `{mode}` | ERR | — | — | — | False ({ex.Message.Split('\n')[0]}) |");
            }
        }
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
