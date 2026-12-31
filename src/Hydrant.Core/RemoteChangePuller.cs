using System.Security.Cryptography;

namespace Hydrant.Core;

public sealed record PullRunResult(
    int Pulled,
    int Adopted,
    int DeletedLocal,
    int Recreated,
    int Conflicts,
    int Failed,
    long BytesReceived,
    IReadOnlyList<string> Errors);

/// <summary>
/// Brings remote changes down: polls the remote listing, compares each object with the last agreed state, and
/// applies the <see cref="IConflictResolver"/>'s decision.
/// </summary>
/// <remarks>
/// <para>With the default <see cref="KeepBothConflictResolver"/>, a file changed on both sides is kept twice: the
/// local version moves to <c>name.conflict-&lt;device&gt;-&lt;UTC&gt;.ext</c> (and is queued for upload) and the remote
/// version takes the original name. A local file is only replaced or deleted when it still matches the last agreed
/// state, checked again right before the change, so an edit made during a pull is never lost.</para>
/// <para>Every applied change is journaled as <see cref="JournalRecordKind.RemoteChanged"/> before the state file is
/// saved, so a crash in between is repaired from the journal on the next run.</para>
/// </remarks>
public sealed class RemoteChangePuller
{
    internal const string PulledDetail = "pulled";
    internal const string DeletedLocalDetail = "deleted-local";
    internal const string TempPrefix = ".hydrant-";
    internal const string TempSuffix = ".partial";

    private readonly ISyncJournal _journal;
    private readonly IRemoteSnapshotSource _remote;
    private readonly SyncStateStore _state;
    private readonly string _root;
    private readonly UploadPipelineOptions _options;
    private readonly IConflictResolver _resolver;

    public RemoteChangePuller(
        ISyncJournal journal,
        IRemoteSnapshotSource remote,
        SyncStateStore state,
        string localRoot,
        UploadPipelineOptions? options = null,
        IConflictResolver? resolver = null)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(remote);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentException.ThrowIfNullOrWhiteSpace(localRoot);
        _journal = journal;
        _remote = remote;
        _state = state;
        _root = Path.GetFullPath(localRoot);
        _options = options ?? new UploadPipelineOptions();
        _resolver = resolver ?? KeepBothConflictResolver.Instance;
    }

    /// <summary>Raised for each pull, local delete, conflict and failure. Handlers must not throw.</summary>
    public event Action<SyncEvent>? Progress;

    private sealed class Counters
    {
        public int Pulled, Adopted, DeletedLocal, Recreated, Conflicts, Failed;
        public long Bytes;
        public readonly List<string> Errors = [];
    }

    public async Task<PullRunResult> RunOnceAsync(CancellationToken cancellationToken)
    {
        // Repair the state from anything journaled after its last save.
        await foreach (JournalRecord r in _journal.ReplayAsync(0, cancellationToken).ConfigureAwait(false))
        {
            SyncStateFolding.Apply(_state, r);
        }

        IReadOnlyList<RemoteObject> listing = await _remote.ListAsync(cancellationToken).ConfigureAwait(false);
        var c = new Counters();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (RemoteObject o in listing)
        {
            string path = IVfsHost.NormalizeRelativePath(o.Path);
            seen.Add(path);
            if (!UploadPipeline.IsSyncablePath(path))
            {
                continue;
            }
            try
            {
                await ApplyRemoteObjectAsync(path, o.Version, c, cancellationToken).ConfigureAwait(false);
            }
            catch (PreconditionFailedException)
            {
                // It changed again between the listing and the download; the next poll sees the newer version.
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Fail(c, path, ex);
            }
        }

        foreach ((string path, SyncedFile agreed) in _state.Snapshot())
        {
            if (seen.Contains(path) || agreed.Remote.IsNone)
            {
                continue;
            }
            try
            {
                await ApplyRemoteDeleteAsync(path, agreed, c, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Fail(c, path, ex);
            }
        }

        _state.Save();
        lock (c)
        {
            return new PullRunResult(c.Pulled, c.Adopted, c.DeletedLocal, c.Recreated, c.Conflicts, c.Failed, c.Bytes, [.. c.Errors]);
        }
    }

    private async Task ApplyRemoteObjectAsync(string path, RemoteVersion remote, Counters c, CancellationToken ct)
    {
        bool known = _state.TryGet(path, out SyncedFile? agreed);
        if (known && SameVersion(agreed!.Remote, remote))
        {
            return;
        }

        string full = LocalPath(path);
        var info = new FileInfo(full);
        Snapshot before = Snapshot.Of(info);

        if (!known)
        {
            if (!before.Exists)
            {
                await PullAsync(path, remote, before, c, ct).ConfigureAwait(false);
                return;
            }

            // Both sides have a file nobody has synced yet. Identical content is adopted; anything else is kept twice.
            await AdoptOrKeepBothAsync(path, remote, before, c, ct).ConfigureAwait(false);
            return;
        }

        LocalChange local = !before.Exists ? LocalChange.Deleted
            : before.Matches(agreed!) ? LocalChange.Clean
            : LocalChange.Modified;
        switch (_resolver.Resolve(local, RemoteChange.Modified))
        {
            case SyncAction.PullRemote or SyncAction.RestoreFromRemote:
                await PullAsync(path, remote, before, c, ct).ConfigureAwait(false);
                break;
            case SyncAction.KeepBothAsConflict:
                await KeepBothAsync(path, remote, before, c, ct).ConfigureAwait(false);
                break;
        }
    }

    private async Task ApplyRemoteDeleteAsync(string path, SyncedFile agreed, Counters c, CancellationToken ct)
    {
        string full = LocalPath(path);
        Snapshot now = Snapshot.Of(new FileInfo(full));
        LocalChange local = !now.Exists ? LocalChange.Deleted : now.Matches(agreed) ? LocalChange.Clean : LocalChange.Modified;
        switch (_resolver.Resolve(local, RemoteChange.Deleted))
        {
            case SyncAction.DropLocalRecord:
                if (local == LocalChange.Clean)
                {
                    // Re-check right before deleting, so an edit made a moment ago survives.
                    if (!Snapshot.Of(new FileInfo(full)).Matches(agreed))
                    {
                        return;
                    }
                    File.Delete(full);
                    lock (c) { c.DeletedLocal++; }
                    Raise(new SyncEvent(SyncEventKind.DeletedLocal, path, null, 0, "Deleted on the remote."));
                }
                await _journal.AppendAsync(new JournalRecord(0, JournalRecordKind.RemoteChanged, path, null, RemoteVersion.None,
                    DeletedLocalDetail, Now()), ct).ConfigureAwait(false);
                _state.Remove(path);
                break;

            case SyncAction.RecreateRemote:
                // Changed here, deleted there: keep the edit and upload it again as a new object.
                _state.Remove(path);
                await _journal.AppendAsync(new JournalRecord(0, JournalRecordKind.RemoteChanged, path, null, RemoteVersion.None,
                    DeletedLocalDetail, Now()), ct).ConfigureAwait(false);
                await _journal.AppendAsync(new JournalRecord(0, JournalRecordKind.Write, path, null, RemoteVersion.None,
                    "recreate", Now()), ct).ConfigureAwait(false);
                lock (c) { c.Recreated++; }
                break;
        }
    }

    private async Task AdoptOrKeepBothAsync(string path, RemoteVersion remote, Snapshot before, Counters c, CancellationToken ct)
    {
        // A placeholder the host reports as an unmodified copy of the remote is adopted as is, never downloaded.
        if (before.Size == remote.Size && (_options.IsInSync?.Invoke(path) ?? false))
        {
            await RecordPulledAsync(path, remote, before.Size, before.WriteTicks, string.Empty, ct).ConfigureAwait(false);
            lock (c) { c.Adopted++; }
            return;
        }
        if (before.Size != remote.Size)
        {
            await KeepBothAsync(path, remote, before, c, ct).ConfigureAwait(false);
            return;
        }
        string temp = TempPath(path);
        try
        {
            string remoteSha = await DownloadToAsync(path, remote, temp, c, ct).ConfigureAwait(false);
            string localSha = await HashFileAsync(LocalPath(path), ct).ConfigureAwait(false);
            if (remoteSha == localSha && Snapshot.Of(new FileInfo(LocalPath(path))) == before)
            {
                await RecordPulledAsync(path, remote, before.Size, before.WriteTicks, localSha, ct).ConfigureAwait(false);
                lock (c) { c.Adopted++; }
                return;
            }
            await MoveLocalAsideAsync(path, remote, c, ct).ConfigureAwait(false);
            await PlaceAsync(path, remote, temp, remoteSha, Snapshot.Missing, c, ct).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    private async Task KeepBothAsync(string path, RemoteVersion remote, Snapshot before, Counters c, CancellationToken ct)
    {
        string temp = TempPath(path);
        try
        {
            string sha = await DownloadToAsync(path, remote, temp, c, ct).ConfigureAwait(false);
            await MoveLocalAsideAsync(path, remote, c, ct).ConfigureAwait(false);
            await PlaceAsync(path, remote, temp, sha, Snapshot.Missing, c, ct).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    private async Task MoveLocalAsideAsync(string path, RemoteVersion remote, Counters c, CancellationToken ct)
    {
        string copy = UploadPipeline.ConflictCopyName(path, _options.DeviceName, _options.UtcNow());
        File.Move(LocalPath(path), LocalPath(copy), overwrite: false);
        await _journal.AppendAsync(new JournalRecord(0, JournalRecordKind.Conflict, path, copy, remote, "both-changed", Now()), ct).ConfigureAwait(false);
        await _journal.AppendAsync(new JournalRecord(0, JournalRecordKind.Write, copy, null, RemoteVersion.None, "conflict-copy", Now()), ct).ConfigureAwait(false);
        lock (c) { c.Conflicts++; }
        Raise(new SyncEvent(SyncEventKind.Conflict, path, copy, 0, "Changed on both sides; your version was kept beside it."));
    }

    private async Task PullAsync(string path, RemoteVersion remote, Snapshot before, Counters c, CancellationToken ct)
    {
        if (_options.UpdatePlaceholder is { } host && await host(path, remote, ct).ConfigureAwait(false))
        {
            // The host turned the file into a placeholder of the new version; it hydrates on first read.
            var placed = new FileInfo(LocalPath(path));
            await RecordPulledAsync(path, remote, placed.Length, placed.LastWriteTimeUtc.Ticks, string.Empty, ct).ConfigureAwait(false);
            lock (c) { c.Pulled++; }
            Raise(new SyncEvent(SyncEventKind.Pulled, path, null, 0, "placeholder"));
            return;
        }

        string temp = TempPath(path);
        try
        {
            string sha = await DownloadToAsync(path, remote, temp, c, ct).ConfigureAwait(false);
            await PlaceAsync(path, remote, temp, sha, before, c, ct).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    // Moves a downloaded file into place, unless the local file changed since the decision; then it keeps both.
    private async Task PlaceAsync(string path, RemoteVersion remote, string temp, string sha, Snapshot expectedLocal, Counters c, CancellationToken ct)
    {
        string full = LocalPath(path);
        if (Snapshot.Of(new FileInfo(full)) != expectedLocal)
        {
            await MoveLocalAsideAsync(path, remote, c, ct).ConfigureAwait(false);
        }
        File.Move(temp, full, overwrite: true);
        var placed = new FileInfo(full);
        await RecordPulledAsync(path, remote, placed.Length, placed.LastWriteTimeUtc.Ticks, sha, ct).ConfigureAwait(false);
        lock (c) { c.Pulled++; }
        Raise(new SyncEvent(SyncEventKind.Pulled, path, null, placed.Length, null));
    }

    private async Task RecordPulledAsync(string path, RemoteVersion remote, long size, long ticks, string sha, CancellationToken ct)
    {
        await _journal.AppendAsync(new JournalRecord(0, JournalRecordKind.RemoteChanged, path, null, remote,
            SyncStateFolding.FormatSynced(PulledDetail, size, ticks, sha), Now()), ct).ConfigureAwait(false);
        _state.Set(path, new SyncedFile(remote, size, ticks, sha));
    }

    private async Task<string> DownloadToAsync(string path, RemoteVersion remote, string temp, Counters c, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous))
        await using (var hashing = new HashingWriteStream(fs, hash))
        {
            await _remote.DownloadAsync(path, remote, hashing, ct).ConfigureAwait(false);
            await fs.FlushAsync(ct).ConfigureAwait(false);
            fs.Flush(flushToDisk: true);
            lock (c) { c.Bytes += fs.Length; }
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan | FileOptions.Asynchronous);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false));
    }

    private static bool SameVersion(RemoteVersion a, RemoteVersion b)
        => string.Equals(a.Value.Trim('"'), b.Value.Trim('"'), StringComparison.Ordinal);

    private string TempPath(string path)
    {
        string full = LocalPath(path);
        return Path.Combine(Path.GetDirectoryName(full)!, TempPrefix + Guid.NewGuid().ToString("N") + TempSuffix);
    }

    private string LocalPath(string relative) => Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private long Now() => _options.UtcNow().Ticks;

    private void Fail(Counters c, string path, Exception ex)
    {
        lock (c)
        {
            c.Failed++;
            c.Errors.Add($"pull '{path}': {ex.Message}");
        }
        Raise(new SyncEvent(SyncEventKind.Failed, path, null, 0, ex.Message));
    }

    private void Raise(SyncEvent e)
    {
        try
        {
            Progress?.Invoke(e);
        }
        catch
        {
        }
    }

    private readonly record struct Snapshot(bool Exists, long Size, long WriteTicks)
    {
        public static Snapshot Missing => default;

        public static Snapshot Of(FileInfo info)
        {
            info.Refresh();
            return info.Exists ? new Snapshot(true, info.Length, info.LastWriteTimeUtc.Ticks) : Missing;
        }

        public bool Matches(SyncedFile agreed) => Exists && Size == agreed.LocalSize && WriteTicks == agreed.LocalWriteTicks;
    }

    private sealed class HashingWriteStream(Stream inner, IncrementalHash hash) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            hash.AppendData(buffer, offset, count);
            inner.Write(buffer, offset, count);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            hash.AppendData(buffer.Span);
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        // The inner stream belongs to the caller.
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>How committed and pulled journal records rebuild <see cref="SyncStateStore"/> after a crash.</summary>
internal static class SyncStateFolding
{
    internal const string DeletedDetail = "deleted";
    internal const string RenameDetail = "rename";

    internal static string FormatSynced(string? tag, long size, long ticks, string sha)
    {
        string body = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{size}|{ticks}|{sha}");
        return tag is null ? body : tag + "|" + body;
    }

    public static void Apply(SyncStateStore state, JournalRecord r)
    {
        if (r.Kind is not (JournalRecordKind.Committed or JournalRecordKind.RemoteChanged))
        {
            return;
        }
        string path = IVfsHost.NormalizeRelativePath(r.Path);
        string detail = r.Detail ?? string.Empty;
        if (detail is DeletedDetail or RemoteChangePuller.DeletedLocalDetail)
        {
            state.Remove(path);
            return;
        }
        if (detail.StartsWith(RenameDetail + "|", StringComparison.Ordinal))
        {
            if (r.OtherPath is not null)
            {
                state.Remove(r.OtherPath);
            }
            detail = detail[(RenameDetail.Length + 1)..];
        }
        else if (detail.StartsWith(RemoteChangePuller.PulledDetail + "|", StringComparison.Ordinal))
        {
            detail = detail[(RemoteChangePuller.PulledDetail.Length + 1)..];
        }
        string[] f = detail.Split('|');
        if (f.Length == 3 &&
            long.TryParse(f[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long size) &&
            long.TryParse(f[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long ticks))
        {
            state.Set(path, new SyncedFile(r.Version, size, ticks, f[2]));
        }
    }
}
