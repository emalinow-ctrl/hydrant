using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Hydrant.Core;

/// <summary>
/// S3 (and S3-compatible) write backend: multipart and single-request uploads, rename and delete, every write
/// guarded by a precondition so it never replaces a version Hydrant has not seen.
/// </summary>
/// <remarks>
/// <para>Objects up to <see cref="SinglePutThreshold"/> go up in one <c>PUT</c>; larger ones use
/// CreateMultipartUpload, UploadPart and CompleteMultipartUpload, with the precondition on the completing request.
/// Every request body is hashed with SHA-256 for its signature.</para>
/// <para>Preconditions use <c>If-Match</c> and <c>If-None-Match: *</c>, which AWS S3 honours on PutObject and
/// CompleteMultipartUpload. A rename is a server-side copy conditioned on the source version, then a delete of
/// the source conditioned the same way. A server that ignores these headers cannot give the no-overwrite
/// guarantee; <see cref="VerifyPreconditionSupportAsync"/> checks before sync starts.</para>
/// </remarks>
public sealed class S3MutableStore : IMutableBlobStore, IRemoteSnapshotSource, IDisposable
{
    /// <summary>Equal to the smallest part S3 accepts, so every multipart part can be the same size.</summary>
    public const long SinglePutThreshold = 5L * 1024 * 1024;
    public const long MinPartSize = 5L * 1024 * 1024;

    /// <summary>Names the object that tests conditional writes at start. Sync ignores one that a dying process left behind.</summary>
    private const string ProbePrefix = ".hydrant-precondition-probe-";

    internal static bool IsProbe(string name) => name.StartsWith(ProbePrefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(name.AsSpan(ProbePrefix.Length), "N", out _);

    private const string ResumePrefix = "s3-mpu:";

    private readonly HttpClient _http;
    private readonly bool _ownsClient;
    private readonly Uri _endpoint;
    private readonly string _bucket;
    private readonly string _prefix;

    public S3MutableStore(HttpClient signedClient, Uri endpoint, string bucket, string prefix, bool ownsClient = false)
    {
        ArgumentNullException.ThrowIfNull(signedClient);
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(bucket);
        _http = signedClient;
        _ownsClient = ownsClient;
        _endpoint = endpoint;
        _bucket = bucket;
        _prefix = prefix ?? string.Empty;
    }

    /// <summary>Builds a store with its own SigV4-signing client.</summary>
    public static S3MutableStore Create(
        Uri endpoint,
        string bucket,
        string prefix,
        string region,
        string accessKey,
        string secretKey,
        string? sessionToken = null,
        HttpMessageHandler? innerHandler = null)
    {
        var signing = new SigV4Handler(
            innerHandler ?? HttpRangeBlobStore.CreateDefaultSocketsHandler(HttpClientMode.Sockets),
            accessKey, secretKey, region, sessionToken);
        // S3 speaks HTTP/1.1, so parallel uploads each get a connection of their own.
        var client = new HttpClient(signing) { Timeout = TimeSpan.FromMinutes(10) };
        HttpRangeBlobStore.ConfigureHttpVersion(client, HttpClientMode.Sockets);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Hydrant/0.9.0 (+https://github.com/emalinow-ctrl/hydrant)");
        return new S3MutableStore(client, endpoint, bucket, prefix, ownsClient: true);
    }

    public UploadCaps Caps { get; } = new(
        MinPartSize: MinPartSize,
        MaxPartSize: 5L * 1024 * 1024 * 1024,
        MaxParts: 10_000,
        MaxParallelParts: 8,
        Resumable: true,
        ServerSideCopy: true,
        ChunkAddressed: false);

    internal Uri ObjectUri(string path, string? query = null)
    {
        string key = _prefix + path.Replace('\\', '/').TrimStart('/');
        string encodedKey = string.Join('/', key.Split('/').Select(Uri.EscapeDataString));
        string q = string.IsNullOrEmpty(query) ? string.Empty : "?" + query;
        return new Uri(_endpoint, $"/{Uri.EscapeDataString(_bucket)}/{encodedKey}{q}");
    }

    /// <summary>
    /// What a mount needs to hydrate this version of an object: the id its placeholder carries, its URL, and the ETag
    /// that every range must come from.
    /// </summary>
    public RemoteHttpResolvedEntry ResolveEntry(string path, RemoteVersion version)
    {
        string key = _prefix + path.Replace('\\', '/').TrimStart('/');
        return new RemoteHttpResolvedEntry(S3Mount.ContentId(_bucket, key, version.Size, version.Value), path, ObjectUri(path),
            version.Size, "\"" + version.Value.Trim('"') + "\"");
    }

    private string CopySource(string path)
    {
        string key = _prefix + path.Replace('\\', '/').TrimStart('/');
        return "/" + Uri.EscapeDataString(_bucket) + "/" + string.Join('/', key.Split('/').Select(Uri.EscapeDataString));
    }

    public async Task<IReadOnlyList<RemoteObject>> ListAsync(CancellationToken cancellationToken)
    {
        var all = new List<RemoteObject>();
        string? token = null;
        do
        {
            var query = new StringBuilder("list-type=2");
            if (_prefix.Length > 0)
            {
                query.Append("&prefix=").Append(Uri.EscapeDataString(_prefix));
            }
            if (token is not null)
            {
                query.Append("&continuation-token=").Append(Uri.EscapeDataString(token));
            }
            using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(_endpoint, $"/{Uri.EscapeDataString(_bucket)}?{query}"));
            using HttpResponseMessage resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            await EnsureOkAsync(resp, "ListObjectsV2", _prefix, cancellationToken).ConfigureAwait(false);
            XElement root = await ReadXmlAsync(resp, cancellationToken).ConfigureAwait(false);
            token = ParseListing(root, _prefix, all);
        }
        while (token is not null);
        return all;
    }

    internal static string? ParseListing(XElement root, string prefix, List<RemoteObject> into)
    {
        foreach (XElement item in root.Elements().Where(e => e.Name.LocalName == "Contents"))
        {
            string? key = Child(item, "Key");
            if (string.IsNullOrEmpty(key) || key.EndsWith('/') || !key.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }
            string rel = key[prefix.Length..].TrimStart('/');
            if (rel.Length == 0)
            {
                continue;
            }
            if (!long.TryParse(Child(item, "Size"), NumberStyles.None, CultureInfo.InvariantCulture, out long size))
            {
                throw new InvalidDataException($"S3 listing has an invalid size for key '{key}'.");
            }
            into.Add(new RemoteObject(rel, new RemoteVersion(Child(item, "ETag") ?? string.Empty, size)));
        }
        bool truncated = string.Equals(Child(root, "IsTruncated"), "true", StringComparison.OrdinalIgnoreCase);
        return truncated ? Child(root, "NextContinuationToken") : null;
    }

    public async Task DownloadAsync(string path, RemoteVersion expected, Stream destination, CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, ObjectUri(path));
        if (!expected.IsNone)
        {
            req.Headers.TryAddWithoutValidation("If-Match", expected.Value);
        }
        using HttpResponseMessage resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            throw await PreconditionFailureAsync(path, cancellationToken).ConfigureAwait(false);
        }
        await EnsureOkAsync(resp, "GetObject", path, cancellationToken).ConfigureAwait(false);
        await using Stream body = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await body.CopyToAsync(destination, 1024 * 1024, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The object's current version, or null when it does not exist.</summary>
    public async Task<RemoteVersion?> StatAsync(string path, CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Head, ObjectUri(path));
        using HttpResponseMessage resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        await EnsureOkAsync(resp, "HEAD", path, cancellationToken).ConfigureAwait(false);
        return new RemoteVersion(resp.Headers.ETag?.Tag ?? string.Empty, resp.Content.Headers.ContentLength ?? 0);
    }

    public async ValueTask<IUploadSession> BeginUploadAsync(string path, long size, Precondition precondition, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        if (size <= SinglePutThreshold)
        {
            return new SinglePutSession(this, path, precondition);
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, ObjectUri(path, "uploads"));
        using HttpResponseMessage resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        await EnsureOkAsync(resp, "CreateMultipartUpload", path, cancellationToken).ConfigureAwait(false);
        XElement root = await ReadXmlAsync(resp, cancellationToken).ConfigureAwait(false);
        string uploadId = Child(root, "UploadId") ?? throw new InvalidDataException("CreateMultipartUpload returned no UploadId.");
        return new MultipartSession(this, path, uploadId, precondition, new SortedDictionary<int, (string, long)>());
    }

    public async ValueTask<IUploadSession> ResumeUploadAsync(string path, string resumeToken, CancellationToken cancellationToken)
    {
        if (!TryParseResumeToken(resumeToken, out string uploadId, out Precondition precondition))
        {
            throw new ArgumentException("Not an S3 multipart resume token.", nameof(resumeToken));
        }

        // Parts the server already holds keep their ETags; the caller sends the rest.
        var parts = new SortedDictionary<int, (string ETag, long Size)>();
        string? marker = null;
        do
        {
            string q = "uploadId=" + Uri.EscapeDataString(uploadId) + (marker is null ? string.Empty : "&part-number-marker=" + marker);
            using var req = new HttpRequestMessage(HttpMethod.Get, ObjectUri(path, q));
            using HttpResponseMessage resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            await EnsureOkAsync(resp, "ListParts", path, cancellationToken).ConfigureAwait(false);
            XElement root = await ReadXmlAsync(resp, cancellationToken).ConfigureAwait(false);
            foreach (XElement p in root.Elements().Where(e => e.Name.LocalName == "Part"))
            {
                if (int.TryParse(Child(p, "PartNumber"), NumberStyles.None, CultureInfo.InvariantCulture, out int n) && Child(p, "ETag") is { } etag)
                {
                    long.TryParse(Child(p, "Size"), NumberStyles.None, CultureInfo.InvariantCulture, out long partSize);
                    parts[n] = (etag, partSize);
                }
            }
            marker = string.Equals(Child(root, "IsTruncated"), "true", StringComparison.OrdinalIgnoreCase) ? Child(root, "NextPartNumberMarker") : null;
        }
        while (marker is not null);

        return new MultipartSession(this, path, uploadId, precondition, parts);
    }

    public async ValueTask<RemoteVersion> RenameAsync(string fromPath, string toPath, Precondition precondition, CancellationToken cancellationToken)
    {
        using var copy = new HttpRequestMessage(HttpMethod.Put, ObjectUri(toPath));
        copy.Headers.TryAddWithoutValidation("x-amz-copy-source", CopySource(fromPath));
        if (precondition.Kind == PreconditionKind.MustMatch)
        {
            copy.Headers.TryAddWithoutValidation("x-amz-copy-source-if-match", precondition.Expected.Value);
        }
        // Never copy over an object that already exists at the destination.
        copy.Headers.TryAddWithoutValidation("If-None-Match", "*");
        using HttpResponseMessage resp = await _http.SendAsync(copy, cancellationToken).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            RemoteVersion? src = await StatAsync(fromPath, cancellationToken).ConfigureAwait(false);
            RemoteVersion? dst = await StatAsync(toPath, cancellationToken).ConfigureAwait(false);
            throw dst is not null
                ? new PreconditionFailedException(toPath, dst.Value)
                : new PreconditionFailedException(fromPath, src ?? RemoteVersion.None);
        }
        await EnsureOkAsync(resp, "CopyObject", toPath, cancellationToken).ConfigureAwait(false);
        XElement root = await ReadXmlAsync(resp, cancellationToken).ConfigureAwait(false);
        string etag = Child(root, "ETag") ?? string.Empty;

        RemoteVersion copied = new(etag, precondition.Expected.Size);
        await DeleteAsync(fromPath, precondition, cancellationToken).ConfigureAwait(false);
        return copied;
    }

    public async ValueTask DeleteAsync(string path, Precondition precondition, CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Delete, ObjectUri(path));
        AddPrecondition(req, precondition);
        using HttpResponseMessage resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            throw new PreconditionFailedException(path, await StatAsync(path, cancellationToken).ConfigureAwait(false) ?? RemoteVersion.None);
        }
        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }
        await EnsureOkAsync(resp, "DeleteObject", path, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks that the server refuses a conditional write it should refuse, using a scratch object under the prefix.
    /// Returns false when the server ignored <c>If-None-Match: *</c>, in which case sync must not run against it.
    /// </summary>
    public async Task<bool> VerifyPreconditionSupportAsync(CancellationToken cancellationToken)
    {
        string probe = ProbePrefix + Guid.NewGuid().ToString("N");
        try
        {
            await using (IUploadSession first = await BeginUploadAsync(probe, 1, Precondition.IfAbsent, cancellationToken).ConfigureAwait(false))
            {
                await first.PutPartAsync(1, "1"u8.ToArray(), cancellationToken).ConfigureAwait(false);
                await first.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            await using IUploadSession second = await BeginUploadAsync(probe, 1, Precondition.IfAbsent, cancellationToken).ConfigureAwait(false);
            await second.PutPartAsync(1, "2"u8.ToArray(), cancellationToken).ConfigureAwait(false);
            try
            {
                await second.CommitAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }
            catch (PreconditionFailedException)
            {
                return true;
            }
        }
        finally
        {
            // Also after a failure or a stop. If this fails too, sync ignores the object that stays behind.
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await DeleteAsync(probe, Precondition.Unconditional, limit.Token).ConfigureAwait(false); } catch (Exception) { }
        }
    }

    internal static string BuildResumeToken(string uploadId, Precondition precondition)
        => ResumePrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(
            $"{uploadId}\n{(int)precondition.Kind}\n{precondition.Expected.Value}\n{precondition.Expected.Size.ToString(CultureInfo.InvariantCulture)}"));

    internal static bool TryParseResumeToken(string token, out string uploadId, out Precondition precondition)
    {
        uploadId = string.Empty;
        precondition = Precondition.Unconditional;
        if (token is null || !token.StartsWith(ResumePrefix, StringComparison.Ordinal))
        {
            return false;
        }
        try
        {
            string[] f = Encoding.UTF8.GetString(Convert.FromBase64String(token[ResumePrefix.Length..])).Split('\n');
            if (f.Length != 4 || f[0].Length == 0 || !int.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out int kind) ||
                !Enum.IsDefined((PreconditionKind)kind) || !long.TryParse(f[3], NumberStyles.None, CultureInfo.InvariantCulture, out long size))
            {
                return false;
            }
            uploadId = f[0];
            precondition = new Precondition((PreconditionKind)kind, new RemoteVersion(f[2], size));
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static void AddPrecondition(HttpRequestMessage req, Precondition precondition)
    {
        switch (precondition.Kind)
        {
            case PreconditionKind.MustMatch:
                req.Headers.TryAddWithoutValidation("If-Match", precondition.Expected.Value);
                break;
            case PreconditionKind.MustNotExist:
                req.Headers.TryAddWithoutValidation("If-None-Match", "*");
                break;
        }
    }

    private static void SetBody(HttpRequestMessage req, ReadOnlyMemory<byte> body)
    {
        req.Content = new ReadOnlyMemoryContent(body);
        req.Content.Headers.ContentLength = body.Length;
        req.Headers.TryAddWithoutValidation("x-amz-content-sha256", Convert.ToHexStringLower(SHA256.HashData(body.Span)));
    }

    private async Task<PreconditionFailedException> PreconditionFailureAsync(string path, CancellationToken cancellationToken)
        => new(path, await StatAsync(path, cancellationToken).ConfigureAwait(false) ?? RemoteVersion.None);

    // S3 answers If-Match on an object that is gone with 404 NoSuchKey, not 412.
    private static async Task<bool> IsRefusedAsync(HttpResponseMessage resp, Precondition precondition, CancellationToken cancellationToken)
        => resp.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict ||
           (resp.StatusCode == HttpStatusCode.NotFound && precondition.Kind == PreconditionKind.MustMatch &&
            TryErrorCode(await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)) == "NoSuchKey");

    private static async Task EnsureOkAsync(HttpResponseMessage resp, string operation, string path, CancellationToken cancellationToken)
    {
        if (resp.IsSuccessStatusCode)
        {
            return;
        }
        string body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        int status = resp.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => CloudStatus.STATUS_CLOUD_FILE_ACCESS_DENIED,
            HttpStatusCode.NotFound => CloudStatus.STATUS_CLOUD_FILE_NOT_IN_SYNC,
            _ => CloudStatus.STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE,
        };
        string code = TryErrorCode(body) ?? resp.ReasonPhrase ?? string.Empty;
        throw new CloudStoreException(status, $"S3 {operation} for '{path}' failed: {(int)resp.StatusCode} {code}");
    }

    private static string? TryErrorCode(string body)
    {
        try
        {
            XElement? root = XDocument.Parse(body).Root;
            return root?.Name.LocalName == "Error" ? Child(root, "Code") : null;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static async Task<XElement> ReadXmlAsync(HttpResponseMessage resp, CancellationToken cancellationToken)
    {
        await using Stream s = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var reader = XmlReader.Create(s, settings);
        return XDocument.Load(reader).Root ?? throw new InvalidDataException("S3 returned an empty XML document.");
    }

    private static string? Child(XElement e, string name) => e.Elements().FirstOrDefault(c => c.Name.LocalName == name)?.Value;

    public void Dispose()
    {
        if (_ownsClient)
        {
            _http.Dispose();
        }
    }

    /// <summary>
    /// Small objects: parts are sent as one conditional PUT on commit. A lone part 1 is kept by reference, not
    /// copied, so its memory must stay unchanged until <see cref="CommitAsync"/> returns; further parts are copied.
    /// </summary>
    private sealed class SinglePutSession(S3MutableStore owner, string path, Precondition precondition) : IUploadSession
    {
        private readonly SortedDictionary<int, ReadOnlyMemory<byte>> _parts = [];

        public string ResumeToken => string.Empty; // nothing is on the server until commit, so there is nothing to resume

        public ValueTask PutPartAsync(int partNumber, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(partNumber, 1);
            lock (_parts)
            {
                // The common case is one part: keep it as is. Several parts are copied so the caller may reuse buffers.
                if (_parts.Count == 0 && partNumber == 1)
                {
                    _parts[partNumber] = data;
                }
                else
                {
                    if (_parts.TryGetValue(1, out ReadOnlyMemory<byte> first) && partNumber != 1)
                    {
                        _parts[1] = first.ToArray();
                    }
                    _parts[partNumber] = data.ToArray();
                }
            }
            return ValueTask.CompletedTask;
        }

        public async ValueTask<RemoteVersion> CommitAsync(CancellationToken cancellationToken)
        {
            ReadOnlyMemory<byte> body;
            lock (_parts)
            {
                body = _parts.Count == 1
                    ? _parts.Values.First()
                    : _parts.Values.SelectMany(p => p.ToArray()).ToArray();
            }
            using var req = new HttpRequestMessage(HttpMethod.Put, owner.ObjectUri(path));
            SetBody(req, body);
            AddPrecondition(req, precondition);
            using HttpResponseMessage resp = await owner._http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (await IsRefusedAsync(resp, precondition, cancellationToken).ConfigureAwait(false))
            {
                throw await owner.PreconditionFailureAsync(path, cancellationToken).ConfigureAwait(false);
            }
            await EnsureOkAsync(resp, "PutObject", path, cancellationToken).ConfigureAwait(false);
            return new RemoteVersion(resp.Headers.ETag?.Tag ?? string.Empty, body.Length);
        }

        public ValueTask AbortAsync(CancellationToken cancellationToken)
        {
            lock (_parts)
            {
                _parts.Clear();
            }
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Large objects: one UploadPart request per part, completed under the precondition.</summary>
    private sealed class MultipartSession(
        S3MutableStore owner,
        string path,
        string uploadId,
        Precondition precondition,
        SortedDictionary<int, (string ETag, long Size)> parts) : IUploadSession
    {
        public string ResumeToken { get; } = BuildResumeToken(uploadId, precondition);

        public IReadOnlyCollection<int> CompletedParts
        {
            get { lock (parts) { return [.. parts.Keys]; } }
        }

        public async ValueTask PutPartAsync(int partNumber, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(partNumber, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(partNumber, 10_000);
            string q = $"partNumber={partNumber.ToString(CultureInfo.InvariantCulture)}&uploadId={Uri.EscapeDataString(uploadId)}";
            using var req = new HttpRequestMessage(HttpMethod.Put, owner.ObjectUri(path, q));
            SetBody(req, data);
            using HttpResponseMessage resp = await owner._http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            await EnsureOkAsync(resp, "UploadPart", path, cancellationToken).ConfigureAwait(false);
            string etag = resp.Headers.ETag?.Tag ?? throw new InvalidDataException($"UploadPart {partNumber} returned no ETag.");
            lock (parts)
            {
                parts[partNumber] = (etag, data.Length);
            }
        }

        public async ValueTask<RemoteVersion> CommitAsync(CancellationToken cancellationToken)
        {
            var xml = new StringBuilder("<CompleteMultipartUpload>");
            long total = 0;
            lock (parts)
            {
                if (parts.Count == 0)
                {
                    throw new InvalidOperationException("A multipart upload needs at least one part.");
                }
                foreach ((int n, (string etag, long size)) in parts)
                {
                    total += size;
                    xml.Append("<Part><PartNumber>").Append(n.ToString(CultureInfo.InvariantCulture)).Append("</PartNumber><ETag>")
                       .Append(System.Security.SecurityElement.Escape(etag)).Append("</ETag></Part>");
                }
            }
            xml.Append("</CompleteMultipartUpload>");
            byte[] body = Encoding.UTF8.GetBytes(xml.ToString());

            using var req = new HttpRequestMessage(HttpMethod.Post, owner.ObjectUri(path, "uploadId=" + Uri.EscapeDataString(uploadId)));
            SetBody(req, body);
            AddPrecondition(req, precondition);
            using HttpResponseMessage resp = await owner._http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (await IsRefusedAsync(resp, precondition, cancellationToken).ConfigureAwait(false))
            {
                throw await owner.PreconditionFailureAsync(path, cancellationToken).ConfigureAwait(false);
            }
            await EnsureOkAsync(resp, "CompleteMultipartUpload", path, cancellationToken).ConfigureAwait(false);

            // S3 can answer 200 OK and still report an error in the body.
            XElement root = await ReadXmlAsync(resp, cancellationToken).ConfigureAwait(false);
            if (root.Name.LocalName == "Error")
            {
                string code = Child(root, "Code") ?? "unknown";
                if (code is "PreconditionFailed" or "ConditionalRequestConflict")
                {
                    throw await owner.PreconditionFailureAsync(path, cancellationToken).ConfigureAwait(false);
                }
                throw new CloudStoreException(CloudStatus.STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE, $"S3 CompleteMultipartUpload for '{path}' failed: {code}");
            }
            return new RemoteVersion(Child(root, "ETag") ?? string.Empty, total);
        }

        public async ValueTask AbortAsync(CancellationToken cancellationToken)
        {
            using var req = new HttpRequestMessage(HttpMethod.Delete, owner.ObjectUri(path, "uploadId=" + Uri.EscapeDataString(uploadId)));
            using HttpResponseMessage resp = await owner._http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (resp.StatusCode != HttpStatusCode.NotFound)
            {
                await EnsureOkAsync(resp, "AbortMultipartUpload", path, cancellationToken).ConfigureAwait(false);
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
