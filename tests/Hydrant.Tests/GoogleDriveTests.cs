using System.Net;
using System.Net.Sockets;
using System.Text;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class GoogleDriveTests
{
    [Fact]
    public async Task GoogleDriveBlobStore_ListsRecursivelySkipsVirtualDocsAndHydratesExactRanges()
    {
        byte[] videoBytes = new byte[512 * 1024 + 37];
        new Random(314).NextBytes(videoBytes);
        byte[] dupBytes = Encoding.UTF8.GetBytes("duplicate-file-payload");

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        int authVerifiedCount = 0;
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
                    using (NetworkStream ns = client.GetStream())
                    {
                        byte[] reqBuf = new byte[8192];
                        while (!cts.IsCancellationRequested)
                        {
                            int n;
                            try { n = await ns.ReadAsync(reqBuf, cts.Token); }
                            catch { break; }
                            if (n <= 0) break;

                            string req = Encoding.ASCII.GetString(reqBuf, 0, n);
                            if (req.Contains("Authorization: Bearer test-token-123", StringComparison.Ordinal))
                            {
                                Interlocked.Increment(ref authVerifiedCount);
                            }

                            string firstLine = req.Split("\r\n", 2)[0];
                            string[] parts = firstLine.Split(' ');
                            string method = parts[0];
                            string pathAndQuery = parts[1];

                            if (pathAndQuery.StartsWith("/drive/v3/files?", StringComparison.Ordinal))
                            {
                                string body = pathAndQuery.Contains("sub1", StringComparison.Ordinal)
                                    ? """{"files":[{"id":"vid1","name":"demo_4k.mp4","mimeType":"video/mp4","size":"524325","md5Checksum":"abc"},{"id":"dup2","name":"demo_4k.mp4","mimeType":"video/mp4","size":"22","md5Checksum":"def"}]}"""
                                    : """{"files":[{"id":"sub1","name":"Videos","mimeType":"application/vnd.google-apps.folder"},{"id":"doc1","name":"Notes","mimeType":"application/vnd.google-apps.document"}]}""";
                                byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
                                string hdr = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
                                await ns.WriteAsync(Encoding.ASCII.GetBytes(hdr), cts.Token);
                                await ns.WriteAsync(bodyBytes, cts.Token);
                                break;
                            }

                            if (pathAndQuery.StartsWith("/drive/v3/files/vid1", StringComparison.Ordinal) ||
                                pathAndQuery.StartsWith("/drive/v3/files/dup2", StringComparison.Ordinal))
                            {
                                byte[] src = pathAndQuery.Contains("vid1", StringComparison.Ordinal) ? videoBytes : dupBytes;
                                if (method == "HEAD")
                                {
                                    string hdr = $"HTTP/1.1 200 OK\r\nContent-Length: {src.Length}\r\nAccept-Ranges: bytes\r\nConnection: keep-alive\r\n\r\n";
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes(hdr), cts.Token);
                                    continue;
                                }

                                long start = 0;
                                long end = src.Length - 1;
                                foreach (string line in req.Split("\r\n"))
                                {
                                    if (line.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase))
                                    {
                                        string[] r = line["Range: bytes=".Length..].Split('-');
                                        start = long.Parse(r[0]);
                                        if (r.Length > 1 && long.TryParse(r[1], out long parsedEnd))
                                        {
                                            end = Math.Min(src.Length - 1, parsedEnd);
                                        }
                                    }
                                }
                                int len = (int)(end - start + 1);
                                string hdr206 = $"HTTP/1.1 206 Partial Content\r\nContent-Length: {len}\r\nContent-Range: bytes {start}-{end}/{src.Length}\r\nConnection: keep-alive\r\n\r\n";
                                await ns.WriteAsync(Encoding.ASCII.GetBytes(hdr206), cts.Token);
                                await ns.WriteAsync(src.AsMemory((int)start, len), cts.Token);
                                continue;
                            }

                            await ns.WriteAsync("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), cts.Token);
                            break;
                        }
                    }
                });
            }
        });

        try
        {
            var apiBase = new Uri($"http://127.0.0.1:{port}/drive/v3");
            using GoogleDriveBlobStore store = await GoogleDriveBlobStore.OpenAsync("root", "test-token-123", apiBase, useRawClient: true);

            Assert.Equal(1, store.SkippedVirtualDocs);
            Assert.Equal(2, store.Manifest.Files.Count);

            StoreManifestEntry vid = Assert.Single(store.Manifest.Files, f => f.RelativePath == "Videos/demo_4k.mp4");
            StoreManifestEntry dup = Assert.Single(store.Manifest.Files, f => f.RelativePath == "Videos/demo_4k_dup2.mp4");
            Assert.Equal(videoBytes.Length, vid.Size);
            Assert.Equal(dupBytes.Length, dup.Size);

            // Verify byte-exact range read from the middle and EOF tail
            byte[] slice = await store.ReadRangeAsync(vid.Sha256Hex, 131_072, 65_536, cts.Token);
            Assert.Equal(videoBytes.AsSpan(131_072, 65_536).ToArray(), slice);

            byte[] tail = await store.ReadRangeAsync(vid.Sha256Hex, videoBytes.Length - 100, 100, cts.Token);
            Assert.Equal(videoBytes.AsSpan(videoBytes.Length - 100, 100).ToArray(), tail);

            byte[] dupRead = await store.ReadRangeAsync(dup.Sha256Hex, 0, dupBytes.Length, cts.Token);
            Assert.Equal(dupBytes, dupRead);
            Assert.True(authVerifiedCount >= 4);
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }
}
