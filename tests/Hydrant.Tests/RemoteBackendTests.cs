using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class RemoteBackendTests
{
    /// <summary>
    /// Deterministic in-memory HTTP 206 Range &amp; HuggingFace API mock handler with byte-transfer accounting,
    /// ETag mutation simulation, and transient 429 injection.
    /// </summary>
    private sealed class RangeHttpHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _jsonRoutes = new(StringComparer.Ordinal);
        private long _totalBodyBytesServed;
        private int _transient429Remaining;

        public string CurrentETag { get; set; } = "\"v1-etag\"";
        public long TotalBodyBytesServed => Interlocked.Read(ref _totalBodyBytesServed);

        public void AddBinary(string pathAndQuery, byte[] data) => _files[pathAndQuery] = data;
        public void AddJson(string pathAndQuery, string json) => _jsonRoutes[pathAndQuery] = json;
        public void InjectTransient429(int count) => Volatile.Write(ref _transient429Remaining, count);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string key = request.RequestUri!.PathAndQuery;

            if (_jsonRoutes.TryGetValue(key, out string? json))
            {
                var jResp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
                return Task.FromResult(jResp);
            }

            string pathOnly = request.RequestUri.AbsolutePath;
            if (!_files.TryGetValue(pathOnly, out byte[]? blob))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (Interlocked.Decrement(ref _transient429Remaining) >= 0)
            {
                var tooMany = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                tooMany.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(25));
                return Task.FromResult(tooMany);
            }

            if (request.Method == HttpMethod.Head)
            {
                var head = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([]),
                };
                head.Headers.AcceptRanges.Add("bytes");
                head.Headers.ETag = new EntityTagHeaderValue(CurrentETag);
                head.Content.Headers.ContentLength = blob.Length;
                return Task.FromResult(head);
            }

            if (request.Headers.Range?.Ranges.FirstOrDefault() is { } range)
            {
                long start = range.From ?? 0;
                long end = Math.Min(blob.Length - 1, range.To ?? (blob.Length - 1));
                if (start < 0 || start >= blob.Length || end < start)
                {
                    var bad = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable)
                    {
                        Content = new ByteArrayContent([]),
                    };
                    bad.Content.Headers.ContentRange = new ContentRangeHeaderValue(blob.Length);
                    return Task.FromResult(bad);
                }

                int len = (int)(end - start + 1);
                byte[] slice = blob.AsSpan((int)start, len).ToArray();
                Interlocked.Add(ref _totalBodyBytesServed, slice.Length);

                var partial = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(slice),
                };
                partial.Headers.AcceptRanges.Add("bytes");
                partial.Headers.ETag = new EntityTagHeaderValue(CurrentETag);
                partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, blob.Length);
                partial.Content.Headers.ContentLength = slice.Length;
                return Task.FromResult(partial);
            }

            Interlocked.Add(ref _totalBodyBytesServed, blob.Length);
            var full = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(blob),
            };
            full.Headers.AcceptRanges.Add("bytes");
            full.Headers.ETag = new EntityTagHeaderValue(CurrentETag);
            return Task.FromResult(full);
        }
    }

    private sealed class MemoryCfExecutor : ICfExecutor
    {
        private readonly Lock _sync = new();
        public Dictionary<long, byte[]> Files { get; } = [];

        public void Register(long tk, long size) => Files[tk] = new byte[size];

        public int TransferData(TransferContext context, long offset, ReadOnlyMemory<byte> data)
        {
            RangeMath.ValidateTransferRange(offset, data.Length, context.FileSize);
            lock (_sync)
            {
                data.Span.CopyTo(Files[context.TransferKey].AsSpan((int)offset, data.Length));
            }
            return CloudStatus.STATUS_SUCCESS;
        }

        public int FailTransfer(TransferContext context, long offset, long length, int cloudStatus)
        {
            RangeMath.ValidateTransferRange(offset, length, context.FileSize);
            return CloudStatus.STATUS_SUCCESS;
        }
    }

    [Fact]
    public async Task HttpRangeSingleUrlSupportsExactRangeRetriesAndETagConsistency()
    {
        byte[] payload = new byte[200_000];
        new Random(11).NextBytes(payload);

        var handler = new RangeHttpHandler();
        handler.AddBinary("/data/model.safetensors", payload);
        using var client = new HttpClient(handler);

        using var store = await HttpRangeBlobStore.FromSingleUrlAsync(
            new Uri("https://example.test/data/model.safetensors"),
            httpClient: client);

        Assert.Single(store.Manifest.Files);
        Assert.Equal("model.safetensors", store.Manifest.Files[0].RelativePath);
        Assert.Equal(payload.Length, store.Manifest.Files[0].Size);
        Assert.Equal(0, handler.TotalBodyBytesServed); // HEAD probe downloaded 0 payload bytes!

        // Inject two transient 429 responses; store must retry and succeed.
        handler.InjectTransient429(2);
        byte[] buf = new byte[8192];
        int n = await store.ReadRangeAsync(store.Manifest.Files[0].Sha256Hex, 65_536, buf.AsMemory(), CancellationToken.None);
        Assert.Equal(8192, n);
        Assert.Equal(payload.AsSpan(65_536, 8192).ToArray(), buf);

        // Mutating ETag mid-flight must reject further slices with STATUS_CLOUD_FILE_NOT_IN_SYNC.
        handler.CurrentETag = "\"v2-mutated\"";
        var ex = await Assert.ThrowsAsync<CloudStoreException>(() =>
            store.ReadRangeAsync(store.Manifest.Files[0].Sha256Hex, 0, buf.AsMemory(), CancellationToken.None).AsTask());
        Assert.Equal(CloudStatus.STATUS_CLOUD_FILE_NOT_IN_SYNC, ex.CloudStatusCode);
    }

    [Fact]
    public async Task HuggingFaceRepoMountsTreeWithZeroPayloadBytesAndHydratesOnDemand()
    {
        byte[] readme = Encoding.UTF8.GetBytes("# Llama Fake Model\n");
        byte[] weights = new byte[131_072];
        new Random(77).NextBytes(weights);

        var handler = new RangeHttpHandler();
        handler.AddJson(
            "/api/models/org/tiny-model/tree/main?recursive=true",
            $$"""
            [
              { "type": "file", "path": "README.md", "size": {{readme.Length}}, "oid": "abc1" },
              { "type": "directory", "path": "weights", "size": 0 },
              { "type": "file", "path": "weights/shard-00.safetensors", "size": {{weights.Length}}, "oid": "abc2" }
            ]
            """);
        handler.AddBinary("/org/tiny-model/resolve/main/README.md", readme);
        handler.AddBinary("/org/tiny-model/resolve/main/weights/shard-00.safetensors", weights);

        using var client = new HttpClient(handler);
        using var store = await HttpRangeBlobStore.FromHuggingFaceRepoAsync(
            "org/tiny-model",
            baseEndpoint: new Uri("https://hf.test/"),
            httpClient: client);

        Assert.Equal(2, store.Manifest.Files.Count);
        Assert.Equal(0, handler.TotalBodyBytesServed); // Zero model weights fetched at mount time!

        var shard = store.Manifest.Files.Single(f => f.RelativePath == "weights/shard-00.safetensors");
        byte[] slice = new byte[4096];
        int read = await store.ReadRangeAsync(shard.Sha256Hex, 32_768, slice.AsMemory(), CancellationToken.None);
        Assert.Equal(4096, read);
        Assert.Equal(weights.AsSpan(32_768, 4096).ToArray(), slice);
        Assert.Equal(4096, handler.TotalBodyBytesServed);
    }

    [Fact]
    public async Task RemoteZipMountsCentralDirectoryOnlyAndHydratesBothStoredAndDeflateEntries()
    {
        byte[] bigStored = new byte[512 * 1024]; // 512 KB STORED entry
        byte[] textDeflated = new byte[40_000];  // 40 KB DEFLATE entry (compressible)
        new Random(99).NextBytes(bigStored);
        for (int i = 0; i < textDeflated.Length; i++)
        {
            textDeflated[i] = (byte)('A' + (i % 26));
        }

        byte[] zipBytes;
        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var e1 = zip.CreateEntry("tensors/layer0.bin", CompressionLevel.NoCompression);
                await using (var s1 = e1.Open())
                {
                    await s1.WriteAsync(bigStored);
                }

                var e2 = zip.CreateEntry("docs/config.txt", CompressionLevel.Fastest);
                await using (var s2 = e2.Open())
                {
                    await s2.WriteAsync(textDeflated);
                }
            }
            zipBytes = ms.ToArray();
        }

        var handler = new RangeHttpHandler();
        handler.AddBinary("/releases/archive.zip", zipBytes);
        using var client = new HttpClient(handler);

        using var zipStore = await RemoteZipBlobStore.OpenAsync(
            new Uri("https://cdn.test/releases/archive.zip"),
            httpClient: client);

        Assert.Equal(2, zipStore.Manifest.Files.Count);
        // Only the ~65 KB tail was fetched — NOT the 512+ KB archive!
        Assert.True(
            zipStore.MetadataBytesFetched < 70_000,
            $"Expected <70 KB metadata fetched for {zipBytes.Length} B archive, got {zipStore.MetadataBytesFetched} B");

        // Hydrate a 16 KB middle range of the STORED entry + the entire DEFLATE entry through HydrationCoordinator
        var exec = new MemoryCfExecutor();
        var trace = new HydrationTraceLog();
        await using var coordinator = new HydrationCoordinator(zipStore, exec, trace, maxConcurrency: 4, maxChunkSize: 65_536);

        var storedEntry = zipStore.Manifest.Files.Single(f => f.RelativePath == "tensors/layer0.bin");
        var deflateEntry = zipStore.Manifest.Files.Single(f => f.RelativePath == "docs/config.txt");
        exec.Register(1, storedEntry.Size);
        exec.Register(2, deflateEntry.Size);

        coordinator.EnqueueFetch(new HydrationRequest(
            new TransferContext(1, 1, 0, 0, storedEntry.Size, storedEntry.RelativePath, storedEntry.Sha256Hex, 1, 1),
            RequiredOffset: 131_072,
            RequiredLength: 16_384,
            OptionalOffset: 131_072,
            OptionalLength: 16_384));

        coordinator.EnqueueFetch(new HydrationRequest(
            new TransferContext(1, 2, 0, 0, deflateEntry.Size, deflateEntry.RelativePath, deflateEntry.Sha256Hex, 1, 1),
            RequiredOffset: 0,
            RequiredLength: deflateEntry.Size,
            OptionalOffset: 0,
            OptionalLength: deflateEntry.Size));

        await coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(bigStored.AsSpan(131_072, 16_384).ToArray(), exec.Files[1].AsSpan(131_072, 16_384).ToArray());
        Assert.Equal(SHA256.HashData(textDeflated), SHA256.HashData(exec.Files[2]));
    }

    [Theory]
    [InlineData(null, HttpClientMode.Raw)]
    [InlineData("raw", HttpClientMode.Raw)]
    [InlineData("sockets", HttpClientMode.Sockets)]
    [InlineData("default", HttpClientMode.Sockets)]
    [InlineData("http2", HttpClientMode.Http2)]
    [InlineData("h2", HttpClientMode.Http2)]
    [InlineData("http3", HttpClientMode.Http3)]
    [InlineData("quic", HttpClientMode.Http3)]
    [InlineData("http3-exact", HttpClientMode.Http3Exact)]
    public void ParseHttpClientModeRecognizesAllSupportedModes(string? input, HttpClientMode expected)
    {
        Assert.Equal(expected, HttpRangeBlobStore.ParseHttpClientMode(input));
    }

    [Fact]
    public void CreateDefaultHttpClientConfiguresHttp2AndHttp3VersionsAndPolicies()
    {
        using var h2 = HttpRangeBlobStore.CreateDefaultHttpClient(mode: HttpClientMode.Http2);
        Assert.Equal(HttpVersion.Version20, h2.DefaultRequestVersion);
        Assert.Equal(HttpVersionPolicy.RequestVersionOrLower, h2.DefaultVersionPolicy);

        using var h3 = HttpRangeBlobStore.CreateDefaultHttpClient(mode: HttpClientMode.Http3);
        Assert.Equal(HttpVersion.Version30, h3.DefaultRequestVersion);
        Assert.Equal(HttpVersionPolicy.RequestVersionOrLower, h3.DefaultVersionPolicy);

        using var h3Exact = HttpRangeBlobStore.CreateDefaultHttpClient(mode: HttpClientMode.Http3Exact);
        Assert.Equal(HttpVersion.Version30, h3Exact.DefaultRequestVersion);
        Assert.Equal(HttpVersionPolicy.RequestVersionExact, h3Exact.DefaultVersionPolicy);
    }
}
