namespace Hydrant.Core;

public sealed record SyncRunResult(PullRunResult Pull, UploadRunResult Push);

/// <summary>
/// Two-way sync for one sync root: each round pulls remote changes, then pushes local ones. Rounds never overlap,
/// so the two sides never race over the same file.
/// </summary>
public sealed class SyncEngine : IAsyncDisposable
{
    private readonly RemoteChangePuller _pull;
    private readonly UploadPipeline _push;
    private readonly SemaphoreSlim _round = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly System.Threading.Channels.Channel<bool> _wake =
        System.Threading.Channels.Channel.CreateBounded<bool>(new System.Threading.Channels.BoundedChannelOptions(1)
        {
            FullMode = System.Threading.Channels.BoundedChannelFullMode.DropWrite,
            SingleReader = true,
        });
    private Task? _loop;
    private int _disposed;

    /// <summary>How long a requested round waits for more changes before it runs, so a burst of saves is one round.</summary>
    public TimeSpan RequestDebounce { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Asks the background loop for a round soon, for example because a file was just closed after writing. Safe to
    /// call from any thread, often: requests made while one is pending are merged.
    /// </summary>
    public void RequestRound() => _wake.Writer.TryWrite(true);

    public SyncEngine(
        ISyncJournal journal,
        IMutableBlobStore store,
        IRemoteSnapshotSource remote,
        SyncStateStore state,
        string localRoot,
        UploadPipelineOptions? options = null,
        IConflictResolver? resolver = null)
    {
        _pull = new RemoteChangePuller(journal, remote, state, localRoot, options, resolver);
        _push = new UploadPipeline(journal, store, state, localRoot, options);
        _pull.Progress += e => Progress?.Invoke(e);
        _push.Progress += e => Progress?.Invoke(e);
    }

    /// <summary>Peak bytes held by upload part buffers, for benchmarks.</summary>
    public long PeakBufferedBytes => _push.PeakBufferedBytes;

    /// <summary>Every pull, upload, delete, rename, conflict and failure, from both sides. Handlers must not throw.</summary>
    public event Action<SyncEvent>? Progress;

    /// <summary>Raised after each background round. Handlers must not throw.</summary>
    public event Action<SyncRunResult>? RoundCompleted;

    /// <summary>Raised when a background round fails as a whole, for example when the remote cannot be listed.</summary>
    public event Action<Exception>? RoundFailed;

    private static readonly PullRunResult NoPull = new(0, 0, 0, 0, 0, 0, 0, []);

    public Task<SyncRunResult> RunOnceAsync(CancellationToken cancellationToken) => RunRoundAsync(pull: true, cancellationToken);

    /// <summary>Sends local changes only, without listing the remote. What a requested round does.</summary>
    public Task<SyncRunResult> PushOnceAsync(CancellationToken cancellationToken) => RunRoundAsync(pull: false, cancellationToken);

    private async Task<SyncRunResult> RunRoundAsync(bool pull, CancellationToken cancellationToken)
    {
        await _round.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            PullRunResult pulled = pull ? await _pull.RunOnceAsync(cancellationToken).ConfigureAwait(false) : NoPull;
            UploadRunResult push = await _push.RunOnceAsync(cancellationToken).ConfigureAwait(false);
            return new SyncRunResult(pulled, push);
        }
        finally
        {
            _round.Release();
        }
    }

    /// <summary>Starts rounds every <paramref name="interval"/> until disposed.</summary>
    public void Start(TimeSpan interval)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        if (_loop is not null)
        {
            throw new InvalidOperationException("The sync loop is already running.");
        }
        CancellationToken ct = _stop.Token;
        _loop = Task.Run(async () =>
        {
            Task<bool>? wake = null;
            bool pullNext = true;
            long lastPull = 0;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    // A timer round pulls and pushes; a requested round only pushes, so closing files never lists the remote.
                    if (pullNext)
                    {
                        lastPull = Environment.TickCount64;
                    }
                    SyncRunResult r = await RunRoundAsync(pullNext, ct).ConfigureAwait(false);
                    try { RoundCompleted?.Invoke(r); } catch (Exception) { }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    try { RoundFailed?.Invoke(ex); } catch (Exception) { }
                }

                // Next round on the timer, or sooner when a change asks for one.
                wake ??= _wake.Reader.WaitToReadAsync(ct).AsTask();
                // A steady stream of requests must not starve the pull, so the timer counts from the last pull.
                TimeSpan untilPull = interval - TimeSpan.FromMilliseconds(Environment.TickCount64 - lastPull);
                Task timer = Task.Delay(untilPull > TimeSpan.Zero ? untilPull : TimeSpan.Zero, ct);
                Task first = await Task.WhenAny(timer, wake).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    return;
                }
                pullNext = first != wake || Environment.TickCount64 - lastPull >= (long)interval.TotalMilliseconds;
                if (first == wake)
                {
                    wake = null;
                    try
                    {
                        await Task.Delay(RequestDebounce, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    while (_wake.Reader.TryRead(out _))
                    {
                    }
                }
            }
        }, CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
        _stop.Dispose();
        _round.Dispose();
    }
}
