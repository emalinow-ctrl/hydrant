using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Hydrant.Core;

/// <summary>Minimal AWS Signature Version 4 implementation (HMAC-SHA256) with no SDK dependency.</summary>
public static class AwsSigV4
{
    public const string EmptyPayloadSha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    public static string ComputeAuthorization(
        string method,
        string canonicalUri,
        string canonicalQuery,
        SortedDictionary<string, string> lowerCaseHeaders,
        string payloadHash,
        string accessKey,
        string secretKey,
        string region,
        string service,
        DateTimeOffset time)
    {
        string amzDate = time.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        string date = amzDate[..8];

        var canonicalHeaders = new StringBuilder();
        foreach (var (k, v) in lowerCaseHeaders)
        {
            canonicalHeaders.Append(k).Append(':').Append(v.Trim()).Append('\n');
        }
        string signedHeaders = string.Join(';', lowerCaseHeaders.Keys);

        string canonicalRequest = string.Join('\n', method, canonicalUri, canonicalQuery, canonicalHeaders.ToString(), signedHeaders, payloadHash);
        string scope = $"{date}/{region}/{service}/aws4_request";
        string stringToSign = string.Join('\n', "AWS4-HMAC-SHA256", amzDate, scope, HexSha256(canonicalRequest));

        byte[] kDate = Hmac(Encoding.UTF8.GetBytes("AWS4" + secretKey), date);
        byte[] kRegion = Hmac(kDate, region);
        byte[] kService = Hmac(kRegion, service);
        byte[] kSigning = Hmac(kService, "aws4_request");
        string signature = Convert.ToHexStringLower(Hmac(kSigning, stringToSign));

        return $"AWS4-HMAC-SHA256 Credential={accessKey}/{scope}, SignedHeaders={signedHeaders}, Signature={signature}";
    }

    internal static string HexSha256(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));

    private static byte[] Hmac(byte[] key, string data) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));

    public static string CanonicalQuery(string? rawQuery)
    {
        if (string.IsNullOrEmpty(rawQuery))
        {
            return string.Empty;
        }
        var pairs = new List<(string K, string V)>();
        foreach (string part in rawQuery.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            string k = Uri.UnescapeDataString(eq < 0 ? part : part[..eq]);
            string v = eq < 0 ? string.Empty : Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
            pairs.Add((Uri.EscapeDataString(k), Uri.EscapeDataString(v)));
        }
        pairs.Sort((a, b) => string.CompareOrdinal(a.K, b.K) is var c && c != 0 ? c : string.CompareOrdinal(a.V, b.V));
        return string.Join('&', pairs.Select(p => $"{p.K}={p.V}"));
    }
}

/// <summary>Signs every outgoing request with SigV4 using the S3 service.</summary>
public sealed class SigV4Handler(
    HttpMessageHandler inner,
    string accessKey,
    string secretKey,
    string region,
    string? sessionToken = null,
    Func<DateTimeOffset>? clock = null) : DelegatingHandler(inner)
{
    // Write preconditions and copy sources are signed when a request sets them, so they cannot be altered in transit.
    private static readonly string[] SignedIfPresent =
    [
        "if-match",
        "if-none-match",
        "x-amz-copy-source",
        "x-amz-copy-source-if-match",
    ];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        DateTimeOffset now = (clock ?? (() => DateTimeOffset.UtcNow))();
        Uri uri = request.RequestUri!;
        string host = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        string amzDate = now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

        // A request with a body carries its own payload hash (set by the caller); every other request signs the empty hash.
        string payloadHash = request.Headers.TryGetValues("x-amz-content-sha256", out IEnumerable<string>? given)
            ? given.First()
            : AwsSigV4.EmptyPayloadSha256;

        var headers = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["host"] = host,
            ["x-amz-content-sha256"] = payloadHash,
            ["x-amz-date"] = amzDate,
        };
        if (request.Headers.Range is { } range)
        {
            headers["range"] = range.ToString();
        }
        foreach (string name in SignedIfPresent)
        {
            if (request.Headers.TryGetValues(name, out IEnumerable<string>? values))
            {
                headers[name] = string.Join(',', values);
            }
        }
        if (!string.IsNullOrEmpty(sessionToken))
        {
            headers["x-amz-security-token"] = sessionToken;
        }

        string auth = AwsSigV4.ComputeAuthorization(
            request.Method.Method,
            uri.AbsolutePath,
            AwsSigV4.CanonicalQuery(uri.Query),
            headers,
            payloadHash,
            accessKey,
            secretKey,
            region,
            "s3",
            now);

        request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        if (!request.Headers.Contains("x-amz-content-sha256"))
        {
            request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHash);
        }
        if (!string.IsNullOrEmpty(sessionToken))
        {
            request.Headers.TryAddWithoutValidation("x-amz-security-token", sessionToken);
        }
        request.Headers.Authorization = new AuthenticationHeaderValue("AWS4-HMAC-SHA256", auth["AWS4-HMAC-SHA256 ".Length..]);
        return base.SendAsync(request, cancellationToken);
    }
}

public static class S3Mount
{
    /// <summary>Lists a bucket (path-style) and returns an HTTP-range store whose requests are SigV4-signed.</summary>
    public static async Task<HttpRangeBlobStore> OpenAsync(
        Uri endpoint,
        string bucket,
        string prefix,
        string region,
        string accessKey,
        string secretKey,
        string? sessionToken = null,
        HttpMessageHandler? innerHandler = null,
        CancellationToken cancellationToken = default,
        HttpClientMode clientMode = HttpClientMode.Sockets)
    {
        HttpClientMode effectiveMode = clientMode == HttpClientMode.Raw ? HttpClientMode.Sockets : clientMode;
        var signing = new SigV4Handler(
            innerHandler ?? HttpRangeBlobStore.CreateDefaultSocketsHandler(effectiveMode),
            accessKey, secretKey, region, sessionToken);
        var client = new HttpClient(signing) { Timeout = TimeSpan.FromSeconds(60) };
        HttpRangeBlobStore.ConfigureHttpVersion(client, effectiveMode);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Hydrant/0.9.0 (+https://github.com/emalinow-ctrl/hydrant)");

        try
        {
            var entries = new List<RemoteHttpResolvedEntry>();
            string? token = null;
            do
            {
                var query = new StringBuilder("list-type=2");
                if (!string.IsNullOrEmpty(prefix))
                {
                    query.Append("&prefix=").Append(Uri.EscapeDataString(prefix));
                }
                if (token is not null)
                {
                    query.Append("&continuation-token=").Append(Uri.EscapeDataString(token));
                }
                var listUri = new Uri(endpoint, $"/{Uri.EscapeDataString(bucket)}?{query}");
                using HttpResponseMessage resp = await client.GetAsync(listUri, cancellationToken).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    throw new InvalidOperationException($"S3 ListObjectsV2 failed: {(int)resp.StatusCode} {resp.ReasonPhrase}");
                }
                await using Stream xml = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                token = ParseListPage(xml, bucket, prefix, endpoint, entries);
            }
            while (token is not null);

            if (entries.Count == 0)
            {
                throw new InvalidDataException($"S3 bucket '{bucket}' with prefix '{prefix}' contains no objects.");
            }
            return HttpRangeBlobStore.FromResolved(client, true, entries, effectiveMode);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>The id a placeholder carries for one version of one object. Sync computes the same one for new versions.</summary>
    internal static string ContentId(string bucket, string key, long size, string? etag)
        => HttpRangeBlobStore.ComputeSyntheticId($"s3:{bucket}:{key}:{size}:{etag}");

    internal static string? ParseListPage(Stream xml, string bucket, string prefix, Uri endpoint, List<RemoteHttpResolvedEntry> entries)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var reader = XmlReader.Create(xml, settings);
        XDocument doc = XDocument.Load(reader);
        XElement? root = doc.Root;
        if (root is null)
        {
            return null;
        }

        bool truncated = string.Equals(
            root.Elements().FirstOrDefault(e => e.Name.LocalName == "IsTruncated")?.Value,
            "true",
            StringComparison.OrdinalIgnoreCase);
        string? next = root.Elements().FirstOrDefault(e => e.Name.LocalName == "NextContinuationToken")?.Value;

        foreach (XElement item in root.Elements().Where(e => e.Name.LocalName == "Contents"))
        {
            string? key = item.Elements().FirstOrDefault(e => e.Name.LocalName == "Key")?.Value;
            if (string.IsNullOrEmpty(key) || key.EndsWith('/'))
            {
                continue;
            }
            if (!string.IsNullOrEmpty(prefix) && !key.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            string sizeRaw = item.Elements().FirstOrDefault(e => e.Name.LocalName == "Size")?.Value ?? "0";
            if (!long.TryParse(sizeRaw, NumberStyles.None, CultureInfo.InvariantCulture, out long size))
            {
                throw new InvalidDataException($"S3 listing has an invalid size '{sizeRaw}' for key '{key}'.");
            }
            string? etag = item.Elements().FirstOrDefault(e => e.Name.LocalName == "ETag")?.Value;

            string rel = string.IsNullOrEmpty(prefix) ? key.TrimStart('/') : key[prefix.Length..].TrimStart('/');
            if (rel.Length == 0 || rel.StartsWith(S3MutableStore.ProbePrefix, StringComparison.Ordinal))
            {
                continue;
            }

            string encodedKey = string.Join('/', key.Split('/').Select(Uri.EscapeDataString));
            var url = new Uri(endpoint, $"/{Uri.EscapeDataString(bucket)}/{encodedKey}");
            string id = ContentId(bucket, key, size, etag);
            entries.Add(new RemoteHttpResolvedEntry(id, HttpRangeBlobStore.NormalizeRelativePath(rel), url, size, StrongETag: null));
        }

        return truncated ? next : null;
    }
}
