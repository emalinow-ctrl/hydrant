using System.Diagnostics;

namespace Hydrant.Core;

/// <summary>
/// Token-bucket bandwidth limiter wrapping any <see cref="IBlobStore"/> (<c>--max-mbps</c>).
/// Caps sustained upstream read throughput to a configured megabytes-per-second rate while
/// allowing a small initial burst (1 second or 1 MiB, whichever is larger) and honoring cancellation.
/// </summary>
public sealed class RateLimitedBlobStore : IBlobStore
{
    private readonly IBlobStore _inner;
    private readonly double _bytesPerSecond;
    private readonly double _burstBytes;
    private readonly Lock _lock = new();
    private double _tokens;
    private long _lastRefillTicks;
    private long _totalThrottledMs;
    private long _totalBytesPassed;

    public double MaxMegabytesPerSecond => _bytesPerSecond / (1024.0 * 1024.0);
    public long TotalThrottledMilliseconds => Interlocked.Read(ref _totalThrottledMs);
    public long TotalBytesPassed => Interlocked.Read(ref _totalBytesPassed);

    public RateLimitedBlobStore(IBlobStore inner, double maxMegabytesPerSecond)
    {
        ArgumentNullException.ThrowIfNull(inner);
        if (double.IsNaN(maxMegabytesPerSecond) || double.IsInfinity(maxMegabytesPerSecond) || maxMegabytesPerSecond <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxMegabytesPerSecond), "Bandwidth limit must be a positive finite number of MB/s.");
        }

        _inner = inner;
        _bytesPerSecond = maxMegabytesPerSecond * 1024.0 * 1024.0;
        _burstBytes = Math.Max(256.0 * 1024.0, Math.Min(_bytesPerSecond, 4.0 * 1024.0 * 1024.0));
        _tokens = _burstBytes;
        _lastRefillTicks = Stopwatch.GetTimestamp();
    }

    public async ValueTask<byte[]> ReadRangeAsync(string sha256Hex, long offset, int length, CancellationToken cancellationToken)
    {
        if (length <= 0)
        {
            return [];
        }
        await AcquireTokensAsync(length, cancellationToken).ConfigureAwait(false);
        byte[] data = await _inner.ReadRangeAsync(sha256Hex, offset, length, cancellationToken).ConfigureAwait(false);
        Interlocked.Add(ref _totalBytesPassed, data.Length);
        return data;
    }

    public async ValueTask<int> ReadRangeAsync(string sha256Hex, long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        if (destination.IsEmpty)
        {
            return 0;
        }
        await AcquireTokensAsync(destination.Length, cancellationToken).ConfigureAwait(false);
        int read = await _inner.ReadRangeAsync(sha256Hex, offset, destination, cancellationToken).ConfigureAwait(false);
        Interlocked.Add(ref _totalBytesPassed, read);
        return read;
    }

    private async ValueTask AcquireTokensAsync(int bytesRequested, CancellationToken cancellationToken)
    {
        int waitMs;
        lock (_lock)
        {
            long now = Stopwatch.GetTimestamp();
            double elapsedSec = Stopwatch.GetElapsedTime(_lastRefillTicks, now).TotalSeconds;
            if (elapsedSec > 0)
            {
                _tokens = Math.Min(_burstBytes, _tokens + elapsedSec * _bytesPerSecond);
                _lastRefillTicks = now;
            }

            _tokens -= bytesRequested;
            if (_tokens >= 0)
            {
                return;
            }

            double deficitBytes = -_tokens;
            waitMs = Math.Max(1, (int)Math.Ceiling((deficitBytes / _bytesPerSecond) * 1000.0));
        }

        Interlocked.Add(ref _totalThrottledMs, waitMs);
        await Task.Delay(waitMs, cancellationToken).ConfigureAwait(false);
    }
}
