using System.Net;
using System.Text;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class S3Tests
{
    [Fact]
    public void SigV4MatchesPublishedAwsS3GetObjectExample()
    {
        // AWS docs: "Example: GET Object" (Signature Version 4, header-based auth).
        var headers = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["host"] = "examplebucket.s3.amazonaws.com",
            ["range"] = "bytes=0-9",
            ["x-amz-content-sha256"] = AwsSigV4.EmptyPayloadSha256,
            ["x-amz-date"] = "20130524T000000Z",
        };
        string auth = AwsSigV4.ComputeAuthorization(
            "GET", "/test.txt", "", headers, AwsSigV4.EmptyPayloadSha256,
            "AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY",
            "us-east-1", "s3", new DateTimeOffset(2013, 5, 24, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal(
            "AWS4-HMAC-SHA256 Credential=AKIAIOSFODNN7EXAMPLE/20130524/us-east-1/s3/aws4_request, " +
            "SignedHeaders=host;range;x-amz-content-sha256;x-amz-date, " +
            "Signature=f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41",
            auth);
    }

    [Fact]
    public void CanonicalQuerySortsAndEncodes()
    {
        Assert.Equal("list-type=2&prefix=a%20b%2Fc", AwsSigV4.CanonicalQuery("?prefix=a%20b%2Fc&list-type=2"));
        Assert.Equal("", AwsSigV4.CanonicalQuery(""));
    }

    private sealed class FakeS3(Dictionary<string, byte[]> objects) : HttpMessageHandler
    {
        public List<string> Auth { get; } = [];
        public int ListCalls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            lock (Auth)
            {
                Auth.Add(req.Headers.Authorization?.ToString() ?? "");
            }
            Assert.True(req.Headers.Contains("x-amz-date"));
            Assert.True(req.Headers.Contains("x-amz-content-sha256"));
            string path = req.RequestUri!.AbsolutePath;

            if (path == "/bkt")
            {
                int page = Interlocked.Increment(ref ListCalls);
                var keys = objects.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
                var take = keys.Skip((page - 1) * 2).Take(2).ToList();
                bool more = page * 2 < keys.Count;
                var sb = new StringBuilder("<?xml version=\"1.0\"?><ListBucketResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\">");
                sb.Append("<IsTruncated>").Append(more ? "true" : "false").Append("</IsTruncated>");
                if (more)
                {
                    sb.Append("<NextContinuationToken>tok").Append(page).Append("</NextContinuationToken>");
                }
                foreach (string k in take)
                {
                    sb.Append("<Contents><Key>").Append(k).Append("</Key><Size>").Append(objects[k].Length)
                      .Append("</Size><ETag>&quot;e&quot;</ETag></Contents>");
                }
                sb.Append("</ListBucketResult>");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sb.ToString(), Encoding.UTF8, "application/xml") });
            }

            string key = Uri.UnescapeDataString(path["/bkt/".Length..]);
            byte[] blob = objects[key];
            var range = req.Headers.Range!.Ranges.First();
            long from = range.From!.Value;
            long to = Math.Min(blob.Length - 1, range.To ?? blob.Length - 1);
            var resp = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(blob.AsSpan((int)from, (int)(to - from + 1)).ToArray()) };
            resp.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(from, to, blob.Length);
            return Task.FromResult(resp);
        }
    }

    [Fact]
    public async Task S3MountPaginatesListsSkipsFoldersAndSignsEveryRangeRead()
    {
        var objects = new Dictionary<string, byte[]>
        {
            ["data/a.bin"] = Enumerable.Range(0, 20_000).Select(i => (byte)i).ToArray(),
            ["data/sub/b.bin"] = Enumerable.Range(0, 9_000).Select(i => (byte)(i * 3)).ToArray(),
            ["data/sub/"] = [],
            ["data/c d.bin"] = Enumerable.Range(0, 5_000).Select(i => (byte)(i + 1)).ToArray(),
            ["other/x.bin"] = new byte[10],
        };
        var fake = new FakeS3(objects);
        using var store = await S3Mount.OpenAsync(new Uri("https://s3.test"), "bkt", "data/", "us-east-1", "AK", "SK", innerHandler: fake);

        Assert.True(fake.ListCalls >= 3); // 5 keys, 2 per page
        var names = store.Manifest.Files.Select(f => f.RelativePath).OrderBy(x => x).ToList();
        Assert.Equal(new[] { "a.bin", "c d.bin", "sub/b.bin" }, names);

        var b = store.Manifest.Files.Single(f => f.RelativePath == "sub/b.bin");
        byte[] got = await store.ReadRangeAsync(b.Sha256Hex, 4096, 4096, default);
        Assert.Equal(objects["data/sub/b.bin"].AsSpan(4096, 4096).ToArray(), got);

        var c = store.Manifest.Files.Single(f => f.RelativePath == "c d.bin");
        Assert.Equal(objects["data/c d.bin"].AsSpan(0, 100).ToArray(), await store.ReadRangeAsync(c.Sha256Hex, 0, 100, default));

        Assert.All(fake.Auth, a => Assert.StartsWith("AWS4-HMAC-SHA256 Credential=AK/", a));
        Assert.All(fake.Auth, a => Assert.Contains("SignedHeaders=host;", a));
    }
}
