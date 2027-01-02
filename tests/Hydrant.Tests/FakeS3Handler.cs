using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace Hydrant.Tests;

/// <summary>
/// In-memory S3 for tests: objects, multipart uploads, server-side copy and the If-Match / If-None-Match rules
/// AWS applies. It also checks every signed body against its x-amz-content-sha256 header.
/// </summary>
internal sealed class FakeS3Handler(string bucket) : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (byte[] Data, string ETag)> _objects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Key, SortedDictionary<int, (byte[] Data, string ETag)> Parts)> _uploads = [];
    private int _nextUpload;

    public int Requests;
    public int PartRequests;
    public bool IgnorePreconditions;
    public int FailPartsAfter = int.MaxValue;
    public int PutObjectRequests;
    public int FailPutsAfter = int.MaxValue;
    public int CopyRequests;
    public int ListPageSize = 1000;
    public bool ListWithoutETags;
    public int ListRequests;
    public int GetObjectRequests;
    public string? LastAuthorization;

    public byte[]? Get(string key) { lock (_gate) { return _objects.TryGetValue(key, out var o) ? o.Data : null; } }

    public string? ETagOf(string key) { lock (_gate) { return _objects.TryGetValue(key, out var o) ? o.ETag : null; } }

    public void Put(string key, byte[] data) { lock (_gate) { _objects[key] = (data, ETag(data)); } }

    public void Delete(string key) { lock (_gate) { _objects.Remove(key); } }

    /// <summary>What an expiry rule for incomplete uploads does.</summary>
    public void DropUploads() { lock (_gate) { _uploads.Clear(); } }

    public int OpenUploads { get { lock (_gate) { return _uploads.Count; } } }

    public IReadOnlyList<string> Keys { get { lock (_gate) { return [.. _objects.Keys.Order(StringComparer.Ordinal)]; } } }

    private static string ETag(byte[] data) => "\"" + Convert.ToHexStringLower(SHA256.HashData(data).AsSpan(0, 16)) + "\"";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Requests);
        LastAuthorization = request.Headers.Authorization?.ToString();
        byte[] body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        if (body.Length > 0)
        {
            string declared = request.Headers.GetValues("x-amz-content-sha256").Single();
            if (declared != Convert.ToHexStringLower(SHA256.HashData(body)))
            {
                return Error(HttpStatusCode.BadRequest, "XAmzContentSHA256Mismatch");
            }
        }

        string path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        string prefix = "/" + bucket + "/";
        if (request.Method == HttpMethod.Get && (path == "/" + bucket || path == prefix) && request.RequestUri.Query.Contains("list-type=2"))
        {
            Interlocked.Increment(ref ListRequests);
            var lq = ParseQuery(request.RequestUri.Query);
            string listPrefix = lq.GetValueOrDefault("prefix") ?? string.Empty;
            int start = lq.TryGetValue("continuation-token", out string? ct) ? int.Parse(ct) : 0;
            List<(string Key, byte[] Data, string ETag)> page;
            lock (_gate)
            {
                page = [.. _objects.Where(kv => kv.Key.StartsWith(listPrefix, StringComparison.Ordinal))
                    .OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => (kv.Key, kv.Value.Data, kv.Value.ETag))];
            }
            var sb = new StringBuilder("<ListBucketResult>");
            int end = Math.Min(page.Count, start + ListPageSize);
            for (int i = start; i < end; i++)
            {
                sb.Append($"<Contents><Key>{System.Security.SecurityElement.Escape(page[i].Key)}</Key><Size>{page[i].Data.Length}</Size>{(ListWithoutETags ? "" : $"<ETag>{System.Security.SecurityElement.Escape(page[i].ETag)}</ETag>")}</Contents>");
            }
            bool more = end < page.Count;
            sb.Append($"<IsTruncated>{(more ? "true" : "false")}</IsTruncated>");
            if (more) sb.Append($"<NextContinuationToken>{end}</NextContinuationToken>");
            return Xml(sb.Append("</ListBucketResult>").ToString());
        }
        if (!path.StartsWith(prefix, StringComparison.Ordinal))
        {
            return Error(HttpStatusCode.NotFound, "NoSuchBucket");
        }
        string key = path[prefix.Length..];
        var q = ParseQuery(request.RequestUri.Query);
        string? ifMatch = Header(request, "If-Match");
        string? ifNoneMatch = Header(request, "If-None-Match");

        lock (_gate)
        {
            bool exists = _objects.TryGetValue(key, out var current);
            bool preconditionOk = IgnorePreconditions ||
                ((ifMatch is null || (exists && current.ETag == ifMatch)) && (ifNoneMatch != "*" || !exists));

            bool matchOnMissing = !IgnorePreconditions && ifMatch is not null && !exists; // AWS answers 404, not 412

            if (request.Method == HttpMethod.Head)
            {
                if (!exists) return new HttpResponseMessage(HttpStatusCode.NotFound);
                var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                r.Headers.TryAddWithoutValidation("ETag", current.ETag);
                r.Content.Headers.ContentLength = current.Data.Length;
                return r;
            }

            if (request.Method == HttpMethod.Post && q.ContainsKey("uploads"))
            {
                string id = "up-" + (++_nextUpload);
                _uploads[id] = (key, new SortedDictionary<int, (byte[], string)>());
                return Xml($"<InitiateMultipartUploadResult><Bucket>{bucket}</Bucket><Key>{key}</Key><UploadId>{id}</UploadId></InitiateMultipartUploadResult>");
            }

            if (request.Method == HttpMethod.Put && q.TryGetValue("partNumber", out string? pn) && q.TryGetValue("uploadId", out string? upId))
            {
                if (Interlocked.Increment(ref PartRequests) > FailPartsAfter) return Error(HttpStatusCode.ServiceUnavailable, "SlowDown");
                if (!_uploads.TryGetValue(upId, out var up)) return Error(HttpStatusCode.NotFound, "NoSuchUpload");
                string etag = ETag(body);
                up.Parts[int.Parse(pn)] = (body, etag);
                var r = new HttpResponseMessage(HttpStatusCode.OK);
                r.Headers.TryAddWithoutValidation("ETag", etag);
                return r;
            }

            if (request.Method == HttpMethod.Get && q.TryGetValue("uploadId", out string? listId))
            {
                if (!_uploads.TryGetValue(listId, out var up)) return Error(HttpStatusCode.NotFound, "NoSuchUpload");
                var sb = new StringBuilder("<ListPartsResult><IsTruncated>false</IsTruncated>");
                foreach (var (n, p) in up.Parts)
                {
                    sb.Append($"<Part><PartNumber>{n}</PartNumber><ETag>{System.Security.SecurityElement.Escape(p.ETag)}</ETag><Size>{p.Data.Length}</Size></Part>");
                }
                return Xml(sb.Append("</ListPartsResult>").ToString());
            }

            if (request.Method == HttpMethod.Post && q.TryGetValue("uploadId", out string? doneId))
            {
                if (!_uploads.TryGetValue(doneId, out var up)) return Error(HttpStatusCode.NotFound, "NoSuchUpload");
                if (matchOnMissing) return Error(HttpStatusCode.NotFound, "NoSuchKey");
                if (!preconditionOk) return Error(HttpStatusCode.PreconditionFailed, "PreconditionFailed");
                var listed = XDocument.Parse(Encoding.UTF8.GetString(body)).Root!.Elements("Part")
                    .Select(p => (N: int.Parse(p.Element("PartNumber")!.Value), ETag: p.Element("ETag")!.Value)).ToList();
                var all = new List<byte>();
                foreach (var (n, etag) in listed)
                {
                    if (!up.Parts.TryGetValue(n, out var part) || part.ETag != etag) return Error(HttpStatusCode.BadRequest, "InvalidPart");
                    all.AddRange(part.Data);
                }
                byte[] data = [.. all];
                string finalTag = "\"" + Convert.ToHexStringLower(SHA256.HashData(data).AsSpan(0, 16)) + "-" + listed.Count + "\"";
                _objects[key] = (data, finalTag);
                _uploads.Remove(doneId);
                return Xml($"<CompleteMultipartUploadResult><Key>{key}</Key><ETag>{System.Security.SecurityElement.Escape(finalTag)}</ETag></CompleteMultipartUploadResult>");
            }

            if (request.Method == HttpMethod.Delete && q.TryGetValue("uploadId", out string? abortId))
            {
                return _uploads.Remove(abortId) ? new HttpResponseMessage(HttpStatusCode.NoContent) : Error(HttpStatusCode.NotFound, "NoSuchUpload");
            }

            if (request.Method == HttpMethod.Put && Header(request, "x-amz-copy-source") is { } source)
            {
                string srcKey = Uri.UnescapeDataString(source)[prefix.Length..];
                Interlocked.Increment(ref CopyRequests);
                if (!_objects.TryGetValue(srcKey, out var src)) return Error(HttpStatusCode.NotFound, "NoSuchKey");
                string? srcIfMatch = Header(request, "x-amz-copy-source-if-match");
                if (!IgnorePreconditions && ((srcIfMatch is not null && srcIfMatch != src.ETag) || (ifNoneMatch == "*" && exists)))
                {
                    return Error(HttpStatusCode.PreconditionFailed, "PreconditionFailed");
                }
                _objects[key] = (src.Data, src.ETag);
                return Xml($"<CopyObjectResult><ETag>{System.Security.SecurityElement.Escape(src.ETag)}</ETag></CopyObjectResult>");
            }

            if (request.Method == HttpMethod.Put)
            {
                if (Interlocked.Increment(ref PutObjectRequests) > FailPutsAfter) return Error(HttpStatusCode.ServiceUnavailable, "SlowDown");
                if (matchOnMissing) return Error(HttpStatusCode.NotFound, "NoSuchKey");
                if (!preconditionOk) return Error(HttpStatusCode.PreconditionFailed, "PreconditionFailed");
                string etag = ETag(body);
                _objects[key] = (body, etag);
                var r = new HttpResponseMessage(HttpStatusCode.OK);
                r.Headers.TryAddWithoutValidation("ETag", etag);
                return r;
            }

            if (request.Method == HttpMethod.Delete)
            {
                if (!exists) return new HttpResponseMessage(HttpStatusCode.NoContent);
                if (!preconditionOk) return Error(HttpStatusCode.PreconditionFailed, "PreconditionFailed");
                _objects.Remove(key);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (request.Method == HttpMethod.Get)
            {
                Interlocked.Increment(ref GetObjectRequests);
                if (!exists) return Error(HttpStatusCode.NotFound, "NoSuchKey");
                if (!preconditionOk) return Error(HttpStatusCode.PreconditionFailed, "PreconditionFailed");
                var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(current.Data) };
                r.Headers.TryAddWithoutValidation("ETag", current.ETag);
                return r;
            }
        }
        return Error(HttpStatusCode.MethodNotAllowed, "MethodNotAllowed");
    }

    private static string? Header(HttpRequestMessage r, string name)
        => r.Headers.TryGetValues(name, out var v) ? string.Join(',', v) : null;

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            d[Uri.UnescapeDataString(eq < 0 ? part : part[..eq])] = eq < 0 ? string.Empty : Uri.UnescapeDataString(part[(eq + 1)..]);
        }
        return d;
    }

    private static HttpResponseMessage Xml(string xml) => new(HttpStatusCode.OK) { Content = new StringContent(xml, Encoding.UTF8, "application/xml") };

    private static HttpResponseMessage Error(HttpStatusCode status, string code)
        => new(status) { Content = new StringContent($"<Error><Code>{code}</Code></Error>", Encoding.UTF8, "application/xml") };
}
