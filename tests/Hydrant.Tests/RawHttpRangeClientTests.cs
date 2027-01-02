using System.Net;
using System.Net.Sockets;
using System.Text;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class RawHttpRangeClientTests
{
    [Fact]
    public async Task RawHttpRangeClient_ReusesKeepAliveSocketAndSlicesByteExactRanges()
    {
        byte[] payload = new byte[262_144];
        new Random(42).NextBytes(payload);

        int acceptedConnections = 0;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource();
        Task serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(cts.Token); }
                catch { break; }

                Interlocked.Increment(ref acceptedConnections);
                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (NetworkStream ns = client.GetStream())
                    {
                        byte[] buf = new byte[4096];
                        while (!cts.IsCancellationRequested)
                        {
                            int n = await ns.ReadAsync(buf, cts.Token);
                            if (n == 0) break;
                            string req = Encoding.ASCII.GetString(buf, 0, n);
                            string? rangeLine = req.Split("\r\n").FirstOrDefault(l => l.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase));
                            if (rangeLine is null) break;
                            string[] parts = rangeLine["Range: bytes=".Length..].Split('-');
                            int s = int.Parse(parts[0]);
                            int e = Math.Min(payload.Length - 1, int.Parse(parts[1]));
                            int len = e - s + 1;
                            string hdr = $"HTTP/1.1 206 Partial Content\r\nContent-Length: {len}\r\nContent-Range: bytes {s}-{e}/{payload.Length}\r\nETag: \"v1\"\r\nConnection: keep-alive\r\n\r\n";
                            await ns.WriteAsync(Encoding.ASCII.GetBytes(hdr), cts.Token);
                            await ns.WriteAsync(payload.AsMemory(s, len), cts.Token);
                        }
                    }
                });
            }
        });

        try
        {
            using var raw = new RawHttpRangeClient();
            var url = new Uri($"http://127.0.0.1:{port}/bench.bin");
            byte[] dst = new byte[65_536];

            for (int i = 0; i < 4; i++)
            {
                int off = i * 65_536;
                int got = raw.ReadRange(url, off, dst, "\"v1\"", maxRetries: 1, CancellationToken.None);
                Assert.Equal(65_536, got);
                Assert.Equal(payload.AsSpan(off, 65_536).ToArray(), dst);
            }

            // All 4 sequential requests must reuse 1 keep-alive TCP connection!
            Assert.Equal(1, Volatile.Read(ref acceptedConnections));

            // ETag mismatch must throw STATUS_CLOUD_FILE_NOT_IN_SYNC
            var ex = Assert.Throws<CloudStoreException>(() => raw.ReadRange(url, 0, dst, "\"wrong-etag\"", maxRetries: 0, CancellationToken.None));
            Assert.Equal(CloudStatus.STATUS_CLOUD_FILE_NOT_IN_SYNC, ex.CloudStatusCode);
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task RawHttpRangeClient_SequentialReadAheadStreamsByteExactAndHandlesSeekAway()
    {
        const int chunkSize = 256 * 1024;
        const int totalChunks = 10;
        byte[] payload = new byte[chunkSize * totalChunks];
        new Random(123).NextBytes(payload);

        int totalRequests = 0;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource();
        Task serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(cts.Token); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (NetworkStream ns = client.GetStream())
                    {
                        byte[] buf = new byte[4096];
                        while (!cts.IsCancellationRequested)
                        {
                            int n;
                            try { n = await ns.ReadAsync(buf, cts.Token); }
                            catch { break; }
                            if (n == 0) break;
                            Interlocked.Increment(ref totalRequests);
                            string req = Encoding.ASCII.GetString(buf, 0, n);
                            string? rangeLine = req.Split("\r\n").FirstOrDefault(l => l.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase));
                            if (rangeLine is null) break;
                            string[] parts = rangeLine["Range: bytes=".Length..].Split('-');
                            int s = int.Parse(parts[0]);
                            bool isOpen = string.IsNullOrEmpty(parts[1]);
                            int e = isOpen ? payload.Length - 1 : Math.Min(payload.Length - 1, int.Parse(parts[1]));
                            int len = e - s + 1;
                            string hdr = $"HTTP/1.1 206 Partial Content\r\nContent-Length: {len}\r\nContent-Range: bytes {s}-{e}/{payload.Length}\r\nETag: \"v1\"\r\nConnection: keep-alive\r\n\r\n";
                            try
                            {
                                await ns.WriteAsync(Encoding.ASCII.GetBytes(hdr), cts.Token);
                                await ns.WriteAsync(payload.AsMemory(s, len), cts.Token);
                            }
                            catch { break; }
                        }
                    }
                });
            }
        });

        try
        {
            using var raw = new RawHttpRangeClient();
            var url = new Uri($"http://127.0.0.1:{port}/seq.bin");
            byte[] dst = new byte[chunkSize];

            for (int i = 0; i < totalChunks; i++)
            {
                int off = i * chunkSize;
                int got = raw.ReadRange(url, off, dst, "\"v1\"", maxRetries: 1, CancellationToken.None);
                Assert.Equal(chunkSize, got);
                Assert.Equal(payload.AsSpan(off, chunkSize).ToArray(), dst);
            }

            // Parallel 2 MiB read-ahead must serve chunks 2..9 with fewer requests than 1-per-chunk
            Assert.True(Volatile.Read(ref totalRequests) < totalChunks, $"Expected < {totalChunks} HTTP requests, got {totalRequests}");

            // Seek away to offset 0 must seamlessly tear down prefetcher and return exact bytes
            int back = raw.ReadRange(url, 0, dst, "\"v1\"", maxRetries: 1, CancellationToken.None);
            Assert.Equal(chunkSize, back);
            Assert.Equal(payload.AsSpan(0, chunkSize).ToArray(), dst);
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task RawHttpRangeClient_LargeSequentialReadsHandOffFromStreamingConnToParallelReadAhead()
    {
        // 1 MiB sequential blocks (compare.ps1's sequential pattern) must not stay on one
        // single-socket streaming GET: after the first block the parallel read-ahead has to take
        // over, which shows up as more than one range request in flight at the same time.
        const int blockSize = 1024 * 1024;
        const int totalBlocks = 24;
        byte[] payload = new byte[blockSize * totalBlocks];
        new Random(7).NextBytes(payload);

        int inFlight = 0;
        int peakInFlight = 0;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource();
        Task serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(cts.Token); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (NetworkStream ns = client.GetStream())
                    {
                        byte[] buf = new byte[4096];
                        while (!cts.IsCancellationRequested)
                        {
                            int n;
                            try { n = await ns.ReadAsync(buf, cts.Token); }
                            catch { break; }
                            if (n == 0) break;
                            string req = Encoding.ASCII.GetString(buf, 0, n);
                            string? rangeLine = req.Split("\r\n").FirstOrDefault(l => l.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase));
                            if (rangeLine is null) break;
                            string[] parts = rangeLine["Range: bytes=".Length..].Split('-');
                            int s = int.Parse(parts[0]);
                            int e = string.IsNullOrEmpty(parts[1]) ? payload.Length - 1 : Math.Min(payload.Length - 1, int.Parse(parts[1]));
                            int len = e - s + 1;

                            int now = Interlocked.Increment(ref inFlight);
                            int seen;
                            while (now > (seen = Volatile.Read(ref peakInFlight)) &&
                                   Interlocked.CompareExchange(ref peakInFlight, now, seen) != seen)
                            {
                            }
                            try
                            {
                                // Small fixed service time so overlapping requests are observable on any runner.
                                await Task.Delay(5, cts.Token);
                                string hdr = $"HTTP/1.1 206 Partial Content\r\nContent-Length: {len}\r\nContent-Range: bytes {s}-{e}/{payload.Length}\r\nETag: \"v1\"\r\nConnection: keep-alive\r\n\r\n";
                                await ns.WriteAsync(Encoding.ASCII.GetBytes(hdr), cts.Token);
                                await ns.WriteAsync(payload.AsMemory(s, len), cts.Token);
                            }
                            catch { break; }
                            finally { Interlocked.Decrement(ref inFlight); }
                        }
                    }
                });
            }
        });

        try
        {
            using var raw = new RawHttpRangeClient();
            var url = new Uri($"http://127.0.0.1:{port}/sequential.bin");
            byte[] dst = new byte[blockSize];

            for (int i = 0; i < totalBlocks; i++)
            {
                int off = i * blockSize;
                int got = raw.ReadRange(url, off, dst, "\"v1\"", maxRetries: 1, CancellationToken.None);
                Assert.Equal(blockSize, got);
                Assert.True(payload.AsSpan(off, blockSize).SequenceEqual(dst), $"Block {i} bytes differ.");
            }

            Assert.True(Volatile.Read(ref peakInFlight) >= 2,
                $"Expected the parallel read-ahead to have more than one range request in flight, peak was {peakInFlight}.");
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task SequentialReadsAreServedWhileTheReadAheadIsStillDownloading()
    {
        // On a link the read-ahead requests have to share, a whole slot takes seconds. The server
        // holds back everything past the first 1 MiB of each read-ahead response until the client
        // has read that much.
        const int block = 1024 * 1024;
        byte[] payload = new byte[24 * block];
        new Random(11).NextBytes(payload);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var cts = new CancellationTokenSource();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task server = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(cts.Token); }
                catch { break; }
                _ = ServeAsync(client);
            }
        });

        async Task ServeAsync(TcpClient client)
        {
            try
            {
                using (client)
                {
                    NetworkStream ns = client.GetStream();
                    byte[] buf = new byte[4096];
                    int n;
                    while ((n = await ns.ReadAsync(buf, cts.Token)) > 0)
                    {
                        string range = Encoding.ASCII.GetString(buf, 0, n).Split("\r\n").First(l => l.StartsWith("Range: bytes=", StringComparison.Ordinal));
                        string[] parts = range["Range: bytes=".Length..].Split('-');
                        int start = int.Parse(parts[0]);
                        int len = Math.Min(payload.Length - 1, int.Parse(parts[1])) - start + 1;
                        await ns.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 206 Partial Content\r\nContent-Length: {len}\r\n\r\n"), cts.Token);
                        int first = Math.Min(len, block);
                        await ns.WriteAsync(payload.AsMemory(start, first), cts.Token);
                        if (len > first)
                        {
                            await release.Task.WaitAsync(cts.Token);
                            await ns.WriteAsync(payload.AsMemory(start + first, len - first), cts.Token);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException)
            {
            }
        }

        try
        {
            using var raw = new RawHttpRangeClient();
            var url = new Uri($"http://127.0.0.1:{port}/shared-link.bin");
            void ReadBlock(int i)
            {
                byte[] dst = new byte[block];
                Assert.Equal(block, raw.ReadRange(url, (long)i * block, dst, null, maxRetries: 1, CancellationToken.None));
                Assert.True(payload.AsSpan(i * block, block).SequenceEqual(dst), $"Block {i} bytes differ.");
            }

            await Task.Run(() => { ReadBlock(0); ReadBlock(1); }).WaitAsync(TimeSpan.FromSeconds(10));
            release.SetResult();
            await Task.Run(() => { for (int i = 2; i < 24; i++) ReadBlock(i); }).WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            await server;
        }
    }

    [Fact]
    public async Task FollowsAndCaches302RedirectAndStripsBearerOnCrossOrigin()
    {
        byte[] payload = new byte[128 * 1024];
        new Random(302).NextBytes(payload);

        using var originListener = new TcpListener(IPAddress.Loopback, 0);
        using var cdnListener = new TcpListener(IPAddress.Loopback, 0);
        originListener.Start();
        cdnListener.Start();
        int originPort = ((IPEndPoint)originListener.LocalEndpoint).Port;
        int cdnPort = ((IPEndPoint)cdnListener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource();
        int originHits = 0;
        bool cdnSawAuthHeader = false;

        Task originTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await originListener.AcceptTcpClientAsync(cts.Token); } catch { break; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var s = client.GetStream())
                    {
                        byte[] buf = new byte[4096];
                        int n = await s.ReadAsync(buf, cts.Token);
                        if (n <= 0) return;
                        Interlocked.Increment(ref originHits);
                        string resp = $"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{cdnPort}/cdn/model.bin\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                        await s.WriteAsync(Encoding.ASCII.GetBytes(resp), cts.Token);
                    }
                });
            }
        });

        Task cdnTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await cdnListener.AcceptTcpClientAsync(cts.Token); } catch { break; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var s = client.GetStream())
                    {
                        byte[] buf = new byte[4096];
                        while (!cts.IsCancellationRequested)
                        {
                            int n = await s.ReadAsync(buf, cts.Token);
                            if (n <= 0) break;
                            string reqText = Encoding.ASCII.GetString(buf, 0, n);
                            if (reqText.Contains("Authorization:", StringComparison.OrdinalIgnoreCase))
                            {
                                cdnSawAuthHeader = true;
                            }
                            string rangeLine = reqText.Split("\r\n").First(l => l.StartsWith("Range:", StringComparison.OrdinalIgnoreCase));
                            string[] parts = rangeLine.Split('=')[1].Split('-');
                            int start = int.Parse(parts[0]);
                            int end = Math.Min(payload.Length - 1, int.Parse(parts[1]));
                            int len = end - start + 1;
                            string hdr = $"HTTP/1.1 206 Partial Content\r\nContent-Length: {len}\r\nContent-Range: bytes {start}-{end}/{payload.Length}\r\nConnection: keep-alive\r\n\r\n";
                            await s.WriteAsync(Encoding.ASCII.GetBytes(hdr), cts.Token);
                            await s.WriteAsync(payload.AsMemory(start, len), cts.Token);
                        }
                    }
                });
            }
        });

        try
        {
            using var raw = new RawHttpRangeClient(bearerToken: "secret-origin-token");
            var originUrl = new Uri($"http://127.0.0.1:{originPort}/resolve/main/model.bin");

            byte[] b1 = new byte[32_768];
            int r1 = raw.ReadRange(originUrl, 0, b1, null, maxRetries: 1, CancellationToken.None);
            Assert.Equal(32_768, r1);
            Assert.Equal(payload[..32_768], b1);

            byte[] b2 = new byte[32_768];
            int r2 = raw.ReadRange(originUrl, 32_768, b2, null, maxRetries: 1, CancellationToken.None);
            Assert.Equal(32_768, r2);
            Assert.Equal(payload[32_768..65_536], b2);

            // Second read used the cached redirect target without hitting origin again!
            Assert.Equal(1, Volatile.Read(ref originHits));
            // Cross-origin redirect must NOT leak the origin Bearer token to the CDN!
            Assert.False(cdnSawAuthHeader);
        }
        finally
        {
            cts.Cancel();
            originListener.Stop();
            cdnListener.Stop();
            try { await Task.WhenAll(originTask, cdnTask); } catch { }
        }
    }

    private const int Kb64 = 64 * 1024;

    [Fact]
    public async Task IsolatedRandomReadsRequestLittleMoreThanTheyNeedAndShareOneConnection()
    {
        await using var server = new RecordingRangeServer(8 * 1024 * 1024);
        using var raw = new RawHttpRangeClient();
        long[] offsets = [5_242_880, 1_048_576, 7_340_032, 3_145_728, 524_288, 6_291_456, 2_097_152, 4_194_304];

        foreach (long offset in offsets)
        {
            server.AssertRead(raw, offset, Kb64);
        }

        Assert.Equal(1, server.Connections);
        Assert.Equal(offsets, server.Ranges.Select(r => r.Start));
        Assert.All(server.Ranges, r => Assert.Equal(Kb64 + RawHttpRangeClient.TailBytes, r.Length));
    }

    [Fact]
    public async Task SmallReadsRightAfterARandomReadAreServedWithoutAnotherRequest()
    {
        await using var server = new RecordingRangeServer(8 * 1024 * 1024);
        using var raw = new RawHttpRangeClient();

        foreach (long offset in new long[] { 4_194_304, 1_048_576 })
        {
            server.AssertRead(raw, offset, Kb64);
            for (int i = 0; i < RawHttpRangeClient.TailBytes / 4096; i++)
            {
                server.AssertRead(raw, offset + Kb64 + i * 4096, 4096);
            }
        }

        Assert.Equal(2, server.Ranges.Length);
        Assert.Equal(1, server.Connections);
    }

    [Fact]
    public async Task LargeRandomReadsRequestExactlyTheirRangeOnOneConnection()
    {
        const int size = 1024 * 1024;
        await using var server = new RecordingRangeServer(16 * size);
        using var raw = new RawHttpRangeClient();
        long[] offsets = [9 * size, 3 * size, 13 * size, 6 * size];

        foreach (long offset in offsets)
        {
            server.AssertRead(raw, offset, size);
        }

        Assert.Equal(1, server.Connections);
        Assert.Equal(offsets.Select(o => (o, (long)size)), server.Ranges);
    }

    [Fact]
    public async Task ReadAtOffsetZeroDoesNotOpenTheStreamingWindow()
    {
        await using var server = new RecordingRangeServer(8 * 1024 * 1024);
        using var raw = new RawHttpRangeClient();

        server.AssertRead(raw, 0, Kb64);
        server.AssertRead(raw, 4_194_304, Kb64);

        Assert.Equal((0L, (long)Kb64 + RawHttpRangeClient.HeadTailBytes), server.Ranges[0]);
        Assert.Equal(2, server.Ranges.Length);
        Assert.Equal(1, server.Connections);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1024 * 1024)]
    public async Task SequentialReadsStillOpenTheStreamingWindow(long start)
    {
        await using var server = new RecordingRangeServer(8 * 1024 * 1024);
        using var raw = new RawHttpRangeClient();

        for (int i = 0; i < 64; i++)
        {
            server.AssertRead(raw, start + (long)i * Kb64, Kb64);
        }

        // One bounded request, then a single stream to the end of the file for everything else.
        Assert.Equal(2, server.Ranges.Length);
        Assert.Equal(server.Payload.Length, server.Ranges[1].Start + server.Ranges[1].Length);
        Assert.Equal(1, server.Connections);
    }

    [Fact]
    public async Task InterleavedSequentialReadersEachGetTheirOwnStream()
    {
        await using var server = new RecordingRangeServer(16 * 1024 * 1024);
        using var raw = new RawHttpRangeClient();
        const int readers = 4;
        const long stripe = 4 * 1024 * 1024;

        for (int i = 0; i < 32; i++)
        {
            for (int reader = 0; reader < readers; reader++)
            {
                server.AssertRead(raw, reader * stripe + (long)i * Kb64, Kb64);
            }
        }

        // At most a few bounded requests plus one stream per reader, never one request per read.
        Assert.True(server.Ranges.Length <= readers * 4, $"{server.Ranges.Length} requests for {readers * 32} reads");
    }

    [Fact]
    public async Task DistantSequentialReaderKeepsOneStreamWhenTheLinkIsTheLimit()
    {
        const int block = 1024 * 1024;
        await using var server = new RecordingRangeServer(64 * block, delayMs: 40, bytesPerMs: 20 * 1024);
        using var raw = new RawHttpRangeClient();
        server.AssertRead(raw, 40 * block, Kb64); // measures the round trip

        for (int i = 0; i < 8; i++)
        {
            server.AssertRead(raw, i * block, block);
        }

        Assert.Equal([(40L * block, 2L * Kb64), (0L, 64L * block)], server.Ranges);
        Assert.Equal([1, 2], server.ConnectionOfRange); // a used connection would stream slower
    }

    [Fact]
    public async Task DistantRunOfSmallReadsAsksForMoreOnlyAsItGrows()
    {
        const int mb = 1024 * 1024;
        await using var server = new RecordingRangeServer(64 * mb, delayMs: 20);
        using var raw = new RawHttpRangeClient();
        server.AssertRead(raw, 8 * mb, Kb64);

        for (int at = Kb64; at < 4 * mb; at += 4096)
        {
            server.AssertRead(raw, 8 * mb + at, 4096);
        }

        // 128 KB read so far asks for at most 1 MiB, not for a 64 MiB stream nobody may want.
        Assert.All(server.Ranges, r => Assert.True(r.Length <= 8 * Math.Max(r.Start - 8 * mb, Kb64), $"{r} is too far ahead."));
        Assert.InRange(server.Ranges.Length, 3, 6);
    }

    [Fact]
    public async Task DistantLargeReadReusesTheConnectionUsedLast()
    {
        const int block = 1024 * 1024;
        await using var server = new RecordingRangeServer(64 * block, delayMs: 40);
        using var raw = new RawHttpRangeClient();
        await Task.WhenAll(
            Task.Run(() => server.AssertRead(raw, 20 * block, Kb64)),
            Task.Run(() => server.AssertRead(raw, 30 * block, Kb64)));

        for (int i = 0; i < 4; i++)
        {
            server.AssertRead(raw, (40 + 4 * i) * block, block);
        }

        // An idle connection has to ramp up again, so the reads must not take turns on the two.
        Assert.Equal(2, server.Connections);
        Assert.Single(server.ConnectionOfRange.Skip(2).Distinct());
    }

    [Fact]
    public async Task DistantSequentialReaderGetsTheReadAheadWhenTheReceiveWindowIsTheLimit()
    {
        const int block = 1024 * 1024;
        await using var server = new RecordingRangeServer(64 * block, delayMs: 40, bytesPerMs: 110 * 1024); // about one window per round trip
        using var raw = new RawHttpRangeClient();
        server.AssertRead(raw, 40 * block, Kb64); // measures the round trip

        for (int i = 0; i < 32; i++)
        {
            server.AssertRead(raw, i * block, block);
        }

        Assert.True(server.Ranges.Length > 4, $"{server.Ranges.Length} requests: the read-ahead never started.");
    }

    [Fact]
    public async Task DistantParallelReaderOpensItsStreamOnItsFirstRead()
    {
        const int block = 1024 * 1024;
        await using var server = new RecordingRangeServer(64 * block, delayMs: 40);
        using var raw = new RawHttpRangeClient();
        server.AssertRead(raw, 60 * block, Kb64); // measures the round trip

        // Another reader's read of the same file is still in flight when this reader starts.
        Task other = Task.Run(() => server.AssertRead(raw, 8 * block, block));
        await Task.Delay(10);
        for (int i = 0; i < 4; i++)
        {
            server.AssertRead(raw, (32 + i) * block, block);
        }
        await other;

        // The first read asked for the whole stripe, so the next three needed no request.
        (long Start, long Length)[] mine = server.Ranges.Where(r => r.Start >= 32L * block && r.Start < 60L * block).ToArray();
        Assert.Single(mine);
        Assert.Equal(4L * block, mine[0].Length);
    }

    [Fact]
    public async Task DistantLoneLargeReadStillAsksForLittleMore()
    {
        const int block = 1024 * 1024;
        await using var server = new RecordingRangeServer(64 * block, delayMs: 40);
        using var raw = new RawHttpRangeClient();
        server.AssertRead(raw, 60 * block, Kb64);

        server.AssertRead(raw, 32 * block, block);

        // With no other read in flight, a large read elsewhere is treated as a scrub.
        Assert.Equal((32L * block, (long)block + Kb64), server.Ranges[^1]);
    }

    [Fact]
    public async Task OverlappingRequestsOfOneReaderShareItsStream()
    {
        // Windows asks for the next range before the previous one is answered.
        const int block = 1024 * 1024;
        await using var server = new RecordingRangeServer(64 * block, delayMs: 40, bytesPerMs: 20 * 1024);
        using var raw = new RawHttpRangeClient();
        server.AssertRead(raw, 40 * block, Kb64);

        server.AssertRead(raw, 0, block);
        Task previous = Task.CompletedTask;
        for (int i = 1; i < 8; i++)
        {
            int at = i * block;
            Task next = Task.Run(() => server.AssertRead(raw, at, block));
            await Task.Delay(10);
            await previous;
            previous = next;
        }
        await previous;

        Assert.Equal(2, server.Ranges.Length);
    }

    /// <summary>Keep-alive server that records each connection and each requested range (clamped to the file).</summary>
    private sealed class RecordingRangeServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly List<(long Start, long Length)> _ranges = [];
        private readonly List<int> _connectionOfRange = [];
        private readonly Task _acceptLoop;
        private readonly Uri _url;
        private readonly int _delayMs;
        private readonly int _bytesPerMs;
        private int _connections;

        public RecordingRangeServer(int size, int delayMs = 0, int bytesPerMs = 0)
        {
            _delayMs = delayMs;
            _bytesPerMs = bytesPerMs;
            Payload = new byte[size];
            new Random(11).NextBytes(Payload);
            _listener.Start();
            _url = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/file.bin");
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public byte[] Payload { get; }

        public int Connections => Volatile.Read(ref _connections);

        public (long Start, long Length)[] Ranges
        {
            get { lock (_ranges) { return [.. _ranges]; } }
        }

        /// <summary>Which connection carried each range, numbered from 1.</summary>
        public int[] ConnectionOfRange
        {
            get { lock (_ranges) { return [.. _connectionOfRange]; } }
        }

        public void AssertRead(RawHttpRangeClient raw, long offset, int length)
        {
            byte[] dst = new byte[length];
            Assert.Equal(length, raw.ReadRange(_url, offset, dst, "\"v1\"", maxRetries: 0, CancellationToken.None));
            Assert.True(Payload.AsSpan((int)offset, length).SequenceEqual(dst), $"Bytes at {offset} differ.");
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { return; }
                int id = Interlocked.Increment(ref _connections);
                _ = Task.Run(() => ServeAsync(client, id));
            }
        }

        private async Task ServeAsync(TcpClient client, int id)
        {
            using (client)
            {
                try
                {
                    await using NetworkStream ns = client.GetStream();
                    byte[] buf = new byte[4096];
                    while (true)
                    {
                        int n = await ns.ReadAsync(buf, _cts.Token);
                        if (n == 0) return;
                        string range = Encoding.ASCII.GetString(buf, 0, n).Split("\r\n").First(l => l.StartsWith("Range: bytes=", StringComparison.Ordinal));
                        string[] parts = range["Range: bytes=".Length..].Split('-');
                        int start = int.Parse(parts[0]);
                        int end = (int)Math.Min(Payload.Length - 1, long.Parse(parts[1]));
                        int length = end - start + 1;
                        lock (_ranges) { _ranges.Add((start, length)); _connectionOfRange.Add(id); }
                        if (_delayMs > 0) await Task.Delay(_delayMs, _cts.Token);
                        string hdr = $"HTTP/1.1 206 Partial Content\r\nContent-Length: {length}\r\nContent-Range: bytes {start}-{end}/{Payload.Length}\r\nETag: \"v1\"\r\n\r\n";
                        await ns.WriteAsync(Encoding.ASCII.GetBytes(hdr), _cts.Token);
                        int chunk = _bytesPerMs > 0 ? _bytesPerMs * 16 : length;
                        for (int sent = 0; sent < length; sent += chunk)
                        {
                            if (_bytesPerMs > 0) await Task.Delay(16, _cts.Token);
                            await ns.WriteAsync(Payload.AsMemory(start + sent, Math.Min(chunk, length - sent)), _cts.Token);
                        }
                    }
                }
                catch
                {
                    // Client closed the connection.
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            await _acceptLoop;
            _cts.Dispose();
        }
    }
}
