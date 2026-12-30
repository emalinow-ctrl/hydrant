using System.Net;
using System.Net.Sockets;
using System.Text;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

/// <summary>
/// Every <see cref="IHttpTransport"/> must behave the same behind <see cref="HttpRangeBlobStore"/>:
/// byte-exact ranges, short reads only at end of file, and NOT_IN_SYNC when the ETag changes.
/// </summary>
public sealed class HttpTransportContractTests
{
    private const string ETag = "\"v1\"";

    [Theory]
    [InlineData("raw")]
    [InlineData("sockets")]
    public async Task Transport_ReadsByteExactRangesThroughStore(string kind)
    {
        byte[] payload = new byte[300_000];
        new Random(7).NextBytes(payload);
        await using var server = RangeServer.Start(payload);

        IHttpTransport transport = Create(kind);
        var entry = new RemoteHttpResolvedEntry("a1", "file.bin", server.Url, payload.Length, ETag);
        using var store = HttpRangeBlobStore.FromTransport(transport, [entry]);

        Assert.Equal(transport.Mode, store.ClientMode);

        byte[] dst = new byte[65_536];
        foreach (int off in new[] { 0, 65_536, 131_072, 4_096 })
        {
            int got = await ((IBlobStore)store).ReadRangeAsync("a1", off, dst.AsMemory(), CancellationToken.None);
            Assert.Equal(dst.Length, got);
            Assert.Equal(payload.AsSpan(off, dst.Length).ToArray(), dst);
        }

        Assert.Equal(HttpVersion.Version11, store.LastNegotiatedVersion);

        // Short read only at end of file.
        int tailOffset = payload.Length - 1_000;
        int tail = await ((IBlobStore)store).ReadRangeAsync("a1", tailOffset, dst.AsMemory(), CancellationToken.None);
        Assert.Equal(1_000, tail);
        Assert.Equal(payload.AsSpan(tailOffset).ToArray(), dst.AsSpan(0, 1_000).ToArray());

        // Past end of file reads nothing.
        int past = await ((IBlobStore)store).ReadRangeAsync("a1", payload.Length, dst.AsMemory(), CancellationToken.None);
        Assert.Equal(0, past);
    }

    [Theory]
    [InlineData("raw")]
    [InlineData("sockets")]
    public async Task Transport_ReportsNotInSyncWhenETagChanges(string kind)
    {
        byte[] payload = new byte[70_000];
        new Random(8).NextBytes(payload);
        await using var server = RangeServer.Start(payload);

        IHttpTransport transport = Create(kind, maxRetries: 0);
        var entry = new RemoteHttpResolvedEntry("b2", "file.bin", server.Url, payload.Length, "\"stale\"");
        using var store = HttpRangeBlobStore.FromTransport(transport, [entry]);

        byte[] dst = new byte[4_096];
        var ex = await Assert.ThrowsAsync<CloudStoreException>(
            async () => await ((IBlobStore)store).ReadRangeAsync("b2", 0, dst.AsMemory(), CancellationToken.None));
        Assert.Equal(CloudStatus.STATUS_CLOUD_FILE_NOT_IN_SYNC, ex.CloudStatusCode);
    }

    [Theory]
    [InlineData("raw")]
    [InlineData("sockets")]
    public async Task Store_RejectsUnknownBlobBeforeTouchingTransport(string kind)
    {
        using var store = HttpRangeBlobStore.FromTransport(Create(kind), []);
        byte[] dst = new byte[16];
        var ex = await Assert.ThrowsAsync<CloudStoreException>(
            async () => await ((IBlobStore)store).ReadRangeAsync("missing", 0, dst.AsMemory(), CancellationToken.None));
        Assert.Equal(CloudStatus.STATUS_CLOUD_FILE_NOT_IN_SYNC, ex.CloudStatusCode);
    }

    [Theory]
    [InlineData(HttpClientMode.Raw)]
    [InlineData(HttpClientMode.Sockets)]
    [InlineData(HttpClientMode.Http2)]
    [InlineData(HttpClientMode.Http3)]
    [InlineData(HttpClientMode.Http3Exact)]
    public void FromResolved_KeepsReportedClientMode(HttpClientMode mode)
    {
        using var store = HttpRangeBlobStore.FromResolved([], bearerToken: null, clientMode: mode);
        Assert.Equal(mode, store.ClientMode);
        Assert.Null(store.LastNegotiatedVersion);
    }

    private static IHttpTransport Create(string kind, int maxRetries = 1) => kind switch
    {
        "raw" => new RawHttpTransport(new RawHttpRangeClient(), maxRetries),
        "sockets" => new SocketsHttpTransport(
            HttpRangeBlobStore.CreateDefaultHttpClient(bearerToken: null, mode: HttpClientMode.Sockets),
            HttpClientMode.Sockets,
            ownsClient: true,
            maxRetries),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>Minimal keep-alive HTTP/1.1 server that answers range GETs with 206 and a fixed ETag.</summary>
    private sealed class RangeServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        private RangeServer(byte[] payload)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Url = new Uri($"http://127.0.0.1:{port}/file.bin");
            _loop = Task.Run(() => AcceptLoopAsync(payload));
        }

        public Uri Url { get; }

        public static RangeServer Start(byte[] payload) => new(payload);

        private async Task AcceptLoopAsync(byte[] payload)
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { break; }
                _ = Task.Run(() => ServeAsync(client, payload));
            }
        }

        private async Task ServeAsync(TcpClient client, byte[] payload)
        {
            using (client)
            {
                try
                {
                    await using NetworkStream ns = client.GetStream();
                    var pending = new StringBuilder();
                    byte[] buf = new byte[8192];
                    while (!_cts.IsCancellationRequested)
                    {
                        int n = await ns.ReadAsync(buf, _cts.Token);
                        if (n == 0) break;
                        pending.Append(Encoding.ASCII.GetString(buf, 0, n));
                        string text = pending.ToString();
                        int end;
                        while ((end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal)) >= 0)
                        {
                            string request = text[..end];
                            text = text[(end + 4)..];
                            await RespondAsync(ns, request, payload);
                        }
                        pending.Clear().Append(text);
                    }
                }
                catch
                {
                }
            }
        }

        private async Task RespondAsync(NetworkStream ns, string request, byte[] payload)
        {
            if (request.StartsWith("HEAD ", StringComparison.Ordinal))
            {
                // RawHttpRangeClient.WarmUp probes with HEAD: headers only, never a body.
                string head =
                    $"HTTP/1.1 200 OK\r\nContent-Length: {payload.Length}\r\nETag: {ETag}\r\n" +
                    "Accept-Ranges: bytes\r\nConnection: keep-alive\r\n\r\n";
                await ns.WriteAsync(Encoding.ASCII.GetBytes(head), _cts.Token);
                return;
            }

            string? rangeLine = request.Split("\r\n")
                .FirstOrDefault(l => l.StartsWith("Range:", StringComparison.OrdinalIgnoreCase));
            int s = 0;
            int e = payload.Length - 1;
            if (rangeLine is not null)
            {
                string spec = rangeLine[(rangeLine.IndexOf('=') + 1)..].Trim();
                string[] parts = spec.Split('-');
                s = int.Parse(parts[0]);
                if (parts.Length > 1 && parts[1].Length > 0)
                {
                    e = Math.Min(payload.Length - 1, int.Parse(parts[1]));
                }
            }
            int len = Math.Max(0, e - s + 1);
            string hdr =
                $"HTTP/1.1 206 Partial Content\r\nContent-Length: {len}\r\nContent-Range: bytes {s}-{e}/{payload.Length}\r\n" +
                $"ETag: {ETag}\r\nAccept-Ranges: bytes\r\nConnection: keep-alive\r\n\r\n";
            await ns.WriteAsync(Encoding.ASCII.GetBytes(hdr), _cts.Token);
            if (len > 0)
            {
                await ns.WriteAsync(payload.AsMemory(s, len), _cts.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _loop; } catch { }
            _cts.Dispose();
        }
    }
}

public sealed class TransportPolicyTests
{
    // The defaults every mount command used in v0.9.0. Changing one is a behaviour change.
    [Theory]
    [InlineData(MountSourceKind.Http, HttpClientMode.Raw, "raw")]
    [InlineData(MountSourceKind.GoogleDrive, HttpClientMode.Raw, "raw")]
    [InlineData(MountSourceKind.HuggingFace, HttpClientMode.Http2, "http2")]
    [InlineData(MountSourceKind.S3, HttpClientMode.Http2, "http2")]
    public void DefaultsMatchV090(MountSourceKind source, HttpClientMode mode, string option)
    {
        Assert.Equal(mode, TransportPolicy.DefaultMode(source));
        Assert.Equal(option, TransportPolicy.DefaultOptionValue(source));
        Assert.Equal(mode, HttpRangeBlobStore.ParseHttpClientMode(TransportPolicy.DefaultOptionValue(source)));
    }
}
