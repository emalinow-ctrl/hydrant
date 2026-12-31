using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;

namespace Hydrant.Core;

public sealed record UploadPipelineOptions
{
    /// <summary>Goes into conflict-copy names, so two machines never pick the same one.</summary>
    public string DeviceName { get; init; } = Environment.MachineName;

    /// <summary>
    /// Files uploaded at once. Small files are bound by round trips, not bandwidth, so many run together; memory is
    /// bounded separately by <see cref="MaxBufferedBytes"/>.
    /// </summary>
    public int MaxParallelFiles { get; init; } = 32;

    public int MaxParallelParts { get; init; } = 8;

    /// <summary>
    /// All buffers of 1 MiB and more, across all uploads, stay within this many bytes: four 5 MiB parts by default.
    /// Smaller files draw on a separate small budget, so they never wait behind a large file's parts.
    /// </summary>
    public long MaxBufferedBytes { get; init; } = 20L * 1024 * 1024;

    /// <summary>Budget for buffers under 1 MiB, the small files uploading at the same time.</summary>
    public long MaxSmallBufferedBytes { get; init; } = 4L * 1024 * 1024;

    /// <summary>Part size for large files. Every part buffer is this size, so buffers are reused instead of reallocated.</summary>
    public long PartSize { get; init; } = 5L * 1024 * 1024;

    /// <summary>
    /// Host check that a file is an unmodified placeholder of the remote copy (Cloud Files in-sync state), so a
    /// rescan neither hydrates nor uploads it.
    /// </summary>
    public Func<string, bool>? IsInSync { get; init; }

    /// <summary>
    /// Host check that a file is an unmodified placeholder of exactly this remote version. Without it, an
    /// <see cref="IsInSync"/> file of the right size is taken to be one.
    /// </summary>
    public Func<string, RemoteVersion, bool>? IsPlaceholderOf { get; init; }

    /// <summary>
    /// Leaves a changed file alone while a program has it open for writing, and uploads it in a round after it is closed.
    /// </summary>
    public bool WaitForClose { get; init; }

    /// <summary>
    /// Whether a rescan takes a missing file as deleted here. False on a mount, where its placeholder may just not be
    /// there; a delete reported on its own always counts.
    /// </summary>
    public bool RescanFindsDeletes { get; init; } = true;

    /// <summary>Lets a rescan of a folder with no files in it delete everything that was synced from it.</summary>
    public bool AllowEmptyFolder { get; init; }

    /// <summary>
    /// Clear up what an earlier process left in the folder when it died in the middle of a pull. This lists every folder.
    /// </summary>
    public bool CleanUpAtStart { get; init; } = true;

    /// <summary>
    /// Host counter that moves whenever a file is written, read just before an upload reads the file, so
    /// <see cref="OnSynced"/> can tell whether the file changed since. 0 means unknown.
    /// </summary>
    public Func<string, long>? ReadChangeCounter { get; init; }

    /// <summary>
    /// Called when a local file and the remote reach a new agreed version by upload, rename or download, so the host can
    /// mark the file in sync. The last argument is the <see cref="ReadChangeCounter"/> value the synced bytes were read
    /// at, or 0. The file may have been edited since: the host must check before marking it. Must not throw.
    /// </summary>
    public Action<string, SyncedFile, long>? OnSynced { get; init; }

    /// <summary>Host hook for a remote change; see <see cref="UpdatePlaceholderHook"/>.</summary>
    public UpdatePlaceholderHook? UpdatePlaceholder { get; init; }

    public Func<DateTime> UtcNow { get; init; } = static () => DateTime.UtcNow;
}

/// <summary>A file's size and last-write time, which is how sync tells whether it changed.</summary>
public readonly record struct LocalStamp(long Size, long WriteTicks);

public enum PlaceholderUpdate : byte
{
    /// <summary>The file is now a placeholder of the new version.</summary>
    Updated,

    /// <summary>The file changed or is open. Leave it; the next round looks again.</summary>
    Busy,

    /// <summary>The file cannot become a placeholder of this version; download it instead.</summary>
    Unsupported,
}

/// <summary>
/// Turns the local file into a placeholder of <paramref name="remote"/> without downloading it, but only if it is
/// unmodified and still at <paramref name="expected"/> (null: no file there), checked while nobody else can write to it.
/// <paramref name="placed"/> is what the host set, not what it read back, so a later edit still shows as one.
/// </summary>
public delegate PlaceholderUpdate UpdatePlaceholderHook(string path, RemoteVersion remote, LocalStamp? expected, out LocalStamp placed);

public enum SyncEventKind : byte
{
    Uploaded,
    Deleted,
    Renamed,
    Conflict,
    Failed,
    Pulled,
    DeletedLocal,
}

/// <summary>One thing the pipeline did, for progress output and the control pipe's event stream.</summary>
public readonly record struct SyncEvent(SyncEventKind Kind, string Path, string? OtherPath, long Bytes, string? Detail);

public sealed record UploadRunResult(
    int Uploaded,
    int Deleted,
    int Renamed,
    int Skipped,
    int Conflicts,
    int Failed,
    long BytesSent,
    long ReplayedThroughLsn,
    bool Checkpointed,
    IReadOnlyList<string> Errors);

/// <summary>
/// Sends local changes recorded in the sync journal to an <see cref="IMutableBlobStore"/>.
/// </summary>
/// <remarks>
/// <para>A run replays the journal past its checkpoint to learn which paths changed, then reconciles each path
/// against the disk and <see cref="SyncStateStore"/>: the disk is the truth for local content, the state is the
/// last version both sides agreed on, and every remote write is conditioned on that version. A remote that moved
/// on is never overwritten; the local copy goes up as a conflict copy beside it instead.</para>
/// <para>Crash safety: an upload is journaled as started (with its resume token) before any part is sent and as
/// committed before the state file is saved, so a run after a crash rebuilds the state from the journal and
/// resumes an interrupted multipart upload when the file has not changed since. The checkpoint only moves past
/// records whose work finished.</para>
/// </remarks>
public sealed class UploadPipeline
{
    private const string DeletedDetail = SyncStateFolding.DeletedDetail;
    private const string RenameDetail = SyncStateFolding.RenameDetail;

    private readonly ISyncJournal _journal;
    private readonly IMutableBlobStore _store;
    private readonly SyncStateStore _state;
    private readonly string _root;
    private readonly UploadPipelineOptions _options;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly UploadBufferPool _largeBuffers;
    private readonly UploadBufferPool _smallBuffers;

    public UploadPipeline(ISyncJournal journal, IMutableBlobStore store, SyncStateStore state, string localRoot, UploadPipelineOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentException.ThrowIfNullOrWhiteSpace(localRoot);
        _journal = journal;
        _store = store;
        _state = state;
        _root = Path.GetFullPath(localRoot);
        _options = options ?? new UploadPipelineOptions();
        _largeBuffers = new UploadBufferPool(Math.Max(_options.MaxBufferedBytes, 1024 * 1024));
        _smallBuffers = new UploadBufferPool(Math.Max(_options.MaxSmallBufferedBytes, 64 * 1024));
    }

    /// <summary>Raised for each upload, delete, rename, conflict and failure. Handlers must not throw.</summary>
    public event Action<SyncEvent>? Progress;

    public async Task<UploadRunResult> RunOnceAsync(CancellationToken cancellationToken)
    {
        await _runGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RunCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _runGate.Release();
        }
    }

    private sealed class RunCounters
    {
        public int Uploaded, Deleted, Renamed, Skipped, Conflicts, Failed, Waiting;
        public long Bytes;
        public readonly List<string> Errors = [];
    }

    private readonly record struct StartedUpload(long Size, long WriteTicks, long PartSize, string Token, RemoteVersion Replaces);

    private async Task<UploadRunResult> RunCoreAsync(CancellationToken cancellationToken)
    {
        // 1. Fold the journal: which paths changed locally, what was committed, what was left half-uploaded.
        var touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var renames = new List<(string From, string To)>();
        var started = new Dictionary<string, StartedUpload>(StringComparer.OrdinalIgnoreCase);
        bool rescan = false;
        long last = 0;
        await foreach (JournalRecord r in _journal.ReplayAsync(0, cancellationToken).ConfigureAwait(false))
        {
            last = r.Lsn;
            string path = IVfsHost.NormalizeRelativePath(r.Path);
            switch (r.Kind)
            {
                case JournalRecordKind.Create or JournalRecordKind.Write or JournalRecordKind.Delete:
                    touched.Add(path);
                    break;
                case JournalRecordKind.Rename when r.OtherPath is not null:
                    string to = IVfsHost.NormalizeRelativePath(r.OtherPath);
                    renames.Add((path, to));
                    touched.Add(path);
                    touched.Add(to);
                    break;
                case JournalRecordKind.RescanNeeded:
                    rescan = true;
                    break;
                case JournalRecordKind.UploadStarted when TryParseStarted(r, out StartedUpload s):
                    started[path] = s;
                    break;
                case JournalRecordKind.Committed:
                    started.Remove(path);
                    SyncStateFolding.Apply(_state, r);
                    break;
                case JournalRecordKind.RemoteChanged:
                    SyncStateFolding.Apply(_state, r);
                    break;
            }
        }

        CheckFolder(_root, _state, rescan, _options);
        var counters = new RunCounters();

        // 2. Renames first, in order, so a moved file is copied on the server instead of sent again.
        foreach ((string from, string to) in renames)
        {
            await ApplyRenameAsync(from, to, counters, cancellationToken).ConfigureAwait(false);
        }

        // 3. Reconcile every touched file against the disk and the agreed state.
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string p in touched)
        {
            ExpandPath(p, files);
        }
        if (rescan)
        {
            var reported = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
            ExpandPath(string.Empty, files);
            if (!_options.RescanFindsDeletes)
            {
                files.RemoveWhere(f => !reported.Contains(f) && !File.Exists(LocalPath(f)));
            }
        }

        using var gate = new SemaphoreSlim(Math.Max(1, _options.MaxParallelFiles));
        var tasks = new List<Task>(files.Count);
        // Largest files first, so a big upload overlaps the many small ones instead of running alone at the end.
        foreach (string file in files
            .Select(f => (Path: f, Size: SizeOrZero(f)))
            .OrderByDescending(f => f.Size)
            .ThenBy(f => f.Path, StringComparer.Ordinal)
            .Select(f => f.Path))
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            started.TryGetValue(file, out StartedUpload resume);
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    await ReconcileAsync(file, resume, counters, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            }, cancellationToken));
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);

        _state.Save();
        bool checkpointed = false;
        if (counters.Failed == 0 && counters.Waiting == 0 && last > 0)
        {
            await _journal.CheckpointAsync(last, cancellationToken).ConfigureAwait(false);
            checkpointed = true;
        }

        lock (counters)
        {
            return new UploadRunResult(counters.Uploaded, counters.Deleted, counters.Renamed, counters.Skipped, counters.Conflicts,
                counters.Failed, counters.Bytes, last, checkpointed, [.. counters.Errors]);
        }
    }

    private long SizeOrZero(string relative)
    {
        try
        {
            var info = new FileInfo(LocalPath(relative));
            return info.Exists ? info.Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>Peak bytes held by part buffers in this pipeline's lifetime, for benchmarks.</summary>
    public long PeakBufferedBytes => _largeBuffers.PeakHeld + _smallBuffers.PeakHeld;

    // Adds a path, every known file under it (it may have been a directory), and every file on disk under it.
    private void ExpandPath(string path, HashSet<string> into)
    {
        if (!IsSafeRelative(path))
        {
            return;
        }
        if (IsSyncablePath(path))
        {
            into.Add(path);
        }
        string full = LocalPath(path);
        if (path.Length > 0 && File.Exists(full))
        {
            // A plain file: nothing can be under it. Skipping the scan keeps a burst of changes linear, not quadratic.
            return;
        }
        string prefix = path.Length == 0 ? string.Empty : path + "/";
        foreach (KeyValuePair<string, SyncedFile> kv in _state.Snapshot())
        {
            if (prefix.Length == 0 || kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                into.Add(kv.Key);
            }
        }
        if (Directory.Exists(full))
        {
            into.Remove(path);
            var opts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
            foreach (string f in Directory.EnumerateFiles(full, "*", opts))
            {
                string rel = Path.GetRelativePath(_root, f).Replace('\\', '/');
                if (IsSyncablePath(rel))
                {
                    into.Add(rel);
                }
            }
        }
    }

    private async Task ApplyRenameAsync(string from, string to, RunCounters c, CancellationToken ct)
    {
        string fromPrefix = from + "/";
        foreach ((string oldPath, SyncedFile f) in _state.Snapshot())
        {
            string? newPath = string.Equals(oldPath, from, StringComparison.OrdinalIgnoreCase) ? to
                : oldPath.StartsWith(fromPrefix, StringComparison.OrdinalIgnoreCase) ? to + "/" + oldPath[fromPrefix.Length..]
                : null;
            if (newPath is null || !IsSyncablePath(newPath) || _state.TryGet(newPath, out _))
            {
                continue;
            }

            // Copy on the server only if the file arrived unchanged; otherwise reconcile sends it as new content.
            var info = new FileInfo(LocalPath(newPath));
            if (!info.Exists || info.Length != f.LocalSize || info.LastWriteTimeUtc.Ticks != f.LocalWriteTicks || File.Exists(LocalPath(oldPath)))
            {
                continue;
            }
            try
            {
                RemoteVersion moved = await _store.RenameAsync(oldPath, newPath, Precondition.IfMatch(f.Remote), ct).ConfigureAwait(false);
                await _journal.AppendAsync(new JournalRecord(0, JournalRecordKind.Committed, newPath, oldPath, moved,
                    SyncStateFolding.FormatSynced(RenameDetail, f.LocalSize, f.LocalWriteTicks, f.ContentSha256), Now()), ct).ConfigureAwait(false);
                _state.Remove(oldPath);
                SyncedFile synced = f with { Remote = moved };
                _state.Set(newPath, synced);
                _options.OnSynced?.Invoke(newPath, synced, 0);
                lock (c) { c.Renamed++; }
                Raise(new SyncEvent(SyncEventKind.Renamed, oldPath, newPath, 0, null));
            }
            catch (PreconditionFailedException)
            {
                // The source changed remotely or the destination exists. Leave the source alone; reconcile uploads the
                // destination as a new file, which becomes a conflict copy if that path is taken.
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Fail(c, oldPath, "rename", ex);
            }
        }
    }

    private async Task ReconcileAsync(string path, StartedUpload resume, RunCounters c, CancellationToken ct)
    {
        try
        {
            bool known = _state.TryGet(path, out SyncedFile? agreed);
            var info = new FileInfo(LocalPath(path));
            if (!info.Exists)
            {
                if (known && IsMissing(_root, info.FullName))
                {
                    await DeleteRemoteAsync(path, agreed!, c, ct).ConfigureAwait(false);
                }
                return;
            }
            if ((known && info.Length == agreed!.LocalSize && info.LastWriteTimeUtc.Ticks == agreed.LocalWriteTicks) ||
                (_options.IsInSync?.Invoke(path) ?? false))
            {
                lock (c) { c.Skipped++; }
                return;
            }

            if (_options.WaitForClose && IsOpenForWriting(info.FullName))
            {
                lock (c) { c.Waiting++; } // Keeps the journal records, so the next round looks again.
                return;
            }

            Precondition pre = known && !agreed!.Remote.IsNone ? Precondition.IfMatch(agreed.Remote) : Precondition.IfAbsent;
            try
            {
                try
                {
                    await UploadAsync(path, path, info, pre, resume, c, recordAsSynced: true, ct).ConfigureAwait(false);
                }
                catch (PreconditionFailedException gone) when (gone.Actual.IsNone && pre.Kind == PreconditionKind.MustMatch)
                {
                    // Changed here, deleted there: keep the edit, as the pull does, unless someone else uses the name by now.
                    await UploadAsync(path, path, info, Precondition.IfAbsent, default, c, recordAsSynced: true, ct).ConfigureAwait(false);
                }
                lock (c) { c.Uploaded++; }
            }
            catch (PreconditionFailedException conflict)
            {
                // Keep both: this version moves aside to a conflict copy, here and on the remote, and the pull side
                // brings the remote version down to the original name.
                string copy = FreeConflictCopyName(_root, path, _options.DeviceName, _options.UtcNow());
                string copyFull = LocalPath(copy);
                File.Move(info.FullName, copyFull, overwrite: false);
                await _journal.AppendAsync(new JournalRecord(0, JournalRecordKind.Conflict, path, copy, conflict.Actual,
                    "upload-vs-remote-change", Now()), ct).ConfigureAwait(false);
                _state.Remove(path);
                await UploadAsync(copy, copy, new FileInfo(copyFull), Precondition.IfAbsent, default, c, recordAsSynced: true, ct).ConfigureAwait(false);
                lock (c) { c.Conflicts++; }
                Raise(new SyncEvent(SyncEventKind.Conflict, path, copy, 0, "The remote copy changed; your version was kept beside it."));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Fail(c, path, "upload", ex);
        }
    }

    private async Task DeleteRemoteAsync(string path, SyncedFile agreed, RunCounters c, CancellationToken ct)
    {
        try
        {
            await _store.DeleteAsync(path, agreed.Remote.IsNone ? Precondition.Unconditional : Precondition.IfMatch(agreed.Remote), ct).ConfigureAwait(false);
            await _journal.AppendAsync(new JournalRecord(0, JournalRecordKind.Committed, path, null, RemoteVersion.None, DeletedDetail, Now()), ct).ConfigureAwait(false);
            _state.Remove(path);
            lock (c) { c.Deleted++; }
            Raise(new SyncEvent(SyncEventKind.Deleted, path, null, 0, null));
        }
        catch (PreconditionFailedException conflict)
        {
            // Someone changed the file after we last saw it: keep their version. The pull side brings it back.
            await _journal.AppendAsync(new JournalRecord(0, JournalRecordKind.Conflict, path, null, conflict.Actual,
                "delete-vs-remote-change", Now()), ct).ConfigureAwait(false);
            _state.Remove(path);
            lock (c) { c.Conflicts++; }
            Raise(new SyncEvent(SyncEventKind.Conflict, path, null, 0, "The remote copy changed, so it was not deleted."));
        }
    }

    private async Task UploadAsync(string localPath, string remotePath, FileInfo info, Precondition pre, StartedUpload resume,
        RunCounters c, bool recordAsSynced, CancellationToken ct)
    {
        long size = info.Length;
        long ticks = info.LastWriteTimeUtc.Ticks;
        long counter = _options.ReadChangeCounter?.Invoke(localPath) ?? 0;
        UploadCaps caps = _store.Caps;
        long partSize = Math.Max(Math.Max(_options.PartSize, caps.MinPartSize), (size + caps.MaxParts - 1) / caps.MaxParts);
        partSize = Math.Min(partSize, caps.MaxPartSize);
        int partCount = size == 0 ? 1 : checked((int)((size + partSize - 1) / partSize));

        IUploadSession? session = null;
        if (recordAsSynced && !string.IsNullOrEmpty(resume.Token))
        {
            // The token carries the version the upload may replace, so it is of use only while that is still the agreed one.
            if (resume.Size == size && resume.WriteTicks == ticks && resume.PartSize == partSize && resume.Replaces == pre.Expected)
            {
                try
                {
                    session = await _store.ResumeUploadAsync(remotePath, resume.Token, ct).ConfigureAwait(false);
                }
                catch (CloudStoreException ex) when (IsNotFound(ex))
                {
                    // Expired or aborted on the server: start over.
                }
            }
            else
            {
                await AbortStaleAsync(remotePath, resume.Token, ct).ConfigureAwait(false);
            }
        }
        bool resumed = session is not null;
        session ??= await _store.BeginUploadAsync(remotePath, size, pre, ct).ConfigureAwait(false);

        await using (session.ConfigureAwait(false))
        {
            if (recordAsSynced && !resumed && session.ResumeToken.Length > 0)
            {
                await _journal.AppendAsync(new JournalRecord(0, JournalRecordKind.UploadStarted, remotePath, null, pre.Expected,
                    $"{FormatLocal(size, ticks)}|{partSize.ToString(CultureInfo.InvariantCulture)}|{session.ResumeToken}", Now()), ct).ConfigureAwait(false);
            }

            var have = new HashSet<int>(session.CompletedParts);
            string sha;
            long sent = 0;
            bool committed = false;
            // A one-part upload may send its bytes only at commit, so its buffer stays held until then.
            byte[]? heldUntilCommit = null;
            int heldLength = 0;
            try
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using var parts = new SemaphoreSlim(Math.Max(1, Math.Min(_options.MaxParallelParts, caps.MaxParallelParts)));
                var inflight = new List<Task>();
                await using (var fs = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan | FileOptions.Asynchronous))
                {
                    try
                    {
                    for (int n = 1; n <= partCount; n++)
                    {
                        int len = (int)Math.Min(partSize, size - (n - 1) * partSize);
                        // Parts of a multipart upload all take full-size buffers, even the last, so every buffer is reused.
                        int bufLen = partCount > 1 ? (int)partSize : len;
                        // Wait for this file's part slot first, then for room in the shared budget, so a file
                        // never holds budget it cannot use yet.
                        bool skip = have.Contains(n);
                        if (!skip)
                        {
                            await parts.WaitAsync(ct).ConfigureAwait(false);
                        }
                        byte[] buf;
                        try
                        {
                            buf = await PoolFor(bufLen).RentAsync(bufLen, ct).ConfigureAwait(false);
                        }
                        catch
                        {
                            if (!skip)
                            {
                                parts.Release();
                            }
                            throw;
                        }
                        bool handedOff = false;
                        try
                        {
                            await fs.ReadExactlyAsync(buf.AsMemory(0, len), ct).ConfigureAwait(false);
                            hash.AppendData(buf, 0, len);
                            if (skip)
                            {
                                continue;
                            }
                            if (partCount == 1)
                            {
                                handedOff = true;
                                heldUntilCommit = buf;
                                heldLength = bufLen;
                                try
                                {
                                    await session.PutPartAsync(1, buf.AsMemory(0, len), ct).ConfigureAwait(false);
                                    sent += len;
                                }
                                finally
                                {
                                    parts.Release();
                                }
                                continue;
                            }
                            int part = n;
                            handedOff = true;
                            inflight.Add(Task.Run(async () =>
                            {
                                try
                                {
                                    await session.PutPartAsync(part, buf.AsMemory(0, len), ct).ConfigureAwait(false);
                                    Interlocked.Add(ref sent, len);
                                }
                                finally
                                {
                                    PoolFor(bufLen).Return(buf, bufLen);
                                    parts.Release();
                                }
                            }, ct));
                            inflight.RemoveAll(static t => t.IsCompletedSuccessfully);
                            if (inflight.Find(static t => t.IsFaulted || t.IsCanceled) is { } bad)
                            {
                                await bad.ConfigureAwait(false);
                            }
                        }
                        finally
                        {
                            if (!handedOff)
                            {
                                PoolFor(bufLen).Return(buf, bufLen);
                                if (!skip)
                                {
                                    parts.Release();
                                }
                            }
                        }
                    }
                    }
                    finally
                    {
                        // Parts still in flight hold pooled buffers and the semaphore; let them finish first.
                        try { await Task.WhenAll(inflight).ConfigureAwait(false); } catch (Exception) { }
                    }
                    await Task.WhenAll(inflight).ConfigureAwait(false);
                }
                sha = Convert.ToHexStringLower(hash.GetHashAndReset());

                // The file must not have changed while it was read; if it did, the next run sends the new content.
                info.Refresh();
                if (!info.Exists || info.Length != size || info.LastWriteTimeUtc.Ticks != ticks)
                {
                    throw new IOException($"'{localPath}' changed while it was being uploaded.");
                }

                RemoteVersion version = await session.CommitAsync(ct).ConfigureAwait(false);
                committed = true;
                if (recordAsSynced)
                {
                    await _journal.AppendAsync(new JournalRecord(0, JournalRecordKind.Committed, remotePath, null, version,
                        SyncStateFolding.FormatSynced(null, size, ticks, sha), Now()), ct).ConfigureAwait(false);
                    var synced = new SyncedFile(version, size, ticks, sha);
                    _state.Set(remotePath, synced);
                    _options.OnSynced?.Invoke(remotePath, synced, counter);
                }
                lock (c) { c.Bytes += Interlocked.Read(ref sent); }
                Raise(new SyncEvent(SyncEventKind.Uploaded, remotePath, null, size, resumed ? "resumed" : null));
            }
            catch (Exception ex) when (!committed && !(recordAsSynced && IsWorthResuming(ex)))
            {
                // A refused commit or a file that changed leaves nothing worth resuming; free the parts on the server.
                try { await session.AbortAsync(CancellationToken.None).ConfigureAwait(false); } catch (Exception) { }
                throw;
            }
            finally
            {
                if (heldUntilCommit is not null)
                {
                    PoolFor(heldLength).Return(heldUntilCommit, heldLength);
                }
            }
        }
    }

    private UploadBufferPool PoolFor(int length) => length >= 1024 * 1024 ? _largeBuffers : _smallBuffers;

    // Network trouble or a stop: keep the multipart upload so the next run sends only the missing parts.
    private static bool IsWorthResuming(Exception ex)
        => (ex is HttpRequestException or CloudStoreException or OperationCanceledException or TimeoutException) && !IsNotFound(ex);

    private static bool IsNotFound(Exception ex)
        => ex is CloudStoreException { CloudStatusCode: CloudStatus.STATUS_CLOUD_FILE_NOT_IN_SYNC };

    private async Task AbortStaleAsync(string path, string token, CancellationToken ct)
    {
        try
        {
            await using IUploadSession stale = await _store.ResumeUploadAsync(path, token, ct).ConfigureAwait(false);
            await stale.AbortAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Already gone, or the server expired it. Lifecycle rules clean up whatever is left.
        }
    }

    private static bool TryParseStarted(JournalRecord r, out StartedUpload s)
    {
        s = default;
        string[] f = (r.Detail ?? string.Empty).Split('|', 4);
        if (f.Length == 4 &&
            long.TryParse(f[0], NumberStyles.None, CultureInfo.InvariantCulture, out long size) &&
            long.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) &&
            long.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out long partSize) && f[3].Length > 0)
        {
            s = new StartedUpload(size, ticks, partSize, f[3], r.Version);
            return true;
        }
        return false;
    }

    /// <summary><c>dir/name.conflict-&lt;device&gt;-&lt;UTC&gt;.ext</c>, using only characters every backend accepts.</summary>
    public static string ConflictCopyName(string path, string device, DateTime utc)
    {
        string dir = path.Contains('/') ? path[..(path.LastIndexOf('/') + 1)] : string.Empty;
        string file = path[dir.Length..];
        int dot = file.LastIndexOf('.');
        string stem = dot > 0 ? file[..dot] : file;
        string ext = dot > 0 ? file[dot..] : string.Empty;
        string safeDevice = new([.. (string.IsNullOrWhiteSpace(device) ? "device" : device).Select(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_')]);
        return $"{dir}{stem}.conflict-{safeDevice}-{utc.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}{ext}";
    }

    /// <summary>The name for now, or for the next second no copy has yet: a file can conflict twice within one.</summary>
    internal static string FreeConflictCopyName(string root, string path, string device, DateTime utc)
    {
        for (; ; utc = utc.AddSeconds(1))
        {
            string copy = ConflictCopyName(path, device, utc);
            if (!Path.Exists(Path.Combine(root, copy)))
            {
                return copy;
            }
        }
    }

    /// <summary>
    /// Stops a round that would take an unplugged, moved or emptied folder for one whose files were all deleted.
    /// Runs before the pull as well, which could otherwise put one file back and make the folder look used.
    /// </summary>
    internal static void CheckFolder(string root, SyncStateStore state, bool rescan, UploadPipelineOptions options)
    {
        if (state.Count == 0)
        {
            return;
        }
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"'{root}' is missing, but {state.Count} file(s) were synced there before. Nothing was deleted from the bucket.");
        }
        if (rescan && options.RescanFindsDeletes && !options.AllowEmptyFolder && IsEmpty(root))
        {
            throw new IOException($"'{root}' has no files, but {state.Count} were synced there before. Nothing was deleted from the bucket.");
        }
    }

    public static bool IsEmpty(string root) => !Directory.EnumerateFiles(root, "*",
        new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 }).Any();

    /// <summary>
    /// True only when the file is certainly gone. File.Exists also says no when a folder cannot be read or a drive
    /// fails; here those throw.
    /// </summary>
    internal static bool IsMissing(string root, string full)
    {
        try
        {
            return (File.GetAttributes(full) & FileAttributes.Directory) != 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Directory.Exists(root) ? true : throw new DirectoryNotFoundException($"'{root}' is missing.");
        }
    }

    /// <summary>True while any program has the file open for writing. Only Windows can tell.</summary>
    internal static bool IsOpenForWriting(string full)
    {
        const int SharingViolation = unchecked((int)0x80070020);
        try
        {
            using var _ = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1);
            return false;
        }
        catch (IOException ex) when (ex.HResult == SharingViolation)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // Whatever is wrong shows up, with its reason, when the file is used.
        }
    }

    /// <summary>False for paths sync never touches: unsafe ones and Hydrant's own files.</summary>
    internal static bool IsSyncablePath(string path)
    {
        if (!IsSafeRelative(path) || path.Length == 0)
        {
            return false;
        }
        return !IsOwnFile(path[(path.LastIndexOf('/') + 1)..]);
    }

    /// <summary>Partial downloads, files set aside during a pull, and the object that tests a server at start.</summary>
    internal static bool IsOwnFile(string name)
    {
        if (!name.StartsWith(RemoteChangePuller.TempPrefix, StringComparison.Ordinal))
        {
            return false;
        }
        const int IdLength = 8;
        ReadOnlySpan<char> rest = name.AsSpan(RemoteChangePuller.TempPrefix.Length);
        return name.EndsWith(RemoteChangePuller.TempSuffix, StringComparison.Ordinal) ||
               S3MutableStore.IsProbe(name) ||
               (rest.Length > IdLength && rest[IdLength..].StartsWith(RemoteChangePuller.OldMarker + ".", StringComparison.Ordinal) &&
                !rest[..IdLength].ContainsAnyExcept("0123456789abcdef"));
    }

    private static bool IsSafeRelative(string path)
        => !path.Split('/').Any(s => s is ".." or ".") && !Path.IsPathRooted(path) && !path.Contains(':');

    private string LocalPath(string relative)
        => relative.Length == 0 ? _root : Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));

    private static string FormatLocal(long size, long ticks)
        => size.ToString(CultureInfo.InvariantCulture) + "|" + ticks.ToString(CultureInfo.InvariantCulture);

    private long Now() => _options.UtcNow().Ticks;

    private void Fail(RunCounters c, string path, string what, Exception ex)
    {
        lock (c)
        {
            c.Failed++;
            c.Errors.Add($"{what} '{path}': {ex.Message}");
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
}
