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
    private Task? _loop;
    private int _disposed;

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

    /// <summary>Every pull, upload, delete, rename, conflict and failure, from both sides. Handlers must not throw.</summary>
    public event Action<SyncEvent>? Progress;

    /// <summary>Raised after each background round. Handlers must not throw.</summary>
    public event Action<SyncRunResult>? RoundCompleted;

    /// <summary>Raised when a background round fails as a whole, for example when the remote cannot be listed.</summary>
    public event Action<Exception>? RoundFailed;

    public async Task<SyncRunResult> RunOnceAsync(CancellationToken cancellationToken)
    {
        await _round.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            PullRunResult pull = await _pull.RunOnceAsync(cancellationToken).ConfigureAwait(false);
            UploadRunResult push = await _push.RunOnceAsync(cancellationToken).ConfigureAwait(false);
            return new SyncRunResult(pull, push);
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
        _loop = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(interval);
            do
            {
                try
                {
                    SyncRunResult r = await RunOnceAsync(_stop.Token).ConfigureAwait(false);
                    try { RoundCompleted?.Invoke(r); } catch (Exception) { }
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    try { RoundFailed?.Invoke(ex); } catch (Exception) { }
                }
            }
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false));
        });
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
