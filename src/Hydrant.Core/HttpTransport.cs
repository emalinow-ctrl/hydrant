using System.Net;

namespace Hydrant.Core;

/// <summary>
/// Transport plane: moves bytes between Hydrant and one remote HTTP origin.
/// An implementation owns its connections, protocol version and retry policy, so storage
/// backends such as <see cref="HttpRangeBlobStore"/> only describe <em>what</em> to fetch.
/// </summary>
/// <remarks>
/// Implementations must keep the hot path allocation-free: <see cref="ReadRangeAsync"/> fills
/// caller-owned memory and may complete synchronously.
/// </remarks>
public interface IHttpTransport : IDisposable
{
    /// <summary>The <c>--http-client</c> mode this transport implements.</summary>
    HttpClientMode Mode { get; }

    /// <summary>The HTTP version used by the most recent successful request, or null before the first one.</summary>
    Version? LastNegotiatedVersion { get; }

    /// <summary>Optionally opens a connection to <paramref name="url"/> ahead of the first read. May do nothing.</summary>
    void WarmUp(Uri url);

    /// <summary>
    /// Reads <paramref name="destination"/>.Length bytes starting at <paramref name="offset"/> with an HTTP range request.
    /// Returns the number of bytes written, which is less than the length only at end of file.
    /// Throws <see cref="CloudStoreException"/> when the remote ETag no longer matches <paramref name="expectedStrongETag"/>.
    /// </summary>
    ValueTask<int> ReadRangeAsync(
        Uri url,
        long offset,
        Memory<byte> destination,
        string? expectedStrongETag,
        CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="IHttpTransport"/> over <see cref="RawHttpRangeClient"/>: raw-socket HTTP/1.1 keep-alive,
/// zero-copy <c>StreamingConn</c> cursors and parallel read-ahead. Completes synchronously.
/// </summary>
public sealed class RawHttpTransport : IHttpTransport
{
    private readonly RawHttpRangeClient _client;
    private readonly int _maxRetries;
    private volatile Version? _lastNegotiatedVersion;

    public RawHttpTransport(RawHttpRangeClient client, int maxRetries = 3)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
        _maxRetries = Math.Max(0, maxRetries);
    }

    public HttpClientMode Mode => HttpClientMode.Raw;

    public Version? LastNegotiatedVersion => _lastNegotiatedVersion;

    public void WarmUp(Uri url) => _client.WarmUp(url);

    public ValueTask<int> ReadRangeAsync(
        Uri url,
        long offset,
        Memory<byte> destination,
        string? expectedStrongETag,
        CancellationToken cancellationToken)
    {
        _lastNegotiatedVersion = HttpVersion.Version11;
        int got = _client.ReadRange(url, offset, destination.Span, expectedStrongETag, _maxRetries, cancellationToken);
        return ValueTask.FromResult(got);
    }

    public void Dispose() => _client.Dispose();
}

/// <summary>
/// <see cref="IHttpTransport"/> over <see cref="HttpClient"/> and <see cref="SocketsHttpHandler"/>:
/// HTTP/1.1, HTTP/2 or HTTP/3 depending on how the client was configured.
/// Does not dispose the client unless it was told it owns it.
/// </summary>
public sealed class SocketsHttpTransport : IHttpTransport
{
    private readonly HttpClient _http;
    private readonly bool _ownsClient;
    private readonly int _maxRetries;
    private readonly Action<Version> _onVersionNegotiated;
    private volatile Version? _lastNegotiatedVersion;

    public SocketsHttpTransport(HttpClient http, HttpClientMode mode, bool ownsClient = false, int maxRetries = 3)
    {
        ArgumentNullException.ThrowIfNull(http);
        _http = http;
        _ownsClient = ownsClient;
        _maxRetries = Math.Max(0, maxRetries);
        Mode = mode;
        _onVersionNegotiated = v => _lastNegotiatedVersion = v;
    }

    public HttpClientMode Mode { get; }

    public Version? LastNegotiatedVersion => _lastNegotiatedVersion;

    public void WarmUp(Uri url)
    {
    }

    public ValueTask<int> ReadRangeAsync(
        Uri url,
        long offset,
        Memory<byte> destination,
        string? expectedStrongETag,
        CancellationToken cancellationToken)
        => new(HttpRangeBlobStore.FetchHttpRangeWithRetriesAsync(
            _http,
            url,
            offset,
            destination,
            expectedStrongETag,
            _maxRetries,
            cancellationToken,
            _onVersionNegotiated));

    public void Dispose()
    {
        if (_ownsClient)
        {
            _http.Dispose();
        }
    }
}

/// <summary>Which remote a mount command reads from, for choosing its default transport.</summary>
public enum MountSourceKind
{
    Http,
    HuggingFace,
    GoogleDrive,
    S3,
}

/// <summary>
/// The one place that decides which <c>--http-client</c> a mount uses when the user does not pick one.
/// HTTP/2 multiplexes the many parallel cold seeks HuggingFace and S3 mounts see;
/// raw HTTP/1.1 cursors keep the sequential lead for plain HTTP and Google Drive.
/// </summary>
public static class TransportPolicy
{
    public static HttpClientMode DefaultMode(MountSourceKind source) => source switch
    {
        MountSourceKind.HuggingFace or MountSourceKind.S3 => HttpClientMode.Http2,
        _ => HttpClientMode.Raw,
    };

    /// <summary>The <c>--http-client</c> value a command assumes when the option is absent.</summary>
    public static string DefaultOptionValue(MountSourceKind source) => DefaultMode(source) switch
    {
        HttpClientMode.Http2 => "http2",
        _ => "raw",
    };
}
