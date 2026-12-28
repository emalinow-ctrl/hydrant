namespace Hydrant.Core;

public sealed record FaultInjectionOptions(
    int LatencyMs = 0,
    int JitterMs = 0,
    double FailRate = 0.0,
    int FailStatus = CloudStatus.STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE,
    int Seed = 42);

/// <summary>
/// Wraps an <see cref="IBlobStore"/> with deterministic latency, jitter, and STATUS_CLOUD_FILE_* fault injection.
/// </summary>
public sealed class FaultInjectingStore : IBlobStore
{
    private readonly IBlobStore _inner;
    private readonly FaultInjectionOptions _options;
    private readonly Lock _rngLock = new();
    private readonly Random _rng;

    public FaultInjectingStore(IBlobStore inner, FaultInjectionOptions options)
    {
        _inner = inner;
        _options = options;
        _rng = new Random(options.Seed);
    }

    public async ValueTask<byte[]> ReadRangeAsync(
        string sha256Hex,
        long offset,
        int length,
        CancellationToken cancellationToken)
    {
        int delayMs = 0;
        bool shouldFail = false;

        lock (_rngLock)
        {
            if (_options.LatencyMs > 0 || _options.JitterMs > 0)
            {
                int jitter = _options.JitterMs > 0 ? _rng.Next(0, _options.JitterMs + 1) : 0;
                delayMs = Math.Max(0, _options.LatencyMs + jitter);
            }

            if (_options.FailRate > 0.0)
            {
                shouldFail = _rng.NextDouble() < _options.FailRate;
            }
        }

        if (delayMs > 0)
        {
            await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (shouldFail)
        {
            throw new CloudStoreException(
                _options.FailStatus,
                $"Injected cloud failure ({CloudStatus.Format(_options.FailStatus)}) at offset={offset}, len={length}.");
        }

        return await _inner.ReadRangeAsync(sha256Hex, offset, length, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<int> ReadRangeAsync(
        string sha256Hex,
        long offset,
        Memory<byte> destination,
        CancellationToken cancellationToken)
    {
        int delayMs = 0;
        bool shouldFail = false;

        lock (_rngLock)
        {
            if (_options.LatencyMs > 0 || _options.JitterMs > 0)
            {
                int jitter = _options.JitterMs > 0 ? _rng.Next(0, _options.JitterMs + 1) : 0;
                delayMs = Math.Max(0, _options.LatencyMs + jitter);
            }

            if (_options.FailRate > 0.0)
            {
                shouldFail = _rng.NextDouble() < _options.FailRate;
            }
        }

        if (delayMs > 0)
        {
            await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (shouldFail)
        {
            throw new CloudStoreException(
                _options.FailStatus,
                $"Injected cloud failure ({CloudStatus.Format(_options.FailStatus)}) at offset={offset}, len={destination.Length}.");
        }

        return await _inner.ReadRangeAsync(sha256Hex, offset, destination, cancellationToken).ConfigureAwait(false);
    }
}
