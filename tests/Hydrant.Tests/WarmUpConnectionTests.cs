using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class WarmUpConnectionTests
{
    [Fact]
    public async Task FirstReadDuringWarmUpWaitsForTheWarmConnectionInsteadOfOpeningItsOwn()
    {
        await using var server = await RangeServer.StartAsync(1024 * 1024);
        using var raw = new RawHttpRangeClient { ConnectDelayForTestsMs = 800 };
        var url = new Uri($"http://127.0.0.1:{server.Port}/bench.bin");

        raw.WarmUp(url);
        Thread.Sleep(400); // the read arrives halfway through the warm-up's connect

        byte[] dst = new byte[65_536];
        var sw = Stopwatch.StartNew();
        int got = raw.ReadRange(url, 512 * 1024, dst, null, maxRetries: 1, CancellationToken.None);
        sw.Stop();

        Assert.Equal(dst.Length, got);
        Assert.Equal(server.Payload.AsSpan(512 * 1024, dst.Length).ToArray(), dst);
        // A connect of its own would take the full 800 ms; waiting for the warm-up takes the rest of it.
        Assert.True(sw.ElapsedMilliseconds < 700, $"first read took {sw.ElapsedMilliseconds} ms");
        await server.WaitForConnectionsAsync(2);
        Assert.Equal(2, server.AcceptedConnections);
    }

    [Fact]
    public async Task FirstReadAfterWarmUpReusesTheWarmConnection()
    {
        await using var server = await RangeServer.StartAsync(1024 * 1024);
        using var raw = new RawHttpRangeClient();
        var url = new Uri($"http://127.0.0.1:{server.Port}/bench.bin");

        raw.WarmUp(url);
        await server.WaitForConnectionsAsync(2);
        await server.WaitForHeadAsync();
        Thread.Sleep(100);

        byte[] dst = new byte[65_536];
        Assert.Equal(dst.Length, raw.ReadRange(url, 0, dst, null, maxRetries: 1, CancellationToken.None));
        Assert.Equal(server.Payload.AsSpan(0, dst.Length).ToArray(), dst);
        Assert.Equal(dst.Length, raw.ReadRange(url, 300_000, dst, null, maxRetries: 1, CancellationToken.None));
        Assert.Equal(server.Payload.AsSpan(300_000, dst.Length).ToArray(), dst);

        Assert.Equal(2, server.AcceptedConnections);
    }

    [Fact]
    public async Task WarmUpTwiceConnectsOnce()
    {
        await using var server = await RangeServer.StartAsync(256 * 1024);
        using var raw = new RawHttpRangeClient();
        var url = new Uri($"http://127.0.0.1:{server.Port}/bench.bin");

        raw.WarmUp(url);
        raw.WarmUp(url);
        await server.WaitForConnectionsAsync(2);
        Thread.Sleep(200);

        Assert.Equal(2, server.AcceptedConnections);
    }

    /// <summary>Tiny keep-alive HTTP/1.1 server that answers HEAD and single-range GETs.</summary>
    private sealed class RangeServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly TaskCompletionSource _headSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task _acceptLoop = Task.CompletedTask;
        private int _accepted;

        private RangeServer(int size)
        {
            Payload = new byte[size];
            new Random(7).NextBytes(Payload);
            _listener = new TcpListener(IPAddress.Loopback, 0);
        }

        public byte[] Payload { get; }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int AcceptedConnections => Volatile.Read(ref _accepted);

        public static Task<RangeServer> StartAsync(int size)
        {
            var s = new RangeServer(size);
            s._listener.Start();
            s._acceptLoop = Task.Run(s.AcceptLoopAsync);
            return Task.FromResult(s);
        }

        public async Task WaitForConnectionsAsync(int count)
        {
            var sw = Stopwatch.StartNew();
            while (AcceptedConnections < count && sw.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(10);
            }
        }

        public Task WaitForHeadAsync() => _headSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { return; }
                Interlocked.Increment(ref _accepted);
                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    await using NetworkStream ns = client.GetStream();
                    byte[] buf = new byte[8192];
                    while (!_cts.IsCancellationRequested)
                    {
                        int n = await ns.ReadAsync(buf, _cts.Token);
                        if (n == 0) return;
                        string req = Encoding.ASCII.GetString(buf, 0, n);
                        if (req.StartsWith("HEAD ", StringComparison.Ordinal))
                        {
                            string head = $"HTTP/1.1 200 OK\r\nContent-Length: {Payload.Length}\r\nAccept-Ranges: bytes\r\nConnection: keep-alive\r\n\r\n";
                            await ns.WriteAsync(Encoding.ASCII.GetBytes(head), _cts.Token);
                            _headSeen.TrySetResult();
                            continue;
                        }
                        string? rangeLine = req.Split("\r\n").FirstOrDefault(l => l.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase));
                        if (rangeLine is null) return;
                        string[] parts = rangeLine["Range: bytes=".Length..].Split('-');
                        int s = int.Parse(parts[0]);
                        int e = Math.Min(Payload.Length - 1, int.Parse(parts[1]));
                        int len = e - s + 1;
                        string hdr = $"HTTP/1.1 206 Partial Content\r\nContent-Length: {len}\r\nContent-Range: bytes {s}-{e}/{Payload.Length}\r\nConnection: keep-alive\r\n\r\n";
                        await ns.WriteAsync(Encoding.ASCII.GetBytes(hdr), _cts.Token);
                        await ns.WriteAsync(Payload.AsMemory(s, len), _cts.Token);
                    }
                }
                catch
                {
                    // Client went away.
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _acceptLoop; } catch { }
            _cts.Dispose();
        }
    }
}
