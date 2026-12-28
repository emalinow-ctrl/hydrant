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
}
