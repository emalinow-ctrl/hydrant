namespace Hydrant.Core;

// Write-side contracts for two-way sync. Nothing implements these yet outside tests:
// they fix the shapes that the journal, the upload pipeline and the backends will meet on.

/// <summary>A remote object's version as the backend reports it (S3 ETag, Drive version, Azure ETag).</summary>
public readonly record struct RemoteVersion(string Value, long Size)
{
    public static RemoteVersion None => default;

    public bool IsNone => string.IsNullOrEmpty(Value);
}

/// <summary>What a remote write requires of the current remote state.</summary>
public enum PreconditionKind : byte
{
    /// <summary>Write whatever is there. Only for objects Hydrant created in this session.</summary>
    None,

    /// <summary>The object must not exist yet (S3 <c>If-None-Match: *</c>).</summary>
    MustNotExist,

    /// <summary>The object must still be at <see cref="Precondition.Expected"/> (<c>If-Match</c>).</summary>
    MustMatch,
}

/// <summary>A precondition attached to every remote write, so a write never silently replaces a newer version.</summary>
public readonly record struct Precondition(PreconditionKind Kind, RemoteVersion Expected)
{
    public static Precondition Unconditional => new(PreconditionKind.None, RemoteVersion.None);

    public static Precondition IfAbsent => new(PreconditionKind.MustNotExist, RemoteVersion.None);

    public static Precondition IfMatch(RemoteVersion expected)
    {
        if (expected.IsNone)
        {
            throw new ArgumentException("IfMatch needs a known remote version.", nameof(expected));
        }
        return new(PreconditionKind.MustMatch, expected);
    }
}

/// <summary>What a backend's write path can do, so the upload planner never asks for something it lacks.</summary>
public sealed record UploadCaps(
    long MinPartSize,
    long MaxPartSize,
    int MaxParts,
    int MaxParallelParts,
    bool Resumable,
    bool ServerSideCopy,
    bool ChunkAddressed);

/// <summary>One in-progress upload of one object. Parts may be sent in parallel and in any order.</summary>
public interface IUploadSession : IAsyncDisposable
{
    /// <summary>Opaque token that resumes this upload after a restart. Stored in the sync journal. Empty when nothing can be resumed.</summary>
    string ResumeToken { get; }

    /// <summary>Part numbers the remote already holds for this upload, so a resumed upload sends only the rest.</summary>
    IReadOnlyCollection<int> CompletedParts => [];

    /// <summary>Sends one part. Part numbers start at 1. Sending the same part again replaces it.</summary>
    ValueTask PutPartAsync(int partNumber, ReadOnlyMemory<byte> data, CancellationToken cancellationToken);

    /// <summary>Makes the object visible under its precondition and returns its new remote version.</summary>
    ValueTask<RemoteVersion> CommitAsync(CancellationToken cancellationToken);

    /// <summary>Abandons the upload and frees anything the remote holds for it.</summary>
    ValueTask AbortAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Thrown when a remote write's <see cref="Precondition"/> fails. The sync engine sends this to the
/// conflict path and never retries the same write blindly.
/// </summary>
public sealed class PreconditionFailedException(string path, RemoteVersion actual)
    : Exception($"Remote object '{path}' changed (now '{actual.Value}').")
{
    public string Path { get; } = path;

    public RemoteVersion Actual { get; } = actual;
}

/// <summary>Storage plane, write side: a backend that can create, replace, rename and delete objects.</summary>
public interface IMutableBlobStore
{
    UploadCaps Caps { get; }

    ValueTask<IUploadSession> BeginUploadAsync(
        string path,
        long size,
        Precondition precondition,
        CancellationToken cancellationToken);

    /// <summary>Resumes an upload from the token a previous session stored in the journal.</summary>
    ValueTask<IUploadSession> ResumeUploadAsync(string path, string resumeToken, CancellationToken cancellationToken);

    ValueTask<RemoteVersion> RenameAsync(
        string fromPath,
        string toPath,
        Precondition precondition,
        CancellationToken cancellationToken);

    ValueTask DeleteAsync(string path, Precondition precondition, CancellationToken cancellationToken);
}

/// <summary>One object as a remote listing reports it.</summary>
public readonly record struct RemoteObject(string Path, RemoteVersion Version);

/// <summary>Read side of two-way sync: what is on the remote now, and its bytes.</summary>
public interface IRemoteSnapshotSource
{
    /// <summary>Every object under the sync prefix, with its current version.</summary>
    Task<IReadOnlyList<RemoteObject>> ListAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Copies the object to <paramref name="destination"/> if it is still at <paramref name="expected"/>.
    /// Throws <see cref="PreconditionFailedException"/> when it has changed since it was listed.
    /// </summary>
    Task DownloadAsync(string path, RemoteVersion expected, Stream destination, CancellationToken cancellationToken);
}

/// <summary>Kinds of record in the write-ahead sync journal.</summary>
public enum JournalRecordKind : byte
{
    Create = 1,
    Write = 2,
    Rename = 3,
    Delete = 4,
    UploadStarted = 5,
    PartDone = 6,
    Committed = 7,
    RemoteChanged = 8,
    Conflict = 9,

    /// <summary>Changes may have been missed (the USN journal wrapped or was recreated); the sync root must be rescanned.</summary>
    RescanNeeded = 10,
}

/// <summary>
/// One journal entry. <see cref="Path"/> is the sync-root-relative path; <see cref="OtherPath"/> is the
/// rename target. <see cref="Detail"/> holds the resume token, part number or content hash, by kind.
/// </summary>
public sealed record JournalRecord(
    long Lsn,
    JournalRecordKind Kind,
    string Path,
    string? OtherPath,
    RemoteVersion Version,
    string? Detail,
    long TimestampUtcTicks);

/// <summary>
/// Crash-safe, append-only record of local and remote changes. A record is durable once
/// <see cref="AppendAsync"/> returns; recovery is the latest checkpoint plus <see cref="ReplayAsync"/>.
/// </summary>
public interface ISyncJournal : IAsyncDisposable
{
    /// <summary>Appends a record and returns its log sequence number once it is on disk. The record's own Lsn is ignored.</summary>
    ValueTask<long> AppendAsync(JournalRecord record, CancellationToken cancellationToken);

    /// <summary>Returns every record with an LSN at or after <paramref name="fromLsn"/>, in order.</summary>
    IAsyncEnumerable<JournalRecord> ReplayAsync(long fromLsn, CancellationToken cancellationToken);

    /// <summary>Marks every record up to <paramref name="lsn"/> as settled, so it need not be replayed.</summary>
    ValueTask CheckpointAsync(long lsn, CancellationToken cancellationToken);
}

/// <summary>Local side of a file, relative to the last state both sides agreed on.</summary>
public enum LocalChange : byte
{
    Clean,
    Modified,
    Deleted,
}

/// <summary>Remote side of a file, relative to the last state both sides agreed on.</summary>
public enum RemoteChange : byte
{
    Same,
    Modified,
    Deleted,
}

/// <summary>What the sync engine does with one file.</summary>
public enum SyncAction : byte
{
    Nothing,
    PullRemote,
    UploadLocal,
    DeleteRemote,
    RestoreFromRemote,
    RecreateRemote,
    KeepBothAsConflict,
    DropLocalRecord,
}

/// <summary>
/// Decides the action for a file from the three-way state. Implementations must never return an action
/// that discards a version both sides have not seen.
/// </summary>
public interface IConflictResolver
{
    SyncAction Resolve(LocalChange local, RemoteChange remote);
}

/// <summary>
/// The default policy from the roadmap's state table: keep both copies on any two-sided change,
/// and never delete a side that changed.
/// </summary>
public sealed class KeepBothConflictResolver : IConflictResolver
{
    public static KeepBothConflictResolver Instance { get; } = new();

    public SyncAction Resolve(LocalChange local, RemoteChange remote) => (local, remote) switch
    {
        (LocalChange.Clean, RemoteChange.Same) => SyncAction.Nothing,
        (LocalChange.Clean, RemoteChange.Modified) => SyncAction.PullRemote,
        (LocalChange.Clean, RemoteChange.Deleted) => SyncAction.DropLocalRecord,
        (LocalChange.Modified, RemoteChange.Same) => SyncAction.UploadLocal,
        (LocalChange.Modified, RemoteChange.Modified) => SyncAction.KeepBothAsConflict,
        (LocalChange.Modified, RemoteChange.Deleted) => SyncAction.RecreateRemote,
        (LocalChange.Deleted, RemoteChange.Same) => SyncAction.DeleteRemote,
        (LocalChange.Deleted, RemoteChange.Modified) => SyncAction.RestoreFromRemote,
        (LocalChange.Deleted, RemoteChange.Deleted) => SyncAction.DropLocalRecord,
        _ => SyncAction.Nothing,
    };
}
