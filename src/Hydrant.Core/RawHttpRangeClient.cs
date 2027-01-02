using System.Buffers;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace Hydrant.Core;

/// <summary>
/// Minimal, zero-per-request-allocation HTTP/1.1 keep-alive range client built directly on
/// <see cref="Socket"/> (and <see cref="SslStream"/> for HTTPS).
/// Parses response headers with SIMD-vectorized <see cref="ReadOnlySpan{T}"/> scans and reads
/// payload bytes straight into the caller's transfer buffer with no <see cref="HttpRequestMessage"/>,
/// <see cref="HttpResponseMessage"/>, or response stream allocations.
/// </summary>
public sealed class RawHttpRangeClient : IDisposable
{
    /// <summary>Range size of one streaming GET, opened only once a run of reads looks sequential.</summary>
    internal const long StreamWindowBytes = 64L * 1024 * 1024;

    /// <summary>
    /// Extra bytes requested after an isolated 64 KB read. Windows often asks for the next 4 KB
    /// ranges one by one; they are then served from this tail instead of costing a round trip each.
    /// </summary>
    internal const int TailBytes = 64 * 1024;

    /// <summary>Tail after a read at offset 0, where a header read is usually followed by more of the file.</summary>
    internal const int HeadTailBytes = 256 * 1024;

    /// <summary>
    /// Unread response bytes worth receiving and discarding to keep a connection. Above this,
    /// closing the connection and opening another is cheaper.
    /// </summary>
    private const int MaxDrainBytes = HeadTailBytes;

    /// <summary>Reads this large go to the parallel read-ahead instead of a single streaming connection.</summary>
    private const int ReadAheadMinReadBytes = 256 * 1024;

    /// <summary>A run is sequential once this many bytes were read contiguously before the current read.</summary>
    private const long SequentialMinRunBytes = 128 * 1024;

    /// <summary>Time to first byte from which a link counts as distant.</summary>
    private const double WanRttMs = 15.0;

    /// <summary>Receive buffer, and so the most bytes one connection can have in flight.</summary>
    private const int ReceiveWindowBytes = 4 * 1024 * 1024;

    private readonly string? _bearerToken;
    private readonly int _timeoutMs;
    private readonly ConcurrentDictionary<EndpointKey, ConcurrentBag<PooledConn>> _pools = new();
    private readonly ConcurrentDictionary<string, byte[]> _requestPrefixCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Uri> _resolvedRedirects = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _verifiedDirectUrls = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SeqTracker> _seqTrackers = new(StringComparer.Ordinal);
    private long _lastRttTicks;
    private int _warmUpStarted;
    private ManualResetEventSlim? _warmUpGate;
    private EndpointKey _warmUpEndpoint;
    private int _activePrefetchers;
    private long _readAheadLastUse;
    private int _disposed;

    public RawHttpRangeClient(string? bearerToken = null, int timeoutMs = 30_000)
    {
        _bearerToken = string.IsNullOrWhiteSpace(bearerToken) ? null : bearerToken.Trim();
        _timeoutMs = Math.Clamp(timeoutMs, 1000, 300_000);

        // ParallelReadAhead dispatches synchronous blocking Socket.Receive work items onto the
        // ThreadPool; raise min worker threads so concurrent mounts never hit hill-climbing stalls.
        ThreadPool.GetMinThreads(out int curWorker, out int curIo);
        if (curWorker < 64 || curIo < 64)
        {
            ThreadPool.SetMinThreads(Math.Max(curWorker, 64), Math.Max(curIo, 64));
        }
    }

    /// <summary>
    /// Pre-warms a keep-alive socket and cached request prefix for <paramref name="url"/> on a
    /// background thread so the very first 64 KB read skips TCP connect latency.
    /// </summary>
    public void WarmUp(Uri url)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }
        if (Interlocked.Exchange(ref _warmUpStarted, 1) != 0)
        {
            return;
        }
        MountTimeline.MarkWarmUpStart();
        _ = GetOrBuildPrefix(url);
        bool isHttps = string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var endpoint = new EndpointKey(url.Host, url.Port, isHttps);

        // A first read that arrives while the warm-up is still connecting waits for this gate
        // instead of opening a socket of its own, so it never pays more than the rest of the
        // connect that is already under way.
        _warmUpEndpoint = endpoint;
        var gate = new ManualResetEventSlim(false);
        Volatile.Write(ref _warmUpGate, gate);

        // Connection 1: straight into the pool as soon as TCP (and TLS) is up.
        ThreadPool.UnsafeQueueUserWorkItem(
            static state =>
            {
                PooledConn? conn = null;
                try
                {
                    if (Volatile.Read(ref state.Self._disposed) != 0)
                    {
                        return;
                    }
                    conn = state.Self.Connect(state.Endpoint);
                    if (Volatile.Read(ref state.Self._disposed) == 0)
                    {
                        state.Self._pools.GetOrAdd(state.Endpoint, static _ => new ConcurrentBag<PooledConn>()).Add(conn);
                        conn = null;
                        MountTimeline.MarkWarmUpDone();
                    }
                }
                catch
                {
                    // Best-effort warm-up; the first real read will connect normally.
                }
                finally
                {
                    conn?.Dispose();
                    state.Gate.Set();
                }
            },
            (Self: this, Endpoint: endpoint, Gate: gate),
            preferLocal: false);

        // Connection 2: measures the server's time to first byte and the file size with a HEAD,
        // then joins the pool too.
        ThreadPool.UnsafeQueueUserWorkItem(
            static state =>
            {
                if (Volatile.Read(ref state.Self._disposed) != 0)
                {
                    return;
                }
                PooledConn? conn = null;
                try
                {
                    conn = state.Self.Connect(state.Endpoint);
                    // Measure true server TTFB with a zero-body HEAD request so WAN detection
                    // is already calibrated before the very first ReadFile arrives.
                    string hostHeader = state.Url.IsDefaultPort ? state.Url.Host : $"{state.Url.Host}:{state.Url.Port}";
                    string headReq = $"HEAD {state.Url.PathAndQuery} HTTP/1.1\r\nHost: {hostHeader}\r\nConnection: keep-alive\r\nUser-Agent: Hydrant/0.8.0\r\n\r\n";
                    int headLen = Encoding.ASCII.GetBytes(headReq, conn.ReqBuf);
                    long t0 = Stopwatch.GetTimestamp();
                    conn.SendAll(conn.ReqBuf.AsSpan(0, headLen));
                    int filled = 0;
                    int hdrEnd = -1;
                    long t1 = 0;
                    while (hdrEnd < 0 && filled < conn.HdrBuf.Length)
                    {
                        int n = conn.Receive(conn.HdrBuf.AsSpan(filled));
                        if (n <= 0)
                        {
                            conn.Dispose();
                            conn = null;
                            return;
                        }
                        if (t1 == 0) t1 = Stopwatch.GetTimestamp();
                        filled += n;
                        hdrEnd = conn.HdrBuf.AsSpan(0, filled).IndexOf("\r\n\r\n"u8);
                    }
                    if (t1 > t0)
                    {
                        Volatile.Write(ref state.Self._lastRttTicks, t1 - t0);
                    }
                    if (hdrEnd >= 0)
                    {
                        // Cache total file size from HEAD Content-Length so PreLaunchReadAhead
                        // never fires wasted range requests past EOF (e.g. after MP4 moov tail reads).
                        ReadOnlySpan<byte> hdrSpan = conn.HdrBuf.AsSpan(0, hdrEnd);
                        while (!hdrSpan.IsEmpty)
                        {
                            int nl = hdrSpan.IndexOf("\r\n"u8);
                            ReadOnlySpan<byte> line = nl >= 0 ? hdrSpan[..nl] : hdrSpan;
                            hdrSpan = nl >= 0 ? hdrSpan[(nl + 2)..] : default;
                            int colon = line.IndexOf((byte)':');
                            if (colon > 0 && EqualsAsciiIgnoreCase(line[..colon], "Content-Length"u8))
                            {
                                ReadOnlySpan<byte> val = TrimAscii(line[(colon + 1)..]);
                                if (Utf8Parser.TryParse(val, out long totalLen, out _) && totalLen > 0)
                                {
                                    SeqTracker tr = state.Self._seqTrackers.GetOrAdd(state.Url.AbsoluteUri, static _ => new SeqTracker());
                                    Volatile.Write(ref tr.FileSize, totalLen);
                                }
                                break;
                            }
                        }
                    }
                    if (hdrEnd >= 0 && Volatile.Read(ref state.Self._disposed) == 0)
                    {
                        state.Self._pools.GetOrAdd(state.Endpoint, static _ => new ConcurrentBag<PooledConn>()).Add(conn);
                        conn = null;
                        MountTimeline.MarkWarmUpDone();
                    }
                }
                catch
                {
                    // Best-effort warm-up; first real read will connect normally.
                }
                finally
                {
                    conn?.Dispose();
                }
            },
            (Self: this, Endpoint: endpoint, Url: url),
            preferLocal: false);
    }

    public int ReadRange(
        Uri url,
        long offset,
        Span<byte> destination,
        string? expectedStrongETag,
        int maxRetries,
        CancellationToken cancellationToken)
    {
        if (destination.IsEmpty)
        {
            return 0;
        }

        SeqTracker tracker = _seqTrackers.GetOrAdd(url.AbsoluteUri, static _ => new SeqTracker());
        ReadRun run = tracker.NoteRead(offset, destination.Length, out int runReads, out long runBytes, out bool othersInFlight);
        try
        {
            return ReadRangeCore(url, tracker, run, runReads, runBytes, othersInFlight, offset, destination, expectedStrongETag, maxRetries, cancellationToken);
        }
        finally
        {
            tracker.EndRead();
            run.Complete(offset + destination.Length);
        }
    }

    private int ReadRangeCore(
        Uri url,
        SeqTracker tracker,
        ReadRun run,
        int runReads,
        long runBytes,
        bool othersInFlight,
        long offset,
        Span<byte> destination,
        string? expectedStrongETag,
        int maxRetries,
        CancellationToken cancellationToken)
    {
        long endInclusive = offset + destination.Length - 1;
        Uri originalUrl = url;
        bool usedCachedRedirect = _resolvedRedirects.TryGetValue(originalUrl.AbsoluteUri, out Uri? effectiveUrl);
        effectiveUrl ??= originalUrl;
        bool allowAuth = !usedCachedRedirect || SameOrigin(originalUrl, effectiveUrl);

        bool isHttps = string.Equals(effectiveUrl.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var endpoint = new EndpointKey(effectiveUrl.Host, effectiveUrl.Port, isHttps);
        byte[] prefix = GetOrBuildPrefix(effectiveUrl, allowAuth);

        // Fast path 1: serve from an active parallel read-ahead if it already covers this offset.
        // This has to come before the single-socket streaming paths: once a large sequential read
        // has been handed off to the multi-slot prefetcher, every following block is served here.
        if (TryServeFromReadAhead(tracker, offset, destination, expectedStrongETag, cancellationToken, out int streamedBytes))
        {
            run.Streaming = false;
            return streamedBytes;
        }

        // Fast path 2: continue reading directly from an already-open streaming HTTP/1.1 cursor
        // (zero HTTP headers, zero extra RTT, zero extra memcpy, zero background threads).
        // Windows often asks for the next range before the previous one is done, so let that finish.
        run.WaitForStream(offset, cancellationToken);
        if (TryServeFromStreamingConn(tracker, effectiveUrl, endpoint, prefix, offset, destination, expectedStrongETag, out int directStreamBytes))
        {
            return directStreamBytes;
        }

        // Fast path 3: one request that also covers reads likely to follow. An isolated 64 KB read
        // asks for itself plus a small tail, so its connection stays reusable when the next read is
        // elsewhere. Only a run that is already sequential opens the 64 MiB streaming window.
        // Nearby, reads of 256 KB and up skip this: they request exactly what they need below, and
        // the parallel read-ahead takes over once they turn out to be contiguous.
        // A read that beats the warm-up's measurement counts as distant; if it was not, the first
        // block already hands over to the read-ahead.
        double rttMs = HopTimingTracker.TicksToMs(Volatile.Read(ref _lastRttTicks));
        bool maybeWan = rttMs >= WanRttMs || (rttMs == 0 && Volatile.Read(ref _warmUpStarted) != 0);
        long windowBytes = ChooseWindow(offset, destination.Length, runReads, runBytes, maybeWan, ReadAheadBusy, othersInFlight);
        run.Streaming = windowBytes > destination.Length + (long)HeadTailBytes;
        if (windowBytes > 0 &&
            TryOpenAndReadStreamingConn(tracker, effectiveUrl, endpoint, prefix, offset, destination, windowBytes, isolated: runReads == 0, expectedStrongETag, maxRetries, cancellationToken, out int openedStreamBytes))
        {
            return openedStreamBytes;
        }

        // The second contiguous large read starts the read-ahead while its own request is in flight,
        // so the third one does not wait for a fresh round trip.
        bool launchAheadInFlight = runReads > 0 &&
            destination.Length >= ReadAheadMinReadBytes &&
            _verifiedDirectUrls.ContainsKey(effectiveUrl.AbsoluteUri);

        // Pre-launch parallel read-ahead IN PARALLEL with small/medium reads (< 256 KB) once
        // effectiveUrl is verified non-redirecting (avoids launching background fetches against 302 URLs).
        if (destination.Length < 256 * 1024 && _verifiedDirectUrls.ContainsKey(effectiveUrl.AbsoluteUri))
        {
            PreLaunchReadAhead(tracker, effectiveUrl, endpoint, prefix, offset, destination.Length, expectedStrongETag);
        }

        ConcurrentBag<PooledConn> pool = _pools.GetOrAdd(endpoint, static _ => new ConcurrentBag<PooledConn>());

        int delayMs = 50;
        int redirectsFollowed = 0;
        bool progressRecorded = false;
        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PooledConn? conn = null;
            bool reused = false;

            try
            {
                if (TryTakePooled(pool, endpoint, tracker, mayReclaimTail: runReads == 0, cancellationToken, out conn))
                {
                    reused = true;
                }
                else
                {
                    conn = Connect(endpoint);
                }

                long reqStartTicks = Stopwatch.GetTimestamp();
                int reqLen = BuildRequest(conn!.ReqBuf, prefix, offset, endInclusive);
                conn.SendRangeRequest(reqLen);

                if (launchAheadInFlight)
                {
                    launchAheadInFlight = false;
                    progressRecorded = true;
                    long knownFileSize = Volatile.Read(ref tracker.FileSize);
                    if (knownFileSize == 0 || offset + destination.Length < knownFileSize)
                    {
                        RecordSequentialProgress(tracker, effectiveUrl, endpoint, prefix, offset, destination.Length, destination.Length, expectedStrongETag);
                    }
                }

                int got = ReadResponse(conn, effectiveUrl, offset, destination, expectedStrongETag, out bool keepAlive, out int retryStatus, out long firstByteTicks, out Uri? redirectTarget);
                if (redirectTarget is not null && redirectsFollowed < 5)
                {
                    conn.Dispose();
                    conn = null;
                    NetworkSecurity.ValidateRedirectTarget(originalUrl, redirectTarget);
                    redirectsFollowed++;
                    effectiveUrl = redirectTarget;
                    _resolvedRedirects[originalUrl.AbsoluteUri] = effectiveUrl;
                    allowAuth = SameOrigin(originalUrl, effectiveUrl);
                    isHttps = string.Equals(effectiveUrl.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
                    endpoint = new EndpointKey(effectiveUrl.Host, effectiveUrl.Port, isHttps);
                    prefix = GetOrBuildPrefix(effectiveUrl, allowAuth);
                    pool = _pools.GetOrAdd(endpoint, static _ => new ConcurrentBag<PooledConn>());
                    attempt--; // Redirects don't consume retry budget
                    continue;
                }
                long ttfbTicks = firstByteTicks - reqStartTicks;
                if (ttfbTicks > 0)
                {
                    Volatile.Write(ref _lastRttTicks, ttfbTicks);
                }
                if (retryStatus != 0)
                {
                    conn.Dispose();
                    conn = null;
                    if (attempt < maxRetries)
                    {
                        Thread.Sleep(delayMs);
                        delayMs = Math.Min(2000, delayMs * 2);
                        continue;
                    }
                    throw new CloudStoreException(
                        CloudStatus.STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE,
                        $"HTTP {retryStatus} fetching range [{offset}..{endInclusive}] from '{effectiveUrl}'.");
                }

                if (keepAlive && Volatile.Read(ref _disposed) == 0)
                {
                    pool.Add(conn);
                }
                else
                {
                    conn.Dispose();
                }
                conn = null;
                _verifiedDirectUrls.TryAdd(effectiveUrl.AbsoluteUri, 1);
                if (!progressRecorded)
                {
                    RecordSequentialProgress(tracker, effectiveUrl, endpoint, prefix, offset, destination.Length, got, expectedStrongETag);
                }
                return got;
            }
            catch (CloudStoreException ex) when (usedCachedRedirect && ex.CloudStatusCode == CloudStatus.STATUS_CLOUD_FILE_ACCESS_DENIED)
            {
                // Pre-signed redirect URL may have expired; evict cache and re-resolve from originalUrl once.
                conn?.Dispose();
                usedCachedRedirect = false;
                _resolvedRedirects.TryRemove(originalUrl.AbsoluteUri, out _);
                effectiveUrl = originalUrl;
                allowAuth = true;
                isHttps = string.Equals(effectiveUrl.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
                endpoint = new EndpointKey(effectiveUrl.Host, effectiveUrl.Port, isHttps);
                prefix = GetOrBuildPrefix(effectiveUrl, allowAuth);
                pool = _pools.GetOrAdd(endpoint, static _ => new ConcurrentBag<PooledConn>());
                continue;
            }
            catch (CloudStoreException)
            {
                conn?.Dispose();
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                conn?.Dispose();
                throw;
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                conn?.Dispose();
                // Stale keep-alive socket closed by server: retry immediately once on a fresh socket
                if (reused)
                {
                    continue;
                }
                if (attempt < maxRetries)
                {
                    Thread.Sleep(delayMs);
                    delayMs = Math.Min(2000, delayMs * 2);
                    continue;
                }
                throw new CloudStoreException(
                    CloudStatus.STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE,
                    $"Raw HTTP range transfer failed for '{url}': {ex.Message}",
                    ex);
            }
        }
    }

    /// <summary>
    /// True while some reader is using a read-ahead. On a nearby server one is enough to keep the
    /// machine busy; a read-ahead per reader only adds copies and memory.
    /// </summary>
    private bool ReadAheadBusy =>
        Volatile.Read(ref _activePrefetchers) > 0 &&
        Environment.TickCount64 - Volatile.Read(ref _readAheadLastUse) < 100;

    /// <summary>How many bytes to request for a read, or 0 to request exactly the read itself.</summary>
    private static long ChooseWindow(long offset, int length, int runReads, long runBytes, bool distant, bool readAheadBusy, bool othersInFlight = false)
    {
        if (length >= ReadAheadMinReadBytes)
        {
            // On a distant link every new connection has to ramp up again, so a sequential reader
            // keeps one stream. So do readers next to one that already has the read-ahead.
            // A large read that starts a new run on a distant link while another read of the same
            // file is still in flight is most likely one of several parallel readers. It asks for
            // four times its length, so its next reads need no round trip of their own, while a
            // lone scrub elsewhere in the file costs at most a few reads' worth of extra data.
            if (distant && othersInFlight && runReads == 0 && offset != 0)
            {
                return Math.Min(StreamWindowBytes, (long)length * 4);
            }
            return !distant && !readAheadBusy ? 0
                : offset == 0 || runBytes >= ReadAheadMinReadBytes ? StreamWindowBytes
                : (long)length + TailBytes;
        }
        // Two contiguous reads are not enough: a random 64 KB read followed by one 4 KB read is common.
        if (runReads >= 2 && runBytes >= SequentialMinRunBytes)
        {
            // Windows can follow a random read with dozens of 4 KB reads. On a slow link, 64 MiB for
            // those would crowd out the next real read, so the request grows with the run.
            return distant ? Math.Min(StreamWindowBytes, runBytes * 8) : StreamWindowBytes;
        }
        if (length < 64 * 1024 && runReads == 0)
        {
            return 0;
        }
        return (long)length + (offset == 0 ? HeadTailBytes : TailBytes);
    }

    /// <summary>
    /// Takes a keep-alive connection. When the pool is empty but the mount's warm-up is still
    /// connecting to this endpoint, waits for that connection rather than opening another. With
    /// <paramref name="mayReclaimTail"/>, also takes back the connection of an earlier isolated read
    /// whose small tail nobody asked for.
    /// </summary>
    private bool TryTakePooled(
        ConcurrentBag<PooledConn> pool,
        EndpointKey endpoint,
        SeqTracker tracker,
        bool mayReclaimTail,
        CancellationToken cancellationToken,
        out PooledConn? conn)
    {
        if (TryTakeDrained(pool, out conn))
        {
            return true;
        }
        if (mayReclaimTail)
        {
            StreamingConn? parked;
            while ((parked = tracker.TakeTail(endpoint, newest: false)) is not null)
            {
                Retire(parked);
                if (TryTakeDrained(pool, out conn))
                {
                    return true;
                }
            }
        }
        ManualResetEventSlim? gate = Volatile.Read(ref _warmUpGate);
        if (gate is null || gate.IsSet || !endpoint.Equals(_warmUpEndpoint))
        {
            return false;
        }
        gate.Wait(_timeoutMs, cancellationToken);
        return TryTakeDrained(pool, out conn);
    }

    /// <summary>Takes a pooled connection only if it has not carried a range yet, like the warm-up's.</summary>
    private static bool TryTakeUnused(ConcurrentBag<PooledConn> pool, out PooledConn? conn)
    {
        if (pool.TryTake(out conn))
        {
            if (!conn.ServedRange)
            {
                return true;
            }
            pool.Add(conn);
            conn = null;
        }
        return false;
    }

    /// <summary>Takes back the connection of the latest isolated read, if only a small tail is left on it.</summary>
    private static bool TryTakeNewestTail(SeqTracker tracker, EndpointKey endpoint, out PooledConn? conn)
    {
        conn = null;
        if (tracker.TakeTail(endpoint, newest: true) is not { } parked)
        {
            return false;
        }
        parked.Conn.UnreadBytes = (int)parked.Remaining - parked.BufferedLen;
        if (parked.Conn.TryDrain())
        {
            conn = parked.Conn;
            return true;
        }
        parked.Dispose();
        return false;
    }

    /// <summary>Takes a pooled connection and discards what is left of its previous response.</summary>
    private static bool TryTakeDrained(ConcurrentBag<PooledConn> pool, out PooledConn? conn)
    {
        while (pool.TryTake(out conn))
        {
            if (conn.TryDrain())
            {
                return true;
            }
            conn.Dispose();
        }
        return false;
    }

    /// <summary>
    /// Stops serving from a stream: a small unread remainder is left for the connection's next user
    /// to discard, a large one is not worth receiving so the connection is closed.
    /// </summary>
    private void Retire(StreamingConn stream)
    {
        if (!stream.IsDrainable || Volatile.Read(ref _disposed) != 0)
        {
            stream.Dispose();
            return;
        }
        stream.Conn.UnreadBytes = (int)stream.Remaining - stream.BufferedLen;
        _pools.GetOrAdd(stream.Endpoint, static _ => new ConcurrentBag<PooledConn>()).Add(stream.Conn);
    }

    /// <summary>Test hook: extra time each new connection takes, to stand in for a slow network.</summary>
    internal int ConnectDelayForTestsMs { get; set; }

    private PooledConn Connect(EndpointKey ep, int receiveBufferSize = ReceiveWindowBytes)
    {
        if (ConnectDelayForTestsMs > 0)
        {
            Thread.Sleep(ConnectDelayForTestsMs);
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
            ReceiveBufferSize = receiveBufferSize,
            SendBufferSize = 64 * 1024,
            ReceiveTimeout = _timeoutMs,
            SendTimeout = _timeoutMs,
        };
        try
        {
            socket.Connect(ep.Host, ep.Port);
            if (!ep.IsHttps)
            {
                return new PooledConn(socket, null);
            }

            var netStream = new NetworkStream(socket, ownsSocket: true);
            var ssl = new SslStream(netStream, leaveInnerStreamOpen: false);
            ssl.AuthenticateAsClient(ep.Host);
            return new PooledConn(socket, ssl);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static bool SameOrigin(Uri a, Uri b) =>
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) &&
        a.Port == b.Port;

    private byte[] GetOrBuildPrefix(Uri url, bool includeAuth = true)
    {
        string cacheKey = includeAuth || _bearerToken is null ? url.AbsoluteUri : $"noauth:{url.AbsoluteUri}";
        return _requestPrefixCache.GetOrAdd(cacheKey, _ =>
        {
            string hostHeader = url.IsDefaultPort ? url.Host : $"{url.Host}:{url.Port}";
            var sb = new StringBuilder(256);
            sb.Append("GET ").Append(url.PathAndQuery).Append(" HTTP/1.1\r\n");
            sb.Append("Host: ").Append(hostHeader).Append("\r\n");
            sb.Append("Connection: keep-alive\r\n");
            sb.Append("User-Agent: Hydrant/0.9.0\r\n");
            if (includeAuth && _bearerToken is not null)
            {
                sb.Append("Authorization: Bearer ").Append(_bearerToken).Append("\r\n");
            }
            sb.Append("Range: bytes=");
            return Encoding.ASCII.GetBytes(sb.ToString());
        });
    }

    private static int BuildRequest(byte[] buf, byte[] prefix, long start, long endInclusive)
    {
        prefix.CopyTo(buf, 0);
        int pos = prefix.Length;
        Utf8Formatter.TryFormat(start, buf.AsSpan(pos), out int w1);
        pos += w1;
        buf[pos++] = (byte)'-';
        Utf8Formatter.TryFormat(endInclusive, buf.AsSpan(pos), out int w2);
        pos += w2;
        buf[pos++] = (byte)'\r';
        buf[pos++] = (byte)'\n';
        buf[pos++] = (byte)'\r';
        buf[pos++] = (byte)'\n';
        return pos;
    }

    private static int ReadResponse(
        PooledConn conn,
        Uri url,
        long offset,
        Span<byte> destination,
        string? expectedStrongETag,
        out bool keepAlive,
        out int retryStatus,
        out long firstByteTicks,
        out Uri? redirectTarget,
        Action<int>? onProgress = null)
    {
        keepAlive = true;
        retryStatus = 0;
        firstByteTicks = 0;
        redirectTarget = null;

        byte[] hdr = conn.HdrBuf;
        int filled = 0;
        int headerEnd = -1;
        bool stampedFirstByte = false;

        while (headerEnd < 0)
        {
            if (filled == hdr.Length)
            {
                throw new CloudStoreException(
                    CloudStatus.STATUS_CLOUD_FILE_INVALID_REQUEST,
                    $"HTTP response headers exceeded {hdr.Length} bytes for '{url}'.");
            }
            int n = conn.Receive(hdr.AsSpan(filled));
            if (n == 0)
            {
                throw new IOException("Remote server closed connection before sending HTTP headers.");
            }
            if (!stampedFirstByte)
            {
                stampedFirstByte = true;
                long now = Stopwatch.GetTimestamp();
                firstByteTicks = now;
                if (HttpTimingStamp.Current is { } stamp && stamp.FirstByteTicks == 0)
                {
                    stamp.FirstByteTicks = now;
                }
            }
            filled += n;
            headerEnd = hdr.AsSpan(0, filled).IndexOf("\r\n\r\n"u8);
        }

        ReadOnlySpan<byte> headerBlock = hdr.AsSpan(0, headerEnd);
        int firstLineEnd = headerBlock.IndexOf("\r\n"u8);
        ReadOnlySpan<byte> statusLine = firstLineEnd >= 0 ? headerBlock[..firstLineEnd] : headerBlock;
        int statusCode = ParseStatusCode(statusLine);

        long contentLength = -1;
        bool chunked = false;
        ReadOnlySpan<byte> actualETag = default;
        ReadOnlySpan<byte> locationVal = default;

        ReadOnlySpan<byte> remaining = firstLineEnd >= 0 ? headerBlock[(firstLineEnd + 2)..] : default;
        while (!remaining.IsEmpty)
        {
            int lineEnd = remaining.IndexOf("\r\n"u8);
            ReadOnlySpan<byte> line = lineEnd >= 0 ? remaining[..lineEnd] : remaining;
            remaining = lineEnd >= 0 ? remaining[(lineEnd + 2)..] : default;

            int colon = line.IndexOf((byte)':');
            if (colon <= 0)
            {
                continue;
            }
            ReadOnlySpan<byte> name = line[..colon];
            ReadOnlySpan<byte> val = TrimAscii(line[(colon + 1)..]);

            if (EqualsAsciiIgnoreCase(name, "Content-Length"u8))
            {
                Utf8Parser.TryParse(val, out contentLength, out _);
            }
            else if (EqualsAsciiIgnoreCase(name, "Connection"u8))
            {
                if (EqualsAsciiIgnoreCase(val, "close"u8))
                {
                    keepAlive = false;
                }
            }
            else if (EqualsAsciiIgnoreCase(name, "Transfer-Encoding"u8))
            {
                if (val.IndexOf("chunked"u8) >= 0)
                {
                    chunked = true;
                    keepAlive = false;
                }
            }
            else if (expectedStrongETag is not null && EqualsAsciiIgnoreCase(name, "ETag"u8))
            {
                actualETag = val;
            }
            else if (EqualsAsciiIgnoreCase(name, "Location"u8))
            {
                locationVal = val;
            }
        }

        if (statusCode is 301 or 302 or 303 or 307 or 308 && !locationVal.IsEmpty)
        {
            string locStr = Encoding.ASCII.GetString(locationVal);
            if (Uri.TryCreate(url, locStr, out Uri? resolved) &&
                (resolved.Scheme == Uri.UriSchemeHttp || resolved.Scheme == Uri.UriSchemeHttps))
            {
                keepAlive = false;
                redirectTarget = resolved;
                return 0;
            }
        }

        if (statusCode is 429 or 500 or 502 or 503 or 504)
        {
            retryStatus = statusCode;
            return 0;
        }
        if (statusCode is 401 or 403)
        {
            throw new CloudStoreException(
                CloudStatus.STATUS_CLOUD_FILE_ACCESS_DENIED,
                $"HTTP {statusCode} access denied for '{url}'.");
        }
        if (statusCode is 404 or 410 or 412 or 416)
        {
            throw new CloudStoreException(
                CloudStatus.STATUS_CLOUD_FILE_NOT_IN_SYNC,
                $"HTTP {statusCode} out-of-sync range at offset {offset} for '{url}'.");
        }
        if (statusCode != 206 && !(statusCode == 200 && offset == 0))
        {
            throw new CloudStoreException(
                CloudStatus.STATUS_CLOUD_FILE_NOT_SUPPORTED,
                $"Expected HTTP 206 Partial Content for '{url}', got {statusCode}.");
        }

        if (expectedStrongETag is not null && !actualETag.IsEmpty &&
            !(actualETag.Length >= 2 && (actualETag[0] == (byte)'W' || actualETag[0] == (byte)'w') && actualETag[1] == (byte)'/'))
        {
            string actualStr = Encoding.ASCII.GetString(actualETag);
            if (!string.Equals(actualStr, expectedStrongETag, StringComparison.Ordinal))
            {
                throw new CloudStoreException(
                    CloudStatus.STATUS_CLOUD_FILE_NOT_IN_SYNC,
                    $"Remote ETag changed during hydration ({expectedStrongETag} -> {actualStr}) for '{url}'.");
            }
        }

        if (chunked || contentLength < 0)
        {
            keepAlive = false;
        }

        int bodyStart = headerEnd + 4;
        int alreadyInBuf = filled - bodyStart;
        int want = contentLength >= 0 ? (int)Math.Min(destination.Length, contentLength) : destination.Length;
        int copied = 0;

        if (alreadyInBuf > 0)
        {
            int take = Math.Min(alreadyInBuf, want);
            hdr.AsSpan(bodyStart, take).CopyTo(destination);
            copied = take;
        }

        while (copied < want)
        {
            int n = conn.Receive(destination[copied..want]);
            if (n == 0)
            {
                keepAlive = false;
                break;
            }
            copied += n;
            onProgress?.Invoke(copied);
        }

        // If server sent more bytes than destination (e.g. 200 OK), don't reuse dirty stream
        if (contentLength > destination.Length)
        {
            keepAlive = false;
        }

        return copied;
    }

    private static int ParseStatusCode(ReadOnlySpan<byte> statusLine)
    {
        int sp1 = statusLine.IndexOf((byte)' ');
        if (sp1 < 0 || sp1 + 4 > statusLine.Length)
        {
            return 0;
        }
        ReadOnlySpan<byte> codeSpan = statusLine.Slice(sp1 + 1, 3);
        return Utf8Parser.TryParse(codeSpan, out int code, out _) ? code : 0;
    }

    private static ReadOnlySpan<byte> TrimAscii(ReadOnlySpan<byte> span)
    {
        int s = 0;
        int e = span.Length - 1;
        while (s <= e && (span[s] == (byte)' ' || span[s] == (byte)'\t')) s++;
        while (e >= s && (span[e] == (byte)' ' || span[e] == (byte)'\t')) e--;
        return s > e ? default : span[s..(e + 1)];
    }

    private static bool EqualsAsciiIgnoreCase(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length != b.Length)
        {
            return false;
        }
        for (int i = 0; i < a.Length; i++)
        {
            byte ca = a[i];
            byte cb = b[i];
            if (ca == cb) continue;
            if ((ca | 0x20) != (cb | 0x20) || (uint)((ca | 0x20) - 'a') > ('z' - 'a'))
            {
                return false;
            }
        }
        return true;
    }

    private int FetchRangeCore(
        Uri url,
        EndpointKey endpoint,
        byte[] prefix,
        long offset,
        Span<byte> destination,
        string? expectedStrongETag,
        int maxRetries,
        Action<int>? onProgress,
        CancellationToken cancellationToken)
    {
        long endInclusive = offset + destination.Length - 1;
        ConcurrentBag<PooledConn> pool = _pools.GetOrAdd(endpoint, static _ => new ConcurrentBag<PooledConn>());

        int delayMs = 50;
        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PooledConn? conn = null;
            bool reused = false;

            try
            {
                if (TryTakeDrained(pool, out conn))
                {
                    reused = true;
                }
                else
                {
                    conn = Connect(endpoint);
                }

                long reqStartTicks = Stopwatch.GetTimestamp();
                int reqLen = BuildRequest(conn!.ReqBuf, prefix, offset, endInclusive);
                conn.SendRangeRequest(reqLen);

                int got = ReadResponse(conn, url, offset, destination, expectedStrongETag, out bool keepAlive, out int retryStatus, out long firstByteTicks, out _, onProgress);
                long ttfbTicks = firstByteTicks - reqStartTicks;
                if (ttfbTicks > 0)
                {
                    Volatile.Write(ref _lastRttTicks, ttfbTicks);
                }
                if (retryStatus != 0)
                {
                    conn.Dispose();
                    conn = null;
                    if (attempt < maxRetries)
                    {
                        Thread.Sleep(delayMs);
                        delayMs = Math.Min(2000, delayMs * 2);
                        continue;
                    }
                    throw new CloudStoreException(
                        CloudStatus.STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE,
                        $"HTTP {retryStatus} fetching range [{offset}..{endInclusive}] from '{url}'.");
                }

                if (keepAlive && Volatile.Read(ref _disposed) == 0)
                {
                    pool.Add(conn);
                }
                else
                {
                    conn.Dispose();
                }
                conn = null;
                return got;
            }
            catch (CloudStoreException)
            {
                conn?.Dispose();
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                conn?.Dispose();
                throw;
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                conn?.Dispose();
                if (reused)
                {
                    continue;
                }
                if (attempt < maxRetries)
                {
                    Thread.Sleep(delayMs);
                    delayMs = Math.Min(2000, delayMs * 2);
                    continue;
                }
                throw new CloudStoreException(
                    CloudStatus.STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE,
                    $"Raw HTTP range transfer failed for '{url}': {ex.Message}",
                    ex);
            }
        }
    }

    private bool TryServeFromReadAhead(
        SeqTracker tracker,
        long offset,
        Span<byte> destination,
        string? expectedStrongETag,
        CancellationToken cancellationToken,
        out int bytesRead)
    {
        bytesRead = 0;
        ParallelReadAhead? prefetcher = null;
        StreamCursor? matchedCursor = null;

        lock (tracker.Sync)
        {
            for (int i = 0; i < tracker.Cursors.Count; i++)
            {
                StreamCursor c = tracker.Cursors[i];
                if (c.ActivePrefetcher is { } p && p.CanServe(offset, expectedStrongETag))
                {
                    matchedCursor = c;
                    prefetcher = p;
                    c.LastAccessTick = Environment.TickCount64;
                    break;
                }
            }
        }

        if (prefetcher is null || matchedCursor is null)
        {
            return false;
        }

        if (prefetcher.TryRead(offset, destination, cancellationToken, out bytesRead))
        {
            ParallelReadAhead? promoted = null;
            lock (tracker.Sync)
            {
                matchedCursor.LastEnd = offset + bytesRead;
                matchedCursor.LastAccessTick = Environment.TickCount64;
                // Stage-2 promotion: if a lightweight 2x1 MiB scrub prefetcher has been read past
                // 1 MiB contiguously, the user stopped scrubbing and is playing sustained video —
                // launch an 8x4 MiB sustained stream right behind its remaining buffer!
                if (prefetcher.TryTriggerPromotion(out long promoteStart))
                {
                    long knownFileSize = Volatile.Read(ref tracker.FileSize);
                    if (knownFileSize == 0 || promoteStart < knownFileSize)
                    {
                        promoted = new ParallelReadAhead(
                            this,
                            prefetcher.Url,
                            prefetcher.Endpoint,
                            prefetcher.Prefix,
                            promoteStart,
                            expectedStrongETag,
                            slotSize: 4 * 1024 * 1024,
                            numSlots: 8,
                            knownFileSize: knownFileSize);
                        tracker.Cursors.Add(new StreamCursor
                        {
                            LastEnd = promoteStart,
                            ConsecutiveHits = 4,
                            LastAccessTick = Environment.TickCount64,
                            ActivePrefetcher = promoted,
                        });
                    }
                }
            }
            return true;
        }

        if (prefetcher.HasFailed)
        {
            lock (tracker.Sync)
            {
                if (ReferenceEquals(matchedCursor.ActivePrefetcher, prefetcher))
                {
                    matchedCursor.ActivePrefetcher = null;
                    matchedCursor.ConsecutiveHits = 0;
                }
            }
            prefetcher.Dispose();
        }
        return false;
    }

    private void PreLaunchReadAhead(
        SeqTracker tracker,
        Uri url,
        EndpointKey endpoint,
        byte[] prefix,
        long offset,
        int requestedLength,
        string? expectedStrongETag)
    {
        if (requestedLength < 64 * 1024 || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        double rttMs = HopTimingTracker.TicksToMs(Volatile.Read(ref _lastRttTicks));
        bool isWan = rttMs >= WanRttMs;
        bool likelyWan = isWan || (rttMs == 0 && Volatile.Read(ref _warmUpStarted) != 0);
        // On WAN offset 0, even a 64 KB MP4 ftyp header read pre-launches the first GOP in the same RTT;
        // otherwise require >= 256 KB so tiny random 64 KB reads don't over-fetch.
        if (requestedLength < 256 * 1024 && !(offset == 0 && likelyWan))
        {
            return;
        }
        // On offset 0 (cold sequential file start) or ANY large read on a true WAN link (TTFB >= 8 ms),
        // pre-launch lookahead immediately in parallel with the first chunk to eliminate an entire RTT.
        if (offset != 0 && !isWan)
        {
            return;
        }

        long nextOffset = offset + requestedLength;
        long knownFileSize = Volatile.Read(ref tracker.FileSize);
        if (knownFileSize > 0 && nextOffset >= knownFileSize)
        {
            return; // Already at EOF (e.g. MP4 moov atom tail read) — nothing ahead to pre-fetch
        }
        long nowTick = Environment.TickCount64;
        ParallelReadAhead? evictedPrefetcher = null;
        List<ParallelReadAhead>? stalePrefetchers = null;

        lock (tracker.Sync)
        {
            int activePrefetchers = 0;
            for (int i = tracker.Cursors.Count - 1; i >= 0; i--)
            {
                StreamCursor c = tracker.Cursors[i];
                if (c.ActivePrefetcher is { } p)
                {
                    if (p.CanServe(nextOffset, expectedStrongETag))
                    {
                        return; // Already covered by an active prefetcher
                    }
                    long staleMs = c.IsHeadStart ? 250 : 30;
                    if (nowTick - c.LastAccessTick > staleMs)
                    {
                        stalePrefetchers ??= new List<ParallelReadAhead>(4);
                        stalePrefetchers.Add(p);
                        tracker.Cursors.RemoveAt(i);
                        continue;
                    }
                    activePrefetchers++;
                }
            }

            if (offset == 0 && activePrefetchers > 0)
            {
                return;
            }

            if (tracker.Cursors.Count >= SeqTracker.MaxCursors)
            {
                int oldestIdx = 0;
                long oldestTick = tracker.Cursors[0].LastAccessTick;
                for (int i = 1; i < tracker.Cursors.Count; i++)
                {
                    if (tracker.Cursors[i].LastAccessTick < oldestTick)
                    {
                        oldestTick = tracker.Cursors[i].LastAccessTick;
                        oldestIdx = i;
                    }
                }
                evictedPrefetcher = tracker.Cursors[oldestIdx].ActivePrefetcher;
                tracker.Cursors.RemoveAt(oldestIdx);
            }

            int slotSize;
            int numSlots;
            if (offset == 0)
            {
                // Cold start at byte 0: on WAN >= 256 KB fetch 8 x 4 MiB = 32 MiB in 1 RTT;
                // on WAN 64 KB media header (e.g. MP4 ftyp), fetch 2 x 4 MiB so the first GOP is ready at 0 ms!
                bool useWanWindow = isWan || rttMs == 0;
                slotSize = useWanWindow ? 4 * 1024 * 1024 : 2 * 1024 * 1024;
                numSlots = requestedLength < 256 * 1024
                    ? 2
                    : (useWanWindow ? 8 : (Volatile.Read(ref _activePrefetchers) >= 4 ? 2 : 4));
            }
            else
            {
                // Stage-1 cold WAN seek / timeline scrub: fetch only 2 x 1 MiB (2 MiB) so rapid
                // 1 MB scrubs finish in 1 RTT with minimal bandwidth & RAM. If playback continues
                // past 1 MiB, TryServeFromReadAhead promotes it to an 8 x 4 MiB sustained stream!
                slotSize = 1 * 1024 * 1024;
                numSlots = 2;
            }
            var fresh = new StreamCursor
            {
                LastEnd = nextOffset,
                ConsecutiveHits = 2,
                LastAccessTick = nowTick,
                IsHeadStart = offset == 0,
                ActivePrefetcher = new ParallelReadAhead(
                    this,
                    url,
                    endpoint,
                    prefix,
                    nextOffset,
                    expectedStrongETag,
                    slotSize,
                    numSlots,
                    knownFileSize),
            };
            tracker.Cursors.Add(fresh);
        }

        evictedPrefetcher?.Dispose();
        if (stalePrefetchers is not null)
        {
            for (int i = 0; i < stalePrefetchers.Count; i++)
            {
                stalePrefetchers[i].Dispose();
            }
        }
    }

    private void RecordSequentialProgress(
        SeqTracker tracker,
        Uri url,
        EndpointKey endpoint,
        byte[] prefix,
        long offset,
        int requestedLength,
        int got,
        string? expectedStrongETag,
        long readAheadGap = 0)
    {
        if (got <= 0 || got < requestedLength || requestedLength < 64 * 1024 || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        double rttMs = HopTimingTracker.TicksToMs(Volatile.Read(ref _lastRttTicks));
        bool isWan = rttMs >= WanRttMs;
        if (!isWan && (requestedLength < 256 * 1024 || ReadAheadBusy))
        {
            return;
        }
        ParallelReadAhead? evictedPrefetcher = null;

        lock (tracker.Sync)
        {
            StreamCursor? cursor = null;
            int activePrefetchers = 0;
            for (int i = 0; i < tracker.Cursors.Count; i++)
            {
                StreamCursor c = tracker.Cursors[i];
                if (c.ActivePrefetcher is not null)
                {
                    activePrefetchers++;
                }
                if (c.LastEnd == offset)
                {
                    cursor = c;
                }
            }

            if (cursor is not null)
            {
                cursor.ConsecutiveHits++;
                cursor.LastEnd = offset + got;
                cursor.LastAccessTick = Environment.TickCount64;
                if (cursor.ConsecutiveHits >= 2 && cursor.ActivePrefetcher is null)
                {
                    int slotSize = isWan ? 4 * 1024 * 1024 : 2 * 1024 * 1024;
                    int numSlots = activePrefetchers == 0 && (isWan || Volatile.Read(ref _activePrefetchers) < 4) ? 6 : 2;
                    cursor.ActivePrefetcher = new ParallelReadAhead(
                        this,
                        url,
                        endpoint,
                        prefix,
                        offset + got + readAheadGap,
                        expectedStrongETag,
                        slotSize,
                        numSlots);
                }
            }
            else
            {
                // Evict oldest cursor if at capacity (supports up to 8 concurrent stripes per file).
                if (tracker.Cursors.Count >= SeqTracker.MaxCursors)
                {
                    int oldestIdx = 0;
                    long oldestTick = tracker.Cursors[0].LastAccessTick;
                    for (int i = 1; i < tracker.Cursors.Count; i++)
                    {
                        if (tracker.Cursors[i].LastAccessTick < oldestTick)
                        {
                            oldestTick = tracker.Cursors[i].LastAccessTick;
                            oldestIdx = i;
                        }
                    }
                    evictedPrefetcher = tracker.Cursors[oldestIdx].ActivePrefetcher;
                    tracker.Cursors.RemoveAt(oldestIdx);
                }

                var fresh = new StreamCursor
                {
                    LastEnd = offset + got,
                    ConsecutiveHits = 1,
                    LastAccessTick = Environment.TickCount64,
                };

                // Start read-ahead immediately on offset 0 large sequential reads (eliminates 2nd WAN RTT!).
                if (offset == 0 && activePrefetchers == 0)
                {
                    int slotSize = isWan ? 4 * 1024 * 1024 : 2 * 1024 * 1024;
                    fresh.ActivePrefetcher = new ParallelReadAhead(
                        this,
                        url,
                        endpoint,
                        prefix,
                        offset + got + readAheadGap,
                        expectedStrongETag,
                        slotSize,
                        numSlots: 6);
                }
                tracker.Cursors.Add(fresh);
            }
        }

        evictedPrefetcher?.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        foreach (var tracker in _seqTrackers.Values)
        {
            List<ParallelReadAhead>? toDispose = null;
            List<StreamingConn>? streamsToDispose = null;
            lock (tracker.Sync)
            {
                for (int i = 0; i < tracker.Cursors.Count; i++)
                {
                    if (tracker.Cursors[i].ActivePrefetcher is { } p)
                    {
                        toDispose ??= [];
                        toDispose.Add(p);
                        tracker.Cursors[i].ActivePrefetcher = null;
                    }
                }
                tracker.Cursors.Clear();
                if (tracker.Streams.Count > 0)
                {
                    streamsToDispose = new List<StreamingConn>(tracker.Streams);
                    tracker.Streams.Clear();
                }
            }
            if (toDispose is not null)
            {
                for (int i = 0; i < toDispose.Count; i++)
                {
                    toDispose[i].Dispose();
                }
            }
            if (streamsToDispose is not null)
            {
                for (int i = 0; i < streamsToDispose.Count; i++)
                {
                    streamsToDispose[i].Dispose();
                }
            }
        }
        foreach (var pool in _pools.Values)
        {
            while (pool.TryTake(out PooledConn? conn))
            {
                conn.Dispose();
            }
        }
    }

    private readonly record struct EndpointKey(string Host, int Port, bool IsHttps);

    private sealed class StreamCursor
    {
        public long LastEnd = -1;
        public int ConsecutiveHits;
        public long LastAccessTick;
        public bool IsHeadStart;
        public ParallelReadAhead? ActivePrefetcher;
    }

    /// <summary>
    /// Hands a large contiguous read that was served from a single-socket <see cref="StreamingConn"/>
    /// over to the multi-slot <see cref="ParallelReadAhead"/>. One TCP stream copied on the callback
    /// thread tops out well below what 6 parallel keep-alive range fetches deliver, so sustained
    /// sequential reads (&gt;= 256 KB blocks) go back to the parallel prefetcher, exactly as they did
    /// before the streaming cursor existed. Small reads (e.g. 8 KB demuxer reads) keep the stream.
    /// Returns true when a prefetcher now covers the next block, so the caller can close the stream.
    /// </summary>
    private bool TryHandOffToReadAhead(
        SeqTracker tracker,
        Uri url,
        EndpointKey endpoint,
        byte[] prefix,
        long offset,
        int requestedLength,
        int got,
        string? expectedStrongETag,
        long waitedTicks,
        long streamedBytes,
        out long streamKeeps)
    {
        streamKeeps = 0;
        if (requestedLength < 256 * 1024 || got < requestedLength || Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        // Parallel fetches only help a distant link when this connection is held back by its receive
        // window. Slower than that, the link itself is the limit, and fetches further ahead would
        // take bandwidth from the block the reader is waiting for. Well above one window per round
        // trip, the server was only slow to answer, and another request would wait for that again.
        double rttMs = HopTimingTracker.TicksToMs(Volatile.Read(ref _lastRttTicks));
        if (rttMs >= WanRttMs)
        {
            double bytesPerRoundTrip = streamedBytes * rttMs / HopTimingTracker.TicksToMs(waitedTicks);
            if (streamedBytes < ReceiveWindowBytes || bytesPerRoundTrip is < ReceiveWindowBytes / 2 or > ReceiveWindowBytes * 2.0)
            {
                return false;
            }
            // The next window is already on its way, so the stream delivers it while the
            // read-ahead, which starts behind it, waits out its first round trip.
            streamKeeps = ReceiveWindowBytes;
        }

        long nextOffset = offset + got + streamKeeps;
        long knownFileSize = Volatile.Read(ref tracker.FileSize);
        if (knownFileSize > 0 && nextOffset >= knownFileSize)
        {
            return false;
        }

        RecordSequentialProgress(tracker, url, endpoint, prefix, offset, requestedLength, got, expectedStrongETag, streamKeeps);

        lock (tracker.Sync)
        {
            for (int i = 0; i < tracker.Cursors.Count; i++)
            {
                if (tracker.Cursors[i].ActivePrefetcher is { } p && p.CanServe(nextOffset, expectedStrongETag))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private bool TryServeFromStreamingConn(
        SeqTracker tracker,
        Uri url,
        EndpointKey endpoint,
        byte[] prefix,
        long offset,
        Span<byte> destination,
        string? expectedStrongETag,
        out int bytesRead)
    {
        bytesRead = 0;
        long knownFileSize = Volatile.Read(ref tracker.FileSize);
        StreamingConn? stream = null;
        StreamingConn? exhaustedShort = null;
        lock (tracker.Sync)
        {
            for (int i = tracker.Streams.Count - 1; i >= 0; i--)
            {
                StreamingConn s = tracker.Streams[i];
                if (s.NextOffset == offset &&
                    string.Equals(s.ExpectedStrongETag, expectedStrongETag, StringComparison.Ordinal))
                {
                    tracker.Streams.RemoveAt(i);
                    // Never return a mid-file short read at a 64 MiB window boundary; only serve
                    // if the remaining window covers destination.Length (or reaches true EOF).
                    if (s.Remaining >= destination.Length ||
                        (knownFileSize > 0 && s.NextOffset + s.Remaining >= knownFileSize))
                    {
                        stream = s;
                    }
                    else
                    {
                        exhaustedShort = s;
                    }
                    break;
                }
            }
        }
        if (exhaustedShort is not null)
        {
            Retire(exhaustedShort);
        }

        if (stream is null)
        {
            return false;
        }

        if (HttpTimingStamp.Current is { } stamp && stamp.FirstByteTicks == 0)
        {
            stamp.FirstByteTicks = Stopwatch.GetTimestamp();
        }

        try
        {
            int want = (int)Math.Min(destination.Length, stream.Remaining);
            int copied = 0;

            if (stream.BufferedLen > 0)
            {
                int take = Math.Min(stream.BufferedLen, want);
                stream.Conn.HdrBuf.AsSpan(stream.BufferedPos, take).CopyTo(destination);
                stream.BufferedPos += take;
                stream.BufferedLen -= take;
                copied += take;
            }

            long waitStart = Stopwatch.GetTimestamp();
            while (copied < want)
            {
                int n = stream.Conn.Receive(destination[copied..want]);
                if (n <= 0)
                {
                    stream.Dispose();
                    return false;
                }
                copied += n;
            }

            stream.WaitedTicks += Stopwatch.GetTimestamp() - waitStart;
            stream.NextOffset += copied;
            stream.Remaining -= copied;
            stream.LastAccessTick = Environment.TickCount64;
            bytesRead = copied;

            if (!stream.HandedOff &&
                TryHandOffToReadAhead(tracker, url, endpoint, prefix, offset, destination.Length, copied, expectedStrongETag, stream.WaitedTicks, stream.NextOffset - stream.StartOffset, out long keep))
            {
                stream.EndAfter(keep);
            }

            if (stream.Remaining == 0 && stream.HandedOff)
            {
                // The parallel read-ahead now owns everything after this block; the rest of this
                // single-socket window would only race it, so close the socket.
                stream.Dispose();
            }
            else if (stream.Remaining > 0 && Volatile.Read(ref _disposed) == 0)
            {
                StreamingConn? evicted = null;
                lock (tracker.Sync)
                {
                    if (tracker.Streams.Count >= SeqTracker.MaxCursors)
                    {
                        evicted = tracker.Streams[0];
                        tracker.Streams.RemoveAt(0);
                    }
                    tracker.Streams.Add(stream);
                }
                if (evicted is not null)
                {
                    Retire(evicted);
                }
            }
            else if (stream.KeepAlive && stream.Remaining == 0 && Volatile.Read(ref _disposed) == 0)
            {
                _pools.GetOrAdd(endpoint, static _ => new ConcurrentBag<PooledConn>()).Add(stream.Conn);
            }
            else
            {
                stream.Dispose();
            }

            return true;
        }
        catch
        {
            stream.Dispose();
            return false;
        }
    }

    private bool TryOpenAndReadStreamingConn(
        SeqTracker tracker,
        Uri url,
        EndpointKey endpoint,
        byte[] prefix,
        long offset,
        Span<byte> destination,
        long windowBytes,
        bool isolated,
        string? expectedStrongETag,
        int maxRetries,
        CancellationToken cancellationToken,
        out int bytesRead)
    {
        bytesRead = 0;
        long knownFileSize = Volatile.Read(ref tracker.FileSize);
        long windowEnd = knownFileSize > 0
            ? Math.Min(knownFileSize - 1, offset + windowBytes - 1)
            : offset + windowBytes - 1;
        if (windowEnd < offset)
        {
            return false;
        }

        ConcurrentBag<PooledConn> pool = _pools.GetOrAdd(endpoint, static _ => new ConcurrentBag<PooledConn>());
        int delayMs = 50;

        // Over a real 76 ms link a new connection streamed 24 MB at 14 MB/s, and one that had served
        // random reads at 7. An idle connection starts slowly again, so an isolated large read
        // takes the one used last.
        bool distant = HopTimingTracker.TicksToMs(Volatile.Read(ref _lastRttTicks)) >= WanRttMs;
        bool ownConnection = distant && windowBytes == StreamWindowBytes;
        bool preferWarm = distant && isolated && destination.Length >= ReadAheadMinReadBytes;

        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PooledConn? conn = null;
            bool reused = false;

            try
            {
                if (ownConnection
                    ? TryTakeUnused(pool, out conn)
                    : (preferWarm && TryTakeNewestTail(tracker, endpoint, out conn)) ||
                      TryTakePooled(pool, endpoint, tracker, mayReclaimTail: isolated, cancellationToken, out conn))
                {
                    reused = true;
                }
                else
                {
                    conn = Connect(endpoint);
                }

                long reqStartTicks = Stopwatch.GetTimestamp();
                int reqLen = BuildRequest(conn!.ReqBuf, prefix, offset, windowEnd);
                conn.SendRangeRequest(reqLen);

                byte[] hdr = conn.HdrBuf;
                int filled = 0;
                int headerEnd = -1;
                long firstByteTicks = 0;

                while (headerEnd < 0)
                {
                    if (filled == hdr.Length)
                    {
                        conn.Dispose();
                        return false;
                    }
                    int n = conn.Receive(hdr.AsSpan(filled));
                    if (n == 0)
                    {
                        throw new IOException("Remote server closed connection before sending HTTP headers.");
                    }
                    if (firstByteTicks == 0)
                    {
                        firstByteTicks = Stopwatch.GetTimestamp();
                        if (HttpTimingStamp.Current is { } stamp && stamp.FirstByteTicks == 0)
                        {
                            stamp.FirstByteTicks = firstByteTicks;
                        }
                    }
                    filled += n;
                    headerEnd = hdr.AsSpan(0, filled).IndexOf("\r\n\r\n"u8);
                }

                long ttfbTicks = firstByteTicks - reqStartTicks;
                if (ttfbTicks > 0)
                {
                    Volatile.Write(ref _lastRttTicks, ttfbTicks);
                }

                ReadOnlySpan<byte> headerBlock = hdr.AsSpan(0, headerEnd);
                int firstLineEnd = headerBlock.IndexOf("\r\n"u8);
                ReadOnlySpan<byte> statusLine = firstLineEnd >= 0 ? headerBlock[..firstLineEnd] : headerBlock;
                int statusCode = ParseStatusCode(statusLine);

                long contentLength = -1;
                bool keepAlive = true;
                bool chunked = false;
                ReadOnlySpan<byte> actualETag = default;

                ReadOnlySpan<byte> remaining = firstLineEnd >= 0 ? headerBlock[(firstLineEnd + 2)..] : default;
                while (!remaining.IsEmpty)
                {
                    int lineEnd = remaining.IndexOf("\r\n"u8);
                    ReadOnlySpan<byte> line = lineEnd >= 0 ? remaining[..lineEnd] : remaining;
                    remaining = lineEnd >= 0 ? remaining[(lineEnd + 2)..] : default;

                    int colon = line.IndexOf((byte)':');
                    if (colon <= 0) continue;
                    ReadOnlySpan<byte> name = line[..colon];
                    ReadOnlySpan<byte> val = TrimAscii(line[(colon + 1)..]);

                    if (EqualsAsciiIgnoreCase(name, "Content-Length"u8))
                    {
                        Utf8Parser.TryParse(val, out contentLength, out _);
                    }
                    else if (EqualsAsciiIgnoreCase(name, "Connection"u8) && EqualsAsciiIgnoreCase(val, "close"u8))
                    {
                        keepAlive = false;
                    }
                    else if (EqualsAsciiIgnoreCase(name, "Transfer-Encoding"u8) && val.IndexOf("chunked"u8) >= 0)
                    {
                        chunked = true;
                        keepAlive = false;
                    }
                    else if (expectedStrongETag is not null && EqualsAsciiIgnoreCase(name, "ETag"u8))
                    {
                        actualETag = val;
                    }
                }

                if (statusCode is 429 or 500 or 502 or 503 or 504)
                {
                    conn.Dispose();
                    conn = null;
                    if (attempt < maxRetries)
                    {
                        Thread.Sleep(delayMs);
                        delayMs = Math.Min(2000, delayMs * 2);
                        continue;
                    }
                    throw new CloudStoreException(
                        CloudStatus.STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE,
                        $"HTTP {statusCode} fetching stream range [{offset}..{windowEnd}] from '{url}'.");
                }
                if (statusCode is 401 or 403)
                {
                    conn.Dispose();
                    throw new CloudStoreException(CloudStatus.STATUS_CLOUD_FILE_ACCESS_DENIED, $"HTTP {statusCode} access denied for '{url}'.");
                }
                if (statusCode is 404 or 410 or 412 or 416)
                {
                    conn.Dispose();
                    throw new CloudStoreException(CloudStatus.STATUS_CLOUD_FILE_NOT_IN_SYNC, $"HTTP {statusCode} out-of-sync range at offset {offset} for '{url}'.");
                }
                if ((statusCode != 206 && !(statusCode == 200 && offset == 0)) || chunked || contentLength <= 0)
                {
                    conn.Dispose();
                    return false;
                }

                if (expectedStrongETag is not null && !actualETag.IsEmpty &&
                    !(actualETag.Length >= 2 && (actualETag[0] == (byte)'W' || actualETag[0] == (byte)'w') && actualETag[1] == (byte)'/'))
                {
                    string actualStr = Encoding.ASCII.GetString(actualETag);
                    if (!string.Equals(actualStr, expectedStrongETag, StringComparison.Ordinal))
                    {
                        conn.Dispose();
                        throw new CloudStoreException(
                            CloudStatus.STATUS_CLOUD_FILE_NOT_IN_SYNC,
                            $"Remote ETag changed during hydration ({expectedStrongETag} -> {actualStr}) for '{url}'.");
                    }
                }

                // A server can need tens of milliseconds to finish a long response before it answers
                // again on that connection. Connecting anew is quicker unless the link is distant.
                keepAlive &= windowBytes < StreamWindowBytes || HopTimingTracker.TicksToMs(Volatile.Read(ref _lastRttTicks)) >= WanRttMs;

                int bodyStart = headerEnd + 4;
                int alreadyInBuf = filled - bodyStart;
                int want = (int)Math.Min(destination.Length, contentLength);
                int copied = 0;
                int bufferedPos = bodyStart;
                int bufferedLen = alreadyInBuf;

                if (bufferedLen > 0)
                {
                    int take = Math.Min(bufferedLen, want);
                    hdr.AsSpan(bufferedPos, take).CopyTo(destination);
                    bufferedPos += take;
                    bufferedLen -= take;
                    copied += take;
                }

                while (copied < want)
                {
                    int n = conn.Receive(destination[copied..want]);
                    if (n == 0)
                    {
                        keepAlive = false;
                        break;
                    }
                    copied += n;
                }

                long waitedTicks = Stopwatch.GetTimestamp() - firstByteTicks;
                long leftInStream = contentLength - copied;
                bytesRead = copied;

                bool handedOff = TryHandOffToReadAhead(tracker, url, endpoint, prefix, offset, destination.Length, copied, expectedStrongETag, waitedTicks, copied, out long keep);
                if (handedOff && keep == 0)
                {
                    conn.Dispose();
                    conn = null;
                }
                else if (leftInStream > 0 && Volatile.Read(ref _disposed) == 0)
                {
                    var stream = new StreamingConn(
                        conn,
                        endpoint,
                        offset + copied,
                        leftInStream,
                        bufferedPos,
                        bufferedLen,
                        expectedStrongETag,
                        keepAlive,
                        Environment.TickCount64)
                    {
                        StartOffset = offset,
                        WaitedTicks = waitedTicks,
                    };
                    if (handedOff)
                    {
                        stream.EndAfter(keep);
                    }
                    conn = null;

                    StreamingConn? evicted = null;
                    List<StreamingConn>? stale = null;
                    long now = stream.LastAccessTick;
                    lock (tracker.Sync)
                    {
                        for (int i = tracker.Streams.Count - 1; i >= 0; i--)
                        {
                            // Small tails cost nothing to keep: their bytes are already on the way.
                            if (!tracker.Streams[i].IsDrainable && now - tracker.Streams[i].LastAccessTick > 500)
                            {
                                stale ??= new List<StreamingConn>(2);
                                stale.Add(tracker.Streams[i]);
                                tracker.Streams.RemoveAt(i);
                            }
                        }
                        if (tracker.Streams.Count >= SeqTracker.MaxCursors)
                        {
                            evicted = tracker.Streams[0];
                            tracker.Streams.RemoveAt(0);
                        }
                        tracker.Streams.Add(stream);
                    }
                    if (evicted is not null)
                    {
                        Retire(evicted);
                    }
                    if (stale is not null)
                    {
                        for (int i = 0; i < stale.Count; i++) stale[i].Dispose();
                    }
                }
                else if (keepAlive && leftInStream == 0 && Volatile.Read(ref _disposed) == 0)
                {
                    pool.Add(conn);
                    conn = null;
                }
                else
                {
                    conn.Dispose();
                    conn = null;
                }

                return true;
            }
            catch (CloudStoreException)
            {
                conn?.Dispose();
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                conn?.Dispose();
                throw;
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                conn?.Dispose();
                if (reused)
                {
                    continue;
                }
                if (attempt < maxRetries)
                {
                    Thread.Sleep(delayMs);
                    delayMs = Math.Min(2000, delayMs * 2);
                    continue;
                }
                throw new CloudStoreException(
                    CloudStatus.STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE,
                    $"Raw HTTP streaming range transfer failed for '{url}': {ex.Message}",
                    ex);
            }
        }
    }

    private sealed class StreamingConn(
        PooledConn conn,
        EndpointKey endpoint,
        long nextOffset,
        long remaining,
        int bufferedPos,
        int bufferedLen,
        string? expectedStrongETag,
        bool keepAlive,
        long lastAccessTick) : IDisposable
    {
        public readonly PooledConn Conn = conn;
        public readonly EndpointKey Endpoint = endpoint;
        public long NextOffset = nextOffset;
        public long Remaining = remaining;
        public int BufferedPos = bufferedPos;
        public int BufferedLen = bufferedLen;
        public readonly string? ExpectedStrongETag = expectedStrongETag;
        public bool KeepAlive { get; private set; } = keepAlive;
        public long LastAccessTick = lastAccessTick;

        /// <summary>Where the stream began and how long readers waited for its bytes: how fast the connection runs.</summary>
        public long StartOffset { get; init; }
        public long WaitedTicks { get; set; }

        /// <summary>True once a read-ahead covers everything after this stream's remaining bytes.</summary>
        public bool HandedOff { get; private set; }

        /// <summary>Serves only <paramref name="bytes"/> more. The connection then still holds unread data, so it can't be reused.</summary>
        public void EndAfter(long bytes)
        {
            HandedOff = true;
            if (bytes < Remaining)
            {
                Remaining = bytes;
                KeepAlive = false;
            }
        }

        /// <summary>True when so little is unread that receiving it beats opening a new connection.</summary>
        public bool IsDrainable => KeepAlive && Remaining <= MaxDrainBytes;

        public void Dispose() => Conn.Dispose();
    }

    /// <summary>One contiguous run of reads. <see cref="SeqTracker.Sync"/> guards the public fields above <c>_doneTo</c>.</summary>
    private sealed class ReadRun(long start)
    {
        public readonly long Start = start;
        public long End = start;
        public int Reads;
        public long LastUse;
        private long _doneTo = start;

        /// <summary>True while one streaming connection serves the run, in order.</summary>
        public volatile bool Streaming;

        /// <summary>Waits until the reads before <paramref name="offset"/> have left the stream.</summary>
        public void WaitForStream(long offset, CancellationToken cancellationToken)
        {
            lock (this)
            {
                while (Streaming && _doneTo < offset)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Monitor.Wait(this, 25);
                }
            }
        }

        public void Complete(long end)
        {
            lock (this)
            {
                _doneTo = Math.Max(_doneTo, end);
                Monitor.PulseAll(this);
            }
        }
    }

    private sealed class SeqTracker
    {
        public const int MaxCursors = 8;
        public readonly Lock Sync = new();
        public readonly List<StreamCursor> Cursors = new(MaxCursors);
        public readonly List<StreamingConn> Streams = new(MaxCursors);
        public long FileSize;

        private readonly ReadRun?[] _runs = new ReadRun?[MaxCursors];
        private long _runClock;
        private int _inFlight;

        /// <summary>Marks the end of a read that <see cref="NoteRead"/> recorded.</summary>
        public void EndRead()
        {
            lock (Sync)
            {
                _inFlight--;
            }
        }

        /// <summary>
        /// Records a read and returns the contiguous run it continues, with how many reads and bytes
        /// came directly before it (0 and 0 for an isolated read). Called before the read is served,
        /// so chunks of one large request that are fetched in parallel still count as one run.
        /// </summary>
        public ReadRun NoteRead(long offset, int length, out int priorReads, out long priorBytes, out bool othersInFlight)
        {
            lock (Sync)
            {
                othersInFlight = _inFlight > 0;
                _inFlight++;
                int slot = 0;
                ReadRun? run = null;
                for (int i = 0; i < _runs.Length; i++)
                {
                    if (_runs[i] is { } known && known.End == offset)
                    {
                        slot = i;
                        run = known;
                        break;
                    }
                    if ((_runs[i]?.LastUse ?? 0) < (_runs[slot]?.LastUse ?? 0))
                    {
                        slot = i;
                    }
                }
                _runs[slot] = run ??= new ReadRun(offset);
                priorReads = run.Reads;
                priorBytes = run.End - run.Start;
                run.End = offset + length;
                run.Reads = priorReads == int.MaxValue ? priorReads : priorReads + 1;
                run.LastUse = ++_runClock;
                return run;
            }
        }

        /// <summary>Removes and returns the oldest or newest stream to this endpoint with only a small tail left.</summary>
        public StreamingConn? TakeTail(EndpointKey endpoint, bool newest)
        {
            lock (Sync)
            {
                for (int n = 0; n < Streams.Count; n++)
                {
                    int i = newest ? Streams.Count - 1 - n : n;
                    if (Streams[i].IsDrainable && Streams[i].Endpoint.Equals(endpoint))
                    {
                        StreamingConn s = Streams[i];
                        Streams.RemoveAt(i);
                        return s;
                    }
                }
            }
            return null;
        }
    }

    /// <summary>
    /// Multi-stream parallel keep-alive HTTP/1.1 range prefetcher backed by pooled POH buffers.
    /// Scales slot size (2 MiB local, 4 MiB WAN) and slot count (6 single-stream, 2 multi-stripe)
    /// so sequential WAN downloads saturate high-RTT links and 8-stripe parallel reads never thrash.
    /// </summary>
    private sealed class ParallelReadAhead : IDisposable
    {
        private readonly RawHttpRangeClient _owner;
        private readonly Uri _url;
        private readonly EndpointKey _endpoint;
        private readonly byte[] _prefix;
        private readonly long _baseOffset;
        private readonly long _knownFileSize;
        private readonly string? _expectedStrongETag;
        private readonly int _slotSize;
        private readonly int _numSlots;
        private readonly Slot[] _slots;
        private long _cursorBlock;
        private int _promoted;
        private volatile bool _disposed;

        public Uri Url => _url;
        public EndpointKey Endpoint => _endpoint;
        public byte[] Prefix => _prefix;

        public bool TryTriggerPromotion(out long nextStartOffset)
        {
            nextStartOffset = 0;
            if (_slotSize == 1 * 1024 * 1024 &&
                _numSlots == 2 &&
                Volatile.Read(ref _cursorBlock) >= 1 &&
                Interlocked.CompareExchange(ref _promoted, 1, 0) == 0)
            {
                nextStartOffset = _baseOffset + (long)_numSlots * _slotSize;
                return true;
            }
            return false;
        }

        public ParallelReadAhead(
            RawHttpRangeClient owner,
            Uri url,
            EndpointKey endpoint,
            byte[] prefix,
            long startOffset,
            string? expectedStrongETag,
            int slotSize = 2 * 1024 * 1024,
            int numSlots = 6,
            long knownFileSize = 0)
        {
            _owner = owner;
            _url = url;
            _endpoint = endpoint;
            _prefix = prefix;
            _baseOffset = startOffset;
            _knownFileSize = knownFileSize;
            _expectedStrongETag = expectedStrongETag;
            _slotSize = slotSize;
            _numSlots = numSlots;
            _slots = new Slot[numSlots];
            Volatile.Write(ref owner._readAheadLastUse, Environment.TickCount64);
            Interlocked.Increment(ref owner._activePrefetchers);

            for (int i = 0; i < _numSlots; i++)
            {
                var slot = new Slot(PinnedBufferPool.Rent(_slotSize));
                _slots[i] = slot;
                DispatchFetch(slot, startOffset + (long)i * _slotSize);
            }
        }

        private volatile bool _hasFailed;
        public bool HasFailed => _hasFailed;

        public bool CanServe(long offset, string? expectedStrongETag)
        {
            if (_disposed || offset < _baseOffset)
            {
                return false;
            }
            if (!string.Equals(_expectedStrongETag, expectedStrongETag, StringComparison.Ordinal))
            {
                return false;
            }
            long block = (offset - _baseOffset) / _slotSize;
            long blockStart = _baseOffset + block * _slotSize;
            return _slots[block % _numSlots].MatchesBlock(blockStart);
        }

        public bool TryRead(long offset, Span<byte> destination, CancellationToken cancellationToken, out int totalCopied)
        {
            totalCopied = 0;
            if (_disposed || offset < _baseOffset)
            {
                return false;
            }

            if (HttpTimingStamp.Current is { } stamp && stamp.FirstByteTicks == 0)
            {
                stamp.FirstByteTicks = Stopwatch.GetTimestamp();
            }

            Volatile.Write(ref _owner._readAheadLastUse, Environment.TickCount64);
            long curOff = offset;
            int remaining = destination.Length;

            while (remaining > 0)
            {
                long block = (curOff - _baseOffset) / _slotSize;
                long blockStart = _baseOffset + block * _slotSize;
                Slot slot = _slots[block % _numSlots];

                // Wait only for the bytes this read needs, not for the whole slot: on a link that the
                // slots share, a full slot can take seconds.
                int needed = (int)Math.Min(_slotSize, curOff - blockStart + remaining);
                if (!slot.TryAcquireRead(blockStart, needed, cancellationToken, out int validLen))
                {
                    return false;
                }

                bool exhaustedSlot;
                try
                {
                    int inSlotOffset = (int)(curOff - blockStart);
                    int avail = validLen - inSlotOffset;
                    if (avail <= 0)
                    {
                        // Reached EOF inside this slot
                        return true;
                    }

                    int take = Math.Min(remaining, avail);
                    slot.Buffer.AsSpan(inSlotOffset, take).CopyTo(destination.Slice(totalCopied, take));
                    totalCopied += take;
                    curOff += take;
                    remaining -= take;

                    bool allConsumed = slot.RecordConsumedAndCheckExhausted(take, _slotSize);
                    bool inOrderTail = (inSlotOffset + take) >= _slotSize &&
                                       block == Volatile.Read(ref _cursorBlock);
                    exhaustedSlot = allConsumed || inOrderTail;
                    if (validLen < _slotSize && (inSlotOffset + take) >= validLen)
                    {
                        // Short slot = EOF reached
                        return true;
                    }
                }
                finally
                {
                    slot.ReleaseRead();
                }

                if (exhaustedSlot && !_disposed)
                {
                    Interlocked.CompareExchange(ref _cursorBlock, block + 1, block);
                    if (Volatile.Read(ref _promoted) == 0)
                    {
                        long nextBlockStart = blockStart + (long)_numSlots * _slotSize;
                        DispatchFetch(slot, nextBlockStart);
                    }
                }
            }

            return true;
        }

        private void DispatchFetch(Slot slot, long startOffset)
        {
            if (_disposed || (_knownFileSize > 0 && startOffset >= _knownFileSize) || !slot.BeginFetch(startOffset))
            {
                return;
            }

            ThreadPool.UnsafeQueueUserWorkItem(
                static state => state.Self.RunFetch(state.Slot, state.StartOffset),
                (Self: this, Slot: slot, StartOffset: startOffset),
                preferLocal: false);
        }

        private void RunFetch(Slot slot, long startOffset)
        {
            try
            {
                if (_disposed || Volatile.Read(ref _owner._disposed) != 0)
                {
                    slot.CompleteFetch(startOffset, failed: true, validLen: 0);
                    return;
                }

                int got = _owner.FetchRangeCore(
                    _url,
                    _endpoint,
                    _prefix,
                    startOffset,
                    slot.Buffer.AsSpan(0, _slotSize),
                    _expectedStrongETag,
                    maxRetries: 1,
                    slot.Progress,
                    CancellationToken.None);

                slot.CompleteFetch(startOffset, failed: false, validLen: got);
            }
            catch (CloudStoreException ex) when (ex.CloudStatusCode == CloudStatus.STATUS_CLOUD_FILE_NOT_IN_SYNC)
            {
                // 416 at EOF or ETag mismatch: fail slot so caller falls back cleanly
                _hasFailed = true;
                slot.CompleteFetch(startOffset, failed: true, validLen: 0);
            }
            catch
            {
                _hasFailed = true;
                slot.CompleteFetch(startOffset, failed: true, validLen: 0);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            Interlocked.Decrement(ref _owner._activePrefetchers);
            for (int i = 0; i < _numSlots; i++)
            {
                _slots[i].Dispose();
            }
        }

        private sealed class Slot(byte[] buffer) : IDisposable
        {
            public readonly byte[] Buffer = buffer;
            private readonly object _monitor = new();
            private long _startOffset = -1;
            private int _validLen;
            private int _consumedBytes;
            private int _state; // 0 = idle, 1 = filling, 2 = ready, 3 = failed
            private int _refs = 1; // 1 for Dispose; +1 per in-flight fetch or active reader
            private int _wanted = int.MaxValue; // fewest bytes any waiting reader needs
            private bool _disposed;
            private Action<int>? _progress;

            public Action<int> Progress => _progress ??= ReportProgress;

            public bool MatchesBlock(long expectedStart)
            {
                if (_disposed)
                {
                    return false;
                }
                if (Volatile.Read(ref _startOffset) != expectedStart)
                {
                    return false;
                }
                int st = Volatile.Read(ref _state);
                return st == 1 || st == 2;
            }

            public bool RecordConsumedAndCheckExhausted(int bytes, int slotSize)
                => Interlocked.Add(ref _consumedBytes, bytes) >= slotSize;

            public bool BeginFetch(long startOffset)
            {
                lock (_monitor)
                {
                    if (_disposed)
                    {
                        return false;
                    }
                    _startOffset = startOffset;
                    _validLen = 0;
                    _consumedBytes = 0;
                    _wanted = int.MaxValue;
                    _state = 1;
                    _refs++;
                    return true;
                }
            }

            public void CompleteFetch(long startOffset, bool failed, int validLen)
            {
                bool returnBuf = false;
                lock (_monitor)
                {
                    if (_startOffset == startOffset)
                    {
                        _validLen = validLen;
                        _state = failed ? 3 : 2;
                        Monitor.PulseAll(_monitor);
                    }
                    if (--_refs == 0)
                    {
                        returnBuf = true;
                    }
                }
                if (returnBuf)
                {
                    PinnedBufferPool.Return(Buffer);
                }
            }

            /// <summary>
            /// Publishes how much of the current fetch has arrived. Only the fetch in progress calls it,
            /// and a retry never lowers it: those bytes were already checked and may have been read.
            /// </summary>
            private void ReportProgress(int received)
            {
                lock (_monitor)
                {
                    if (_state == 1 && received > _validLen)
                    {
                        _validLen = received;
                        if (received >= _wanted)
                        {
                            _wanted = int.MaxValue;
                            Monitor.PulseAll(_monitor);
                        }
                    }
                }
            }

            /// <summary>
            /// Waits until the first <paramref name="needed"/> bytes have arrived, or the fetch ended.
            /// A shorter <paramref name="validLen"/> therefore means the end of the file.
            /// </summary>
            public bool TryAcquireRead(long expectedStart, int needed, CancellationToken ct, out int validLen)
            {
                validLen = 0;
                // Quick spin before taking monitor
                var spin = new SpinWait();
                for (int i = 0; i < 32; i++)
                {
                    if (Volatile.Read(ref _state) != 1 || Volatile.Read(ref _validLen) >= needed)
                    {
                        break;
                    }
                    spin.SpinOnce(-1);
                }

                lock (_monitor)
                {
                    while (!_disposed && _startOffset == expectedStart && _state == 1 && _validLen < needed)
                    {
                        _wanted = Math.Min(_wanted, needed);
                        if (ct.IsCancellationRequested)
                        {
                            ct.ThrowIfCancellationRequested();
                        }
                        Monitor.Wait(_monitor, 25);
                    }

                    if (_disposed || _startOffset != expectedStart || (_state != 2 && !(_state == 1 && _validLen >= needed)))
                    {
                        return false;
                    }

                    _refs++;
                    validLen = _validLen;
                    return true;
                }
            }

            public void ReleaseRead()
            {
                bool returnBuf = false;
                lock (_monitor)
                {
                    if (--_refs == 0)
                    {
                        returnBuf = true;
                    }
                }
                if (returnBuf)
                {
                    PinnedBufferPool.Return(Buffer);
                }
            }

            public void Dispose()
            {
                bool returnBuf = false;
                lock (_monitor)
                {
                    if (_disposed)
                    {
                        return;
                    }
                    _disposed = true;
                    Monitor.PulseAll(_monitor);
                    if (--_refs == 0)
                    {
                        returnBuf = true;
                    }
                }
                if (returnBuf)
                {
                    PinnedBufferPool.Return(Buffer);
                }
            }
        }
    }

    private sealed class PooledConn(Socket socket, SslStream? ssl) : IDisposable
    {
        public readonly byte[] ReqBuf = new byte[8192];
        public readonly byte[] HdrBuf = new byte[8192];

        /// <summary>Bytes of the previous response still to be received before this connection can be reused.</summary>
        public int UnreadBytes;

        /// <summary>Receives and discards <see cref="UnreadBytes"/>. False when the connection is unusable.</summary>
        public bool TryDrain()
        {
            if (UnreadBytes == 0)
            {
                return true;
            }
            byte[] scratch = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                while (UnreadBytes > 0)
                {
                    int n = Receive(scratch.AsSpan(0, Math.Min(scratch.Length, UnreadBytes)));
                    if (n <= 0)
                    {
                        return false;
                    }
                    UnreadBytes -= n;
                }
                return true;
            }
            catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
            {
                return false;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }

        /// <summary>True once this connection carried a range request.</summary>
        public bool ServedRange { get; private set; }

        /// <summary>Sends the range request that <see cref="BuildRequest"/> left in <see cref="ReqBuf"/>.</summary>
        public void SendRangeRequest(int length)
        {
            ServedRange = true;
            SendAll(ReqBuf.AsSpan(0, length));
        }

        public void SendAll(ReadOnlySpan<byte> data)
        {
            if (ssl is not null)
            {
                ssl.Write(data);
                return;
            }
            int sent = 0;
            while (sent < data.Length)
            {
                int n = socket.Send(data[sent..], SocketFlags.None);
                if (n <= 0) throw new IOException("Socket send returned 0.");
                sent += n;
            }
        }

        public int Receive(Span<byte> destination)
            => ssl is not null
                ? ssl.Read(destination)
                : socket.Receive(destination, SocketFlags.None);

        public void Dispose()
        {
            try { ssl?.Dispose(); } catch { }
            try { socket.Dispose(); } catch { }
        }
    }
}
