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
/// state, checked again at the moment of the change, so an edit made during a pull is never lost.</para>
/// <para>Every applied change is journaled as <see cref="JournalRecordKind.RemoteChanged"/> before the state file is
/// saved, so a crash in between is repaired from the journal on the next run.</para>
/// </remarks>
public sealed class RemoteChangePuller
{
    internal const string PulledDetail = "pulled";
    internal const string DeletedLocalDetail = "deleted-local";
    internal const string TempPrefix = ".hydrant-";
    internal const string TempSuffix = ".partial";
    internal const string OldMarker = ".old";

    private readonly ISyncJournal _journal;
    private readonly IRemoteSnapshotSource _remote;
    private readonly SyncStateStore _state;
    private readonly string _root;
    private readonly UploadPipelineOptions _options;
    private readonly IConflictResolver _resolver;
    private bool _cleaned;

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
        bool rescan = false;
        await foreach (JournalRecord r in _journal.ReplayAsync(0, cancellationToken).ConfigureAwait(false))
        {
            rescan |= r.Kind == JournalRecordKind.RescanNeeded;
            SyncStateFolding.Apply(_state, r);
        }
        UploadPipeline.CheckFolder(_root, _state, rescan, _options);

        if (!_cleaned && _options.CleanUpAtStart)
        {
            await CleanUpAfterCrashAsync(cancellationToken).ConfigureAwait(false);
        }
        _cleaned = true;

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

    // A process that died in the middle of a pull leaves partial downloads, which are dropped, and perhaps a local file
    // it had set aside, which goes back to its name, or beside it when the name is taken and the file is not the agreed one.
    private async Task CleanUpAfterCrashAsync(CancellationToken ct)
    {
        if (!Directory.Exists(_root))
        {
            return;
        }
        var all = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (string left in Directory.EnumerateFiles(_root, TempPrefix + "*", all).ToList())
        {
            string file = Path.GetFileName(left);
            if (file.Length == TempPrefix.Length + 32 + TempSuffix.Length && file.EndsWith(TempSuffix, StringComparison.Ordinal) &&
                Guid.TryParseExact(file.AsSpan(TempPrefix.Length, 32), "N", out _))
            {
                TryDelete(left);
                continue;
            }
            int at = file.IndexOf(OldMarker + ".", StringComparison.Ordinal);
            if (at < 0 || !UploadPipeline.IsOwnFile(file))
            {
                continue;
            }
            string full = Path.Combine(Path.GetDirectoryName(left)!, file[(at + OldMarker.Length + 1)..]);
            string path = IVfsHost.NormalizeRelativePath(Path.GetRelativePath(_root, full));
            if (!File.Exists(full))
            {
                File.Move(left, full, overwrite: false);
                await _journal.AppendAsync(new JournalRecord(0, JournalRecordKind.Write, path, null, RemoteVersion.None, "restored", Now()), ct).ConfigureAwait(false);
            }
            else if (_state.TryGet(path, out SyncedFile? agreed) && Snapshot.Of(new FileInfo(left)).Matches(agreed))
            {
                TryDelete(left);
            }
            else
            {
                string copy = UploadPipeline.FreeConflictCopyName(_root, path, _options.DeviceName, _options.UtcNow());
                File.Move(left, LocalPath(copy), overwrite: false);
                await RecordConflictAsync(path, copy, RemoteVersion.None, new Counters(), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task ApplyRemoteObjectAsync(string path, RemoteVersion remote, Counters c, CancellationToken ct)
    {
        if (remote.IsNone)
        {
            // Recorded, a version with no tag could never be told apart from the next one, and no later write could be
            // made conditional on it. Left alone, the file comes down once the server lists it with its ETag.
            throw new InvalidDataException("The server listed it without an ETag, so it waits until the server reports one.");
        }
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

        LocalChange local = !before.Exists && UploadPipeline.IsMissing(_root, full) ? LocalChange.Deleted
            : before.Matches(agreed!) || IsUntouchedPlaceholder(path) ? LocalChange.Clean
            : LocalChange.Modified;
        switch (_resolver.Resolve(local, RemoteChange.Modified))
        {
            case SyncAction.PullRemote or SyncAction.RestoreFromRemote:
                await PullAsync(path, remote, before, c, ct).ConfigureAwait(false);
                break;
            case SyncAction.KeepBothAsConflict when !UploadPipeline.IsOpenForWriting(full):
                await KeepBothAsync(path, remote, before, c, ct).ConfigureAwait(false);
                break;
        }
    }

    // A mount puts back placeholders that are missing, with a new time. They hold nothing of the user's.
    private bool IsUntouchedPlaceholder(string path) => _options.IsInSync?.Invoke(path) ?? false;

    private async Task ApplyRemoteDeleteAsync(string path, SyncedFile agreed, Counters c, CancellationToken ct)
    {
        string full = LocalPath(path);
        Snapshot now = Snapshot.Of(new FileInfo(full));
        LocalChange local = !now.Exists && UploadPipeline.IsMissing(_root, full) ? LocalChange.Deleted : now.Matches(agreed) || IsUntouchedPlaceholder(path) ? LocalChange.Clean : LocalChange.Modified;
        switch (_resolver.Resolve(local, RemoteChange.Deleted))
        {
            case SyncAction.DropLocalRecord:
                if (local == LocalChange.Clean)
                {
                    if (UploadPipeline.IsOpenForWriting(full))
                    {
                        return;
                    }
                    // Checked again under a name no one else can open it by, so an edit made a moment ago survives.
                    string old = OldPath(path);
                    File.Move(full, old, overwrite: false);
                    if (UploadPipeline.IsOpenForWriting(old) || Snapshot.Of(new FileInfo(old)) != now)
                    {
                        File.Move(old, full, overwrite: false);
                        return;
                    }
                    File.Delete(old);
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
        // An unmodified placeholder holds nothing of the user's: adopt it if it is of this version, else update it.
        if (_options.IsInSync?.Invoke(path) ?? false)
        {
            if (_options.IsPlaceholderOf?.Invoke(path, remote) ?? before.Size == remote.Size)
            {
                await RecordPulledAsync(path, remote, before.Size, before.WriteTicks, string.Empty, ct).ConfigureAwait(false);
                lock (c) { c.Adopted++; }
                return;
            }
            if (_options.UpdatePlaceholder is not null)
            {
                await PullAsync(path, remote, before, c, ct).ConfigureAwait(false);
                return;
            }
        }
        if (UploadPipeline.IsOpenForWriting(LocalPath(path)))
        {
            return; // Moved aside or adopted once it is closed.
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
                _options.OnSynced?.Invoke(path, new SyncedFile(remote, before.Size, before.WriteTicks, localSha), 0);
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
        string copy = UploadPipeline.FreeConflictCopyName(_root, path, _options.DeviceName, _options.UtcNow());
        File.Move(LocalPath(path), LocalPath(copy), overwrite: false);
        await RecordConflictAsync(path, copy, remote, c, ct).ConfigureAwait(false);
    }

    private async Task RecordConflictAsync(string path, string copy, RemoteVersion remote, Counters c, CancellationToken ct)
    {
        await _journal.AppendAsync(new JournalRecord(0, JournalRecordKind.Conflict, path, copy, remote, "both-changed", Now()), ct).ConfigureAwait(false);
        await _journal.AppendAsync(new JournalRecord(0, JournalRecordKind.Write, copy, null, RemoteVersion.None, "conflict-copy", Now()), ct).ConfigureAwait(false);
        lock (c) { c.Conflicts++; }
        Raise(new SyncEvent(SyncEventKind.Conflict, path, copy, 0, "Changed on both sides; your version was kept beside it."));
    }

    private async Task PullAsync(string path, RemoteVersion remote, Snapshot before, Counters c, CancellationToken ct)
    {
        if (_options.UpdatePlaceholder is { } host)
        {
            LocalStamp? expected = before.Exists ? new LocalStamp(before.Size, before.WriteTicks) : null;
            switch (host(path, remote, expected, out LocalStamp placed))
            {
                case PlaceholderUpdate.Updated:
                    // It hydrates on first read.
                    await RecordPulledAsync(path, remote, placed.Size, placed.WriteTicks, string.Empty, ct).ConfigureAwait(false);
                    lock (c) { c.Pulled++; }
                    Raise(new SyncEvent(SyncEventKind.Pulled, path, null, 0, "placeholder"));
                    return;
                case PlaceholderUpdate.Busy:
                    // Nothing is recorded, so the next round sees the same remote change; an edit by then is a conflict.
                    return;
            }
        }
        if (before.Exists && UploadPipeline.IsOpenForWriting(LocalPath(path)))
        {
            return; // Looked at before the download, so a file kept open does not cost one every round.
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
        // Stamped before the move: read after it, an edit made in between would be recorded as already synced.
        Snapshot placed = Snapshot.Of(new FileInfo(temp));
        string? old = null;
        if (Snapshot.Of(new FileInfo(full)) is { Exists: true } now)
        {
            if (now == expectedLocal)
            {
                // Checked again under its new name, where no one else can open it by path to edit it.
                old = OldPath(path);
                File.Move(full, old, overwrite: false);
            }
            else
            {
                await MoveLocalAsideAsync(path, remote, c, ct).ConfigureAwait(false);
            }
        }
        try
        {
            File.Move(temp, full, overwrite: false);
        }
        catch when (old is not null && !File.Exists(full))
        {
            File.Move(old, full, overwrite: false);
            throw;
        }
        finally
        {
            if (old is not null && File.Exists(old))
            {
                await DropOldVersionAsync(path, old, expectedLocal, remote, c, ct).ConfigureAwait(false);
            }
        }
        await RecordPulledAsync(path, remote, placed.Size, placed.WriteTicks, sha, ct).ConfigureAwait(false);
        _options.OnSynced?.Invoke(path, new SyncedFile(remote, placed.Size, placed.WriteTicks, sha), 0);
        lock (c) { c.Pulled++; }
        Raise(new SyncEvent(SyncEventKind.Pulled, path, null, placed.Size, null));
    }

    // Deletes the replaced version, or keeps it as a conflict copy if it was edited, or still can be.
    private async Task DropOldVersionAsync(string path, string old, Snapshot expected, RemoteVersion remote, Counters c, CancellationToken ct)
    {
        if (!UploadPipeline.IsOpenForWriting(old) && Snapshot.Of(new FileInfo(old)) == expected)
        {
            TryDelete(old);
            return;
        }
        string copy = UploadPipeline.FreeConflictCopyName(_root, path, _options.DeviceName, _options.UtcNow());
        File.Move(old, LocalPath(copy), overwrite: false);
        await RecordConflictAsync(path, copy, remote, c, ct).ConfigureAwait(false);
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

    // An agreed version with no tag, as a state file written before the check above may hold, matches nothing, so the
    // file is pulled again and gets a real one.
    private static bool SameVersion(RemoteVersion a, RemoteVersion b)
        => !a.IsNone && !b.IsNone && string.Equals(a.Value.Trim('"'), b.Value.Trim('"'), StringComparison.Ordinal);

    private string TempPath(string path)
    {
        string full = LocalPath(path);
        return Path.Combine(Path.GetDirectoryName(full)!, TempPrefix + Guid.NewGuid().ToString("N") + TempSuffix);
    }

    // Where a local file waits while its replacement moves in. It holds the file's own name, so a crash cannot orphan it.
    private string OldPath(string path)
    {
        string full = LocalPath(path);
        string old = TempPrefix + Guid.NewGuid().ToString("N")[..8] + OldMarker + "." + Path.GetFileName(full);
        return Path.Combine(Path.GetDirectoryName(full)!, old);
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
