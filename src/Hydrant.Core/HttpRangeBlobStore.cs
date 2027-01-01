using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hydrant.Core;

public sealed class RemoteHttpManifest
{
    public List<RemoteHttpEntrySpec> Files { get; set; } = [];
}

public sealed class RemoteHttpEntrySpec
{
    public string RelativePath { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public long? Size { get; set; }
    public string? ETag { get; set; }
}

public sealed class HuggingFaceTreeItem
{
    public string Type { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public long Size { get; set; }
    public string? Oid { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true)]
[JsonSerializable(typeof(RemoteHttpManifest))]
[JsonSerializable(typeof(RemoteHttpEntrySpec))]
[JsonSerializable(typeof(List<HuggingFaceTreeItem>))]
public sealed partial class RemoteHttpJsonContext : JsonSerializerContext
{
}

public sealed record RemoteHttpResolvedEntry(
    string IdHex,
    string RelativePath,
    Uri Url,
    long Size,
    string? StrongETag);

public enum HttpClientMode
{
    Raw,
    Sockets,
    Http2,
    Http3,
    Http3Exact,
}

/// <summary>
/// Zero-dependency NativeAOT HTTP 206 Partial Content backend implementing <see cref="IBlobStore"/>.
/// Supports direct single-file URLs, JSON URL manifests, and instant HuggingFace Hub repository mounts
/// with ETag consistency checks and exponential backoff on transient 429/5xx failures.
/// </summary>
public sealed class HttpRangeBlobStore : IBlobStore, IDisposable
{
    private readonly IHttpTransport _transport;
    private readonly HttpClient? _ownedHttp;
    private readonly FrozenDictionary<string, RemoteHttpResolvedEntry> _entries;
    private readonly ConcurrentDictionary<string, RemoteHttpResolvedEntry> _added = new(StringComparer.OrdinalIgnoreCase);

    public StoreManifest Manifest { get; }
    public HttpClientMode ClientMode => _transport.Mode;
    public Version? LastNegotiatedVersion => _transport.LastNegotiatedVersion;

    private HttpRangeBlobStore(
        HttpClient http,
        bool ownsClient,
        IReadOnlyList<RemoteHttpResolvedEntry> entries,
        int maxRetries = 3,
        RawHttpRangeClient? rawClient = null,
        HttpClientMode clientMode = HttpClientMode.Sockets)
        : this(
            rawClient is not null
                ? new RawHttpTransport(rawClient, maxRetries)
                : new SocketsHttpTransport(http, clientMode, ownsClient: false, maxRetries),
            ownsClient ? http : null,
            entries)
    {
    }

    private HttpRangeBlobStore(
        IHttpTransport transport,
        HttpClient? ownedHttp,
        IReadOnlyList<RemoteHttpResolvedEntry> entries)
    {
        _transport = transport;
        _ownedHttp = ownedHttp;
        _entries = entries.ToFrozenDictionary(e => e.IdHex, StringComparer.OrdinalIgnoreCase);
        if (entries.Count > 0)
        {
            _transport.WarmUp(entries[0].Url);
        }

        long nowTicks = DateTime.UtcNow.Ticks;
        Manifest = new StoreManifest
        {
            CreatedUtc = DateTimeOffset.UtcNow,
            Files = entries.Select(e => new StoreManifestEntry
            {
                RelativePath = e.RelativePath,
                Size = e.Size,
                Sha256Hex = e.IdHex,
                LastWriteUtcTicks = nowTicks,
            }).ToList(),
        };
    }

    /// <summary>Makes a blob that appeared after the store was opened readable, or replaces what is known about one.</summary>
    public void AddEntry(RemoteHttpResolvedEntry entry) => _added[entry.IdHex] = entry;

    public static HttpClientMode ParseHttpClientMode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return HttpClientMode.Raw;
        }
        return value.Trim().ToLowerInvariant() switch
        {
            "raw" => HttpClientMode.Raw,
            "default" or "sockets" or "http1" or "h1" => HttpClientMode.Sockets,
            "http2" or "h2" => HttpClientMode.Http2,
            "http3" or "h3" or "quic" => HttpClientMode.Http3,
            "http3-exact" or "h3-exact" or "quic-exact" => HttpClientMode.Http3Exact,
            _ => throw new ArgumentException(
                $"Unknown --http-client value '{value}'. Expected: raw, sockets, http2, http3, or http3-exact."),
        };
    }

    /// <summary>
    /// Builds a store over an existing transport. The store takes ownership of
    /// <paramref name="transport"/> and disposes it.
    /// </summary>
    public static HttpRangeBlobStore FromTransport(
        IHttpTransport transport,
        IReadOnlyList<RemoteHttpResolvedEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(transport);
        return new HttpRangeBlobStore(transport, ownedHttp: null, entries);
    }

    public static HttpRangeBlobStore FromResolved(
        HttpClient client,
        bool ownsClient,
        IReadOnlyList<RemoteHttpResolvedEntry> entries,
        HttpClientMode clientMode = HttpClientMode.Sockets)
        => new(client, ownsClient, entries, clientMode: clientMode);

    public static HttpRangeBlobStore FromResolved(
        IReadOnlyList<RemoteHttpResolvedEntry> entries,
        string? bearerToken = null,
        bool useRawClient = true)
        => FromResolved(entries, bearerToken, useRawClient ? HttpClientMode.Raw : HttpClientMode.Sockets);

    public static HttpRangeBlobStore FromResolved(
        IReadOnlyList<RemoteHttpResolvedEntry> entries,
        string? bearerToken,
        HttpClientMode clientMode)
    {
        HttpClient client = CreateDefaultHttpClient(bearerToken, mode: clientMode);
        RawHttpRangeClient? raw = clientMode == HttpClientMode.Raw ? new RawHttpRangeClient(bearerToken) : null;
        return new HttpRangeBlobStore(client, ownsClient: true, entries, maxRetries: 3, rawClient: raw, clientMode: clientMode);
    }

    public static SocketsHttpHandler CreateDefaultSocketsHandler(HttpClientMode mode = HttpClientMode.Sockets)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            MaxConnectionsPerServer = 64,
            AllowAutoRedirect = true,
            ConnectCallback = static async (context, ct) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true,
                };
                try
                {
                    await socket.ConnectAsync(context.DnsEndPoint, ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };

        if (mode is HttpClientMode.Http2 or HttpClientMode.Http3 or HttpClientMode.Http3Exact)
        {
            handler.EnableMultipleHttp2Connections = true;
            handler.InitialHttp2StreamWindowSize = 4 * 1024 * 1024;
            handler.KeepAlivePingDelay = TimeSpan.FromSeconds(30);
            handler.KeepAlivePingTimeout = TimeSpan.FromSeconds(10);
            handler.KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests;
        }

        return handler;
    }

    public static HttpClient CreateDefaultHttpClient(
        string? bearerToken = null,
        TimeSpan? timeout = null,
        HttpClientMode mode = HttpClientMode.Sockets)
    {
        var handler = CreateDefaultSocketsHandler(mode);
        var client = new HttpClient(handler)
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(30),
        };
        ConfigureHttpVersion(client, mode);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Hydrant/0.9.0 (+https://github.com/emalinow-ctrl/hydrant)");
        if (!string.IsNullOrWhiteSpace(bearerToken))
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken.Trim());
        }
        return client;
    }

    internal static void ConfigureHttpVersion(HttpClient client, HttpClientMode mode)
    {
        switch (mode)
        {
            case HttpClientMode.Http2:
                client.DefaultRequestVersion = HttpVersion.Version20;
                client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
                break;
            case HttpClientMode.Http3:
                client.DefaultRequestVersion = HttpVersion.Version30;
                client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
                break;
            case HttpClientMode.Http3Exact:
                client.DefaultRequestVersion = HttpVersion.Version30;
                client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact;
                break;
            default:
                client.DefaultRequestVersion = HttpVersion.Version11;
                client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
                break;
        }
    }

    public static async Task<HttpRangeBlobStore> FromSingleUrlAsync(
        Uri url,
        string? relativePath = null,
        HttpClient? httpClient = null,
        string? bearerToken = null,
        CancellationToken cancellationToken = default,
        bool useRawHttp = false,
        HttpClientMode? clientMode = null)
    {
        HttpClientMode effectiveMode = clientMode ?? (useRawHttp ? HttpClientMode.Raw : HttpClientMode.Sockets);
        bool owns = httpClient is null;
        HttpClient client = httpClient ?? CreateDefaultHttpClient(bearerToken, mode: effectiveMode);
        try
        {
            (long size, string? etag) = await ProbeRemoteLengthAndETagAsync(client, url, cancellationToken).ConfigureAwait(false);
            string rel = string.IsNullOrWhiteSpace(relativePath) ? InferFileName(url) : NormalizeRelativePath(relativePath);
            string idHex = ComputeSyntheticId($"http:{url}:{size}:{etag}");
            var entry = new RemoteHttpResolvedEntry(idHex, rel, url, size, NormalizeStrongETag(etag));
            return new HttpRangeBlobStore(
                client,
                owns,
                [entry],
                rawClient: effectiveMode == HttpClientMode.Raw ? new RawHttpRangeClient(bearerToken) : null,
                clientMode: effectiveMode);
        }
        catch
        {
            if (owns) client.Dispose();
            throw;
        }
    }

    public static async Task<HttpRangeBlobStore> FromManifestJsonAsync(
        string json,
        HttpClient? httpClient = null,
        string? bearerToken = null,
        CancellationToken cancellationToken = default,
        bool useRawHttp = false,
        HttpClientMode? clientMode = null)
    {
        RemoteHttpManifest spec = JsonSerializer.Deserialize(json, RemoteHttpJsonContext.Default.RemoteHttpManifest)
            ?? throw new InvalidDataException("Failed to deserialize HTTP mount manifest JSON.");
        if (spec.Files.Count == 0)
        {
            throw new InvalidDataException("HTTP mount manifest contains zero files.");
        }

        HttpClientMode effectiveMode = clientMode ?? (useRawHttp ? HttpClientMode.Raw : HttpClientMode.Sockets);
        bool owns = httpClient is null;
        HttpClient client = httpClient ?? CreateDefaultHttpClient(bearerToken, mode: effectiveMode);
        try
        {
            Task<RemoteHttpResolvedEntry>[] probeTasks = new Task<RemoteHttpResolvedEntry>[spec.Files.Count];
            for (int i = 0; i < spec.Files.Count; i++)
            {
                RemoteHttpEntrySpec item = spec.Files[i];
                if (string.IsNullOrWhiteSpace(item.Url))
                {
                    throw new InvalidDataException($"Manifest entry '{item.RelativePath}' is missing a URL.");
                }
                var uri = new Uri(item.Url, UriKind.Absolute);
                probeTasks[i] = ResolveManifestEntryAsync(client, item, uri, cancellationToken);
            }

            RemoteHttpResolvedEntry[] resolved = await Task.WhenAll(probeTasks).ConfigureAwait(false);
            return new HttpRangeBlobStore(
                client,
                owns,
                resolved,
                rawClient: effectiveMode == HttpClientMode.Raw ? new RawHttpRangeClient(bearerToken) : null,
                clientMode: effectiveMode);
        }
        catch
        {
            if (owns) client.Dispose();
            throw;
        }
    }

    private static async Task<RemoteHttpResolvedEntry> ResolveManifestEntryAsync(
        HttpClient client,
        RemoteHttpEntrySpec item,
        Uri uri,
        CancellationToken cancellationToken)
    {
        long size;
        string? etag = item.ETag;
        if (item.Size is { } explicitSize && explicitSize >= 0)
        {
            size = explicitSize;
        }
        else
        {
            (size, string? probedETag) = await ProbeRemoteLengthAndETagAsync(client, uri, cancellationToken).ConfigureAwait(false);
            etag ??= probedETag;
        }

        string rel = string.IsNullOrWhiteSpace(item.RelativePath)
            ? InferFileName(uri)
            : NormalizeRelativePath(item.RelativePath);
        string idHex = ComputeSyntheticId($"http:{uri}:{size}:{etag}:{rel}");
        return new RemoteHttpResolvedEntry(idHex, rel, uri, size, NormalizeStrongETag(etag));
    }

    public static async Task<HttpRangeBlobStore> FromHuggingFaceRepoAsync(
        string repoId,
        string repoType = "model",
        string revision = "main",
        string? bearerToken = null,
        Uri? baseEndpoint = null,
        HttpClient? httpClient = null,
        CancellationToken cancellationToken = default,
        HttpClientMode clientMode = HttpClientMode.Sockets)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoId);
        string cleanRepo = repoId.Trim().Trim('/');
        string cleanRev = string.IsNullOrWhiteSpace(revision) ? "main" : revision.Trim();
        bool isDataset = string.Equals(repoType, "dataset", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(repoType, "datasets", StringComparison.OrdinalIgnoreCase);

        Uri root = baseEndpoint ?? new Uri("https://huggingface.co/");
        string apiKind = isDataset ? "datasets" : "models";
        var treeUri = new Uri(root, $"api/{apiKind}/{cleanRepo}/tree/{Uri.EscapeDataString(cleanRev)}?recursive=true");

        bool owns = httpClient is null;
        string? effectiveToken = bearerToken ?? Environment.GetEnvironmentVariable("HF_TOKEN");
        HttpClient client = httpClient ?? CreateDefaultHttpClient(effectiveToken, mode: clientMode);
        try
        {
            using var resp = await client.GetAsync(treeUri, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"HuggingFace tree query failed for '{cleanRepo}' ({(int)resp.StatusCode} {resp.ReasonPhrase}).");
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            List<HuggingFaceTreeItem> items = await JsonSerializer.DeserializeAsync(
                stream,
                RemoteHttpJsonContext.Default.ListHuggingFaceTreeItem,
                cancellationToken).ConfigureAwait(false) ?? [];

            string resolvePrefix = isDataset
                ? $"datasets/{cleanRepo}/resolve/{Uri.EscapeDataString(cleanRev)}/"
                : $"{cleanRepo}/resolve/{Uri.EscapeDataString(cleanRev)}/";

            var resolved = new List<RemoteHttpResolvedEntry>(items.Count);
            foreach (var item in items)
            {
                if (!string.Equals(item.Type, "file", StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(item.Path))
                {
                    continue;
                }

                string rel = NormalizeRelativePath(item.Path);
                string escapedRel = string.Join('/', rel.Split('/').Select(Uri.EscapeDataString));
                var fileUri = new Uri(root, resolvePrefix + escapedRel);
                string idHex = ComputeSyntheticId($"hf:{cleanRepo}:{cleanRev}:{rel}:{item.Size}:{item.Oid}");
                resolved.Add(new RemoteHttpResolvedEntry(idHex, rel, fileUri, Math.Max(0, item.Size), StrongETag: null));
            }

            if (resolved.Count == 0)
            {
                throw new InvalidDataException($"HuggingFace repository '{cleanRepo}' returned zero files.");
            }

            return new HttpRangeBlobStore(
                client,
                owns,
                resolved,
                rawClient: clientMode == HttpClientMode.Raw ? new RawHttpRangeClient(effectiveToken) : null,
                clientMode: clientMode);
        }
        catch
        {
            if (owns) client.Dispose();
            throw;
        }
    }

    public async ValueTask<byte[]> ReadRangeAsync(
        string sha256Hex,
        long offset,
        int length,
        CancellationToken cancellationToken)
    {
        if (length <= 0)
        {
            return [];
        }
        byte[] buffer = new byte[length];
        int read = await ReadRangeAsync(sha256Hex, offset, buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
        if (read == 0)
        {
            return [];
        }
        if (read != buffer.Length)
        {
            Array.Resize(ref buffer, read);
        }
        return buffer;
    }

    public ValueTask<int> ReadRangeAsync(
        string sha256Hex,
        long offset,
        Memory<byte> destination,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (destination.IsEmpty)
        {
            return ValueTask.FromResult(0);
        }

        if (!_added.TryGetValue(sha256Hex, out RemoteHttpResolvedEntry? entry) && !_entries.TryGetValue(sha256Hex, out entry))
        {
            throw new CloudStoreException(
                CloudStatus.STATUS_CLOUD_FILE_NOT_IN_SYNC,
                $"Unknown remote blob identity '{sha256Hex}'.");
        }

        if (offset >= entry.Size || entry.Size == 0)
        {
            return ValueTask.FromResult(0);
        }

        int toRead = (int)Math.Min(destination.Length, entry.Size - offset);
        return _transport.ReadRangeAsync(entry.Url, offset, destination[..toRead], entry.StrongETag, cancellationToken);
    }

    internal static async Task<(long Size, string? ETag)> ProbeRemoteLengthAndETagAsync(
        HttpClient client,
        Uri url,
        CancellationToken cancellationToken)
    {
        // 1. Try HEAD first when supported
        try
        {
            using var headReq = new HttpRequestMessage(HttpMethod.Head, url)
            {
                Version = client.DefaultRequestVersion,
                VersionPolicy = client.DefaultVersionPolicy,
            };
            using var headResp = await client.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (headResp.IsSuccessStatusCode && headResp.Content.Headers.ContentLength is { } headLen && headLen >= 0)
            {
                string? etag = headResp.Headers.ETag?.ToString();
                // Verify Range support via bytes=0-0 if non-empty, since some servers return 200 on HEAD without Range support
                if (headLen == 0 || headResp.Headers.AcceptRanges.Contains("bytes"))
                {
                    return (headLen, etag);
                }
            }
        }
        catch (HttpRequestException)
        {
            // Fall through to GET Range: bytes=0-0 probe
        }

        // 2. Fallback / Range support check via GET Range: bytes=0-0
        using var rangeReq = new HttpRequestMessage(HttpMethod.Get, url)
        {
            Version = client.DefaultRequestVersion,
            VersionPolicy = client.DefaultVersionPolicy,
        };
        rangeReq.Headers.Range = new RangeHeaderValue(0, 0);
        using var rangeResp = await client.SendAsync(rangeReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (rangeResp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable &&
            rangeResp.Content.Headers.ContentRange?.Length == 0)
        {
            return (0, rangeResp.Headers.ETag?.ToString());
        }

        if (rangeResp.StatusCode == HttpStatusCode.PartialContent &&
            rangeResp.Content.Headers.ContentRange?.Length is { } totalLen)
        {
            return (totalLen, rangeResp.Headers.ETag?.ToString());
        }

        if (rangeResp.StatusCode == HttpStatusCode.OK &&
            rangeResp.Content.Headers.ContentLength == 0)
        {
            return (0, rangeResp.Headers.ETag?.ToString());
        }

        throw new InvalidOperationException(
            $"Remote endpoint '{url}' did not return HTTP 206 Partial Content with total length (status={(int)rangeResp.StatusCode}).");
    }

    internal static async Task<int> FetchHttpRangeWithRetriesAsync(
        HttpClient client,
        Uri url,
        long offset,
        Memory<byte> destination,
        string? expectedStrongETag,
        int maxRetries,
        CancellationToken cancellationToken,
        Action<Version>? onVersionNegotiated = null)
    {
        if (destination.IsEmpty)
        {
            return 0;
        }

        long endInclusive = offset + destination.Length - 1;
        int delayMs = 75;

        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url)
                {
                    Version = client.DefaultRequestVersion,
                    VersionPolicy = client.DefaultVersionPolicy,
                };
                req.Headers.Range = new RangeHeaderValue(offset, endInclusive);

                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                onVersionNegotiated?.Invoke(resp.Version);
                if (HttpTimingStamp.Current is { } stamp && stamp.FirstByteTicks == 0)
                {
                    stamp.FirstByteTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                }

                if (resp.StatusCode is HttpStatusCode.TooManyRequests or
                    HttpStatusCode.BadGateway or
                    HttpStatusCode.ServiceUnavailable or
                    HttpStatusCode.GatewayTimeout or
                    HttpStatusCode.InternalServerError)
                {
                    if (attempt < maxRetries)
                    {
                        int wait = GetRetryDelayMs(resp, delayMs);
                        await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                        delayMs = Math.Min(2000, delayMs * 2);
                        continue;
                    }

                    throw new CloudStoreException(
                        CloudStatus.STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE,
                        $"HTTP {(int)resp.StatusCode} fetching range [{offset}..{endInclusive}] from '{url}'.");
                }

                if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    throw new CloudStoreException(
                        CloudStatus.STATUS_CLOUD_FILE_ACCESS_DENIED,
                        $"HTTP {(int)resp.StatusCode} access denied for '{url}'.");
                }

                if (resp.StatusCode is HttpStatusCode.NotFound or
                    HttpStatusCode.Gone or
                    HttpStatusCode.PreconditionFailed or
                    HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    throw new CloudStoreException(
                        CloudStatus.STATUS_CLOUD_FILE_NOT_IN_SYNC,
                        $"HTTP {(int)resp.StatusCode} out-of-sync range [{offset}..{endInclusive}] for '{url}'.");
                }

                if (expectedStrongETag is not null && resp.Headers.ETag is { IsWeak: false } actualETag)
                {
                    if (!string.Equals(actualETag.Tag, expectedStrongETag, StringComparison.Ordinal))
                    {
                        throw new CloudStoreException(
                            CloudStatus.STATUS_CLOUD_FILE_NOT_IN_SYNC,
                            $"Remote ETag changed during hydration ({expectedStrongETag} -> {actualETag.Tag}) for '{url}'.");
                    }
                }

                if (resp.StatusCode != HttpStatusCode.PartialContent)
                {
                    // Only allow 200 OK if offset == 0 and the server returned the exact whole small file.
                    if (resp.StatusCode != HttpStatusCode.OK || offset != 0)
                    {
                        throw new CloudStoreException(
                            CloudStatus.STATUS_CLOUD_FILE_NOT_SUPPORTED,
                            $"Expected HTTP 206 Partial Content for range [{offset}..{endInclusive}] from '{url}', got {(int)resp.StatusCode}.");
                    }
                }
                else if (resp.Content.Headers.ContentRange is { From: long actualFrom } && actualFrom != offset)
                {
                    throw new CloudStoreException(
                        CloudStatus.STATUS_CLOUD_FILE_INVALID_REQUEST,
                        $"Server Content-Range start {actualFrom} did not match requested offset {offset} for '{url}'.");
                }

                await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                int totalRead = 0;
                while (totalRead < destination.Length)
                {
                    int n = await stream.ReadAsync(destination[totalRead..], cancellationToken).ConfigureAwait(false);
                    if (n == 0)
                    {
                        break;
                    }
                    totalRead += n;
                }
                return totalRead;
            }
            catch (CloudStoreException)
            {
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                if (attempt < maxRetries)
                {
                    await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                    delayMs = Math.Min(2000, delayMs * 2);
                    continue;
                }

                int status = ex is TaskCanceledException
                    ? CloudStatus.STATUS_CLOUD_FILE_REQUEST_TIMEOUT
                    : CloudStatus.STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE;
                throw new CloudStoreException(status, $"HTTP range transfer failed for '{url}': {ex.Message}", ex);
            }
        }
    }

    internal static string ComputeSyntheticId(string key)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    internal static string? NormalizeStrongETag(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        string trimmed = raw.Trim();
        if (trimmed.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return trimmed;
    }

    internal static string NormalizeRelativePath(string path)
        => PathSecurity.ValidateAndNormalizeRelativePath(path);

    private static string InferFileName(Uri url)
    {
        string name = Path.GetFileName(Uri.UnescapeDataString(url.AbsolutePath));
        return string.IsNullOrWhiteSpace(name) ? "remote.bin" : NormalizeRelativePath(name);
    }

    private static int GetRetryDelayMs(HttpResponseMessage resp, int fallbackMs)
    {
        if (resp.Headers.RetryAfter?.Delta is { } delta)
        {
            return (int)Math.Clamp(delta.TotalMilliseconds, 25, 5000);
        }
        return fallbackMs;
    }

    public void Dispose()
    {
        _transport.Dispose();
        _ownedHttp?.Dispose();
    }
}
