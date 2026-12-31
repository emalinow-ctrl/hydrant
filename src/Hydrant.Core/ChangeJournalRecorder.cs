using System.Threading.Channels;

namespace Hydrant.Core;

/// <summary>
/// Writes every change a host reports into the sync journal, off the host's callback thread.
/// </summary>
/// <remarks>
/// The host's handler only enqueues, so a kernel callback never waits on a disk flush. A background loop appends
/// records in arrival order; because <see cref="FileSyncJournal"/> groups concurrent appends into one flush, a burst
/// of closes costs about one flush. A <see cref="HostChangeKind.Closed"/> change is recorded as a
/// <see cref="JournalRecordKind.Write"/> candidate with detail <c>"close"</c>: the host cannot tell whether the file
/// was written, so the sync engine confirms it later against the file's in-sync state and content hash.
/// Phase 2 only observes: nothing reads these records to upload yet.
/// </remarks>
public sealed class ChangeJournalRecorder : IAsyncDisposable
{
    public const string CloseDetail = "close";

    private readonly ISyncJournal _journal;
    private readonly IChangeFeed _feed;
    private readonly Channel<HostChange> _queue;
    private readonly Task _loop;
    private long _recorded;
    private long _failed;

    public ChangeJournalRecorder(ISyncJournal journal, IChangeFeed feed)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(feed);
        _journal = journal;
        _feed = feed;
        _queue = Channel.CreateUnbounded<HostChange>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        _feed.Changed += OnChanged;
        _loop = Task.Run(RunAsync);
    }

    /// <summary>Changes written to the journal.</summary>
    public long Recorded => Interlocked.Read(ref _recorded);

    /// <summary>Changes the journal refused, for example because the disk was full.</summary>
    public long Failed => Interlocked.Read(ref _failed);

    /// <summary>Raised after a change fails to reach the journal. Handlers must not throw.</summary>
    public event Action<HostChange, Exception>? RecordFailed;

    private void OnChanged(HostChange change) => _queue.Writer.TryWrite(change);

    internal static JournalRecord ToRecord(in HostChange change) => change.Kind switch
    {
        HostChangeKind.Closed => new JournalRecord(
            0, JournalRecordKind.Write, change.RelativePath, null, RemoteVersion.None, CloseDetail, change.TimestampUtcTicks),
        HostChangeKind.Deleted => new JournalRecord(
            0, JournalRecordKind.Delete, change.RelativePath, null, RemoteVersion.None, null, change.TimestampUtcTicks),
        HostChangeKind.Renamed => new JournalRecord(
            0, JournalRecordKind.Rename, change.RelativePath, change.NewRelativePath, RemoteVersion.None, null, change.TimestampUtcTicks),
        _ => throw new ArgumentOutOfRangeException(nameof(change), change.Kind, "Unknown host change kind."),
    };

    private async Task RunAsync()
    {
        await foreach (HostChange change in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                await _journal.AppendAsync(ToRecord(change), CancellationToken.None).ConfigureAwait(false);
                Interlocked.Increment(ref _recorded);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _failed);
                try
                {
                    RecordFailed?.Invoke(change, ex);
                }
                catch
                {
                }
            }
        }
    }

    /// <summary>Stops listening and waits until every change already queued is in the journal.</summary>
    public async ValueTask DisposeAsync()
    {
        _feed.Changed -= OnChanged;
        _queue.Writer.TryComplete();
        await _loop.ConfigureAwait(false);
    }
}
