using System.Runtime.Versioning;
using System.Text;
using Hydrant.Cli;
using Hydrant.Core;
using Hydrant.Interop;
using Xunit;

namespace Hydrant.Tests;

/// <summary>
/// The real engine and the real Cloud Files driver against an in-memory S3. Does nothing where the driver is missing.
/// </summary>
[SupportedOSPlatform("windows10.0.16299")]
public sealed class SyncPlaceholderLiveTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hydrant-ph-root-").FullName;
    private readonly string _journalDir = Path.Combine(Path.GetTempPath(), "hydrant-ph-journal-" + Guid.NewGuid().ToString("N"));
    private readonly bool _live;
    private readonly FakeS3Handler _s3 = new("bucket");
    private readonly S3MutableStore _store;
    private readonly FileSyncJournal _journal;
    private readonly SyncStateStore _state;
    private readonly SyncPlaceholders _placeholders;
    private readonly PendingMarks _marks;
    private readonly SyncEngine _engine;

    private Action? _beforeUpdate;
    private Action? _beforeMark;

    public SyncPlaceholderLiveTests()
    {
        _live = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299) && Register(_root);
        _store = S3MutableStore.Create(new Uri("https://s3.example.invalid/"), "bucket", "", "us-east-1", "AKID", "secret", innerHandler: _s3);
        _journal = FileSyncJournal.Open(_journalDir);
        _state = SyncStateStore.Open(_journalDir);
        _placeholders = new SyncPlaceholders(_root, (path, v) =>
        {
            RemoteHttpResolvedEntry e = _store.ResolveEntry(path, v);
            return FileIdentityCodec.Encode(e.Size, Convert.FromHexString(e.IdHex));
        });
        _marks = new PendingMarks(_placeholders, _state);
        _engine = new SyncEngine(_journal, _store, _store, _state, _root, new UploadPipelineOptions
        {
            DeviceName = "pc",
            WaitForClose = true,
            IsInSync = _placeholders.IsUnmodified,
            IsPlaceholderOf = _placeholders.IsPlaceholderOf,
            UpdatePlaceholder = (string path, RemoteVersion remote, LocalStamp? expected, out LocalStamp placed) =>
            {
                Interlocked.Exchange(ref _beforeUpdate, null)?.Invoke();
                return _placeholders.Update(path, remote, expected, out placed);
            },
            ReadChangeCounter = _placeholders.ReadUsn,
            OnSynced = (path, file, usn) =>
            {
                Interlocked.Exchange(ref _beforeMark, null)?.Invoke();
                _marks.Mark(path, file, usn);
            },
        });
    }

    private static unsafe bool Register(string root)
    {
        byte[] id = "hydrant-sync-test"u8.ToArray();
        fixed (char* name = "HydrantTest")
        fixed (char* version = "0.1.0")
        fixed (byte* idPtr = id)
        {
            var reg = new CF_SYNC_REGISTRATION
            {
                StructSize = (uint)sizeof(CF_SYNC_REGISTRATION),
                ProviderName = name,
                ProviderVersion = version,
                SyncRootIdentity = idPtr,
                SyncRootIdentityLength = (uint)id.Length,
                ProviderId = new Guid("8F22C0A4-E355-43D0-A1E7-5A7C49C9E002"),
            };
            var policies = new CF_SYNC_POLICIES
            {
                StructSize = (uint)sizeof(CF_SYNC_POLICIES),
                Hydration = new CF_HYDRATION_POLICY { Primary = CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_FULL },
                Population = new CF_POPULATION_POLICY { Primary = CF_POPULATION_POLICY_PRIMARY.CF_POPULATION_POLICY_ALWAYS_FULL },
                InSync = CF_INSYNC_POLICY.CF_INSYNC_POLICY_TRACK_FILE_LAST_WRITE_TIME,
            };
            return CfNative.CfRegisterSyncRoot(root, &reg, &policies,
                CF_REGISTER_FLAGS.CF_REGISTER_FLAG_DISABLE_ON_DEMAND_POPULATION_ON_ROOT |
                CF_REGISTER_FLAGS.CF_REGISTER_FLAG_MARK_IN_SYNC_ON_ROOT) >= 0;
        }
    }

    public void Dispose()
    {
        _engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _marks.Dispose();
        _journal.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _store.Dispose();
        if (_live)
        {
            CfNative.CfUnregisterSyncRoot(_root);
        }
        try { Directory.Delete(_root, true); } catch (IOException) { }
        try { Directory.Delete(_journalDir, true); } catch (IOException) { }
    }

    private string Local(string rel) => Path.Combine(_root, rel);

    private async Task Save(string rel, string text)
    {
        File.WriteAllText(Local(rel), text);
        await Journal(rel);
    }

    private async Task EditInPlace(string rel, string text)
    {
        WriteInPlace(rel, text);
        await Journal(rel);
    }

    private void WriteInPlace(string rel, string text)
    {
        using var f = new FileStream(Local(rel), FileMode.Open, FileAccess.Write, FileShare.Read);
        f.Write(Encoding.UTF8.GetBytes(text));
    }

    private Task Journal(string rel) => _journal.AppendAsync(
        new JournalRecord(0, JournalRecordKind.Write, rel, null, RemoteVersion.None, "close", 0), default).AsTask();

    private void PutRemote(string key, string text) => _s3.Put(key, Encoding.UTF8.GetBytes(text));

    private string? Remote(string key) => _s3.Get(key) is { } b ? Encoding.UTF8.GetString(b) : null;

    private string ConflictText() => File.ReadAllText(Assert.Single(Directory.GetFiles(_root, "*.conflict-pc-*")));

    private static bool IsDehydrated(string full) => ((uint)File.GetAttributes(full) & Kernel32Native.FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS) != 0;

    private async Task UploadedAndMarked(string rel, string text)
    {
        await Save(rel, text);
        await _engine.RunOnceAsync(default);
        Assert.Equal(text, Remote(rel));
        Assert.True(_placeholders.IsUnmodified(rel));
    }

    [Fact]
    public async Task SavedFilesEndInSyncHoweverTheyWereWritten()
    {
        if (!_live) return;
        await UploadedAndMarked("a.txt", "first");
        await UploadedAndMarked("a.txt", "a longer second version");   // truncating save: a new plain file
        await EditInPlace("a.txt", "an even longer third version, in place"); // grows the placeholder
        Assert.False(_placeholders.IsUnmodified("a.txt"));
        await _engine.RunOnceAsync(default);
        Assert.True(_placeholders.IsUnmodified("a.txt"));
        Assert.Equal("an even longer third version, in place", File.ReadAllText(Local("a.txt")));
    }

    [Fact]
    public async Task ARemoteChangeLeavesADehydratedPlaceholderOfTheNewVersion()
    {
        if (!_live) return;
        await UploadedAndMarked("a.txt", "first");
        PutRemote("a.txt", "second, from elsewhere");
        PutRemote("new.txt", "never seen here");
        int gets = _s3.GetObjectRequests;
        SyncRunResult r = await _engine.RunOnceAsync(default);

        Assert.Equal((2, 0, 0L), (r.Pull.Pulled, r.Pull.Conflicts, r.Pull.BytesReceived));
        Assert.Equal(gets, _s3.GetObjectRequests);
        foreach ((string path, int size) in new[] { ("a.txt", 22), ("new.txt", 15) })
        {
            Assert.Equal(size, new FileInfo(Local(path)).Length);
            Assert.True(IsDehydrated(Local(path)));
            Assert.True(_placeholders.IsPlaceholderOf(path, new RemoteVersion(_s3.ETagOf(path)!, size)));
        }
        r = await _engine.RunOnceAsync(default);
        Assert.Equal((0, 0, 0), (r.Pull.Pulled, r.Pull.Conflicts, r.Push.Uploaded));
    }

    [Fact]
    public async Task AnEditDuringThePullSurvivesAsAConflictCopy()
    {
        if (!_live) return;
        await UploadedAndMarked("a.txt", "first");
        PutRemote("a.txt", "theirs");
        _beforeUpdate = () => EditInPlace("a.txt", "mine!").GetAwaiter().GetResult();
        await _engine.RunOnceAsync(default);

        // The push of the same round finds the remote changed and keeps both; the next pull brings theirs.
        await _engine.RunOnceAsync(default);
        Assert.Equal("mine!", ConflictText());
        Assert.Contains(_s3.Keys, k => k.Contains(".conflict-pc-") && Remote(k) == "mine!");
        Assert.Equal("theirs", Remote("a.txt"));
        Assert.Equal(6, new FileInfo(Local("a.txt")).Length);
    }

    [Fact]
    public async Task AFileOpenDuringThePullIsLeftUntilItCloses()
    {
        if (!_live) return;
        await UploadedAndMarked("a.txt", "first");
        PutRemote("a.txt", "theirs");
        using (var open = new FileStream(Local("a.txt"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            SyncRunResult r = await _engine.RunOnceAsync(default);
            Assert.Equal((0, 0), (r.Pull.Pulled, r.Pull.Failed));
        }
        Assert.Equal("first", File.ReadAllText(Local("a.txt")));
        SyncRunResult after = await _engine.RunOnceAsync(default);
        Assert.Equal((1, 0), (after.Pull.Pulled, after.Pull.Conflicts));
        Assert.True(IsDehydrated(Local("a.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // same size and same time, so only the file's change counter tells
    public async Task AnEditDuringTheUploadStaysPending(bool disguised)
    {
        if (!_live) return;
        await UploadedAndMarked("a.txt", "first");
        await EditInPlace("a.txt", "second");
        DateTime uploaded = File.GetLastWriteTimeUtc(Local("a.txt"));
        _beforeMark = () =>
        {
            EditInPlace("a.txt", "THIRD!").GetAwaiter().GetResult();
            if (disguised)
            {
                File.SetLastWriteTimeUtc(Local("a.txt"), uploaded);
            }
        };
        await _engine.RunOnceAsync(default);
        Assert.Equal("second", Remote("a.txt"));
        Assert.False(_placeholders.IsUnmodified("a.txt"));
        Assert.Equal("THIRD!", File.ReadAllText(Local("a.txt")));

        if (!disguised)
        {
            await _engine.RunOnceAsync(default);
            Assert.Equal("THIRD!", Remote("a.txt"));
            Assert.True(_placeholders.IsUnmodified("a.txt"));
        }
    }

    [Fact]
    public async Task AFileOpenAfterItsUploadIsMarkedOnceItCloses()
    {
        if (!_live) return;
        FileStream? reader = null;
        _beforeMark = () => reader = new FileStream(Local("a.txt"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        await Save("a.txt", "text");
        await _engine.RunOnceAsync(default);
        Assert.False(_placeholders.IsUnmodified("a.txt"));

        reader!.Dispose();
        _marks.Retry();
        for (int i = 0; i < 200 && !_placeholders.IsUnmodified("a.txt"); i++)
        {
            await Task.Delay(25);
        }
        Assert.True(_placeholders.IsUnmodified("a.txt"));
    }

    [Fact]
    public async Task AFileStillBeingWrittenIsUploadedOnlyOnceItIsClosed()
    {
        if (!_live) return;
        using (var f = new FileStream(Local("a.txt"), FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
        {
            f.Write("half"u8);
            f.Flush();
            await Journal("a.txt");
            SyncRunResult r = await _engine.RunOnceAsync(default);
            Assert.Equal((0, 0, false), (r.Push.Uploaded, r.Push.Failed, r.Push.Checkpointed));
            f.Write(" and the rest"u8);
        }
        await _engine.RunOnceAsync(default); // from the record the first round kept
        Assert.Equal("half and the rest", Remote("a.txt"));
        Assert.True(_placeholders.IsUnmodified("a.txt"));
    }

    [Fact]
    public async Task ChangesMadeWhileNothingWatchedAreFoundButAMissingFileIsNot()
    {
        if (!_live) return;
        await UploadedAndMarked("edited.txt", "one");
        await UploadedAndMarked("gone.txt", "two");
        await UploadedAndMarked("same.txt", "three");
        WriteInPlace("edited.txt", "ONE");
        File.WriteAllText(Local("new.txt"), "four");
        File.Delete(Local("gone.txt"));
        Assert.Equal(["edited.txt", "new.txt"], _marks.Seed(newFiles: true).Order());
    }

    [Fact]
    public async Task APlaceholderPutBackByAMountFollowsTheRemote()
    {
        if (!_live) return;
        await UploadedAndMarked("a.txt", "one");
        await UploadedAndMarked("b.txt", "two");
        foreach (string path in new[] { "a.txt", "b.txt" })
        {
            File.Delete(Local(path));
            Assert.Equal(PlaceholderUpdate.Updated, _placeholders.Update(path, new RemoteVersion(_s3.ETagOf(path)!, 3), null, out _));
        }
        PutRemote("a.txt", "newer");
        await _store.DeleteAsync("b.txt", Precondition.Unconditional, default);
        SyncRunResult r = await _engine.RunOnceAsync(default);
        Assert.Equal((1, 1, 0, 0), (r.Pull.Pulled, r.Pull.DeletedLocal, r.Pull.Conflicts, r.Pull.Recreated));
        Assert.Equal("a.txt", Path.GetFileName(Assert.Single(Directory.GetFiles(_root))));
    }

    [Fact]
    public async Task ARenamedPlaceholderPointsAtTheNewObject()
    {
        if (!_live) return;
        PutRemote("old.txt", "kept in the cloud");
        await _engine.RunOnceAsync(default);
        File.Move(Local("old.txt"), Local("new.txt"));
        await _journal.AppendAsync(new JournalRecord(0, JournalRecordKind.Rename, "old.txt", "new.txt", RemoteVersion.None, null, 0), default);
        SyncRunResult r = await _engine.RunOnceAsync(default);

        Assert.Equal((1, 0), (r.Push.Renamed, r.Push.Uploaded));
        Assert.True(IsDehydrated(Local("new.txt")));
        Assert.True(_placeholders.IsPlaceholderOf("new.txt", new RemoteVersion(_s3.ETagOf("new.txt")!, 17)));
    }

    [Fact]
    public async Task APlaceholderOfAnOlderVersionIsUpdatedNotAdopted()
    {
        if (!_live) return;
        // Same size, no sync state: only the placeholder's identity says which version it is.
        PutRemote("a.txt", "aaaa");
        Assert.Equal(PlaceholderUpdate.Updated, _placeholders.Update("a.txt", new RemoteVersion(_s3.ETagOf("a.txt")!, 4), null, out _));
        PutRemote("a.txt", "bbbb");
        SyncRunResult r = await _engine.RunOnceAsync(default);
        Assert.Equal((1, 0, 0), (r.Pull.Pulled, r.Pull.Adopted, r.Pull.Conflicts));
        Assert.True(_placeholders.IsPlaceholderOf("a.txt", new RemoteVersion(_s3.ETagOf("a.txt")!, 4)));
    }

    [Fact]
    public async Task AFileThatBecameEmptyIsReplacedByTheEmptyVersion()
    {
        if (!_live) return;
        await UploadedAndMarked("a.txt", "first");
        PutRemote("a.txt", "");
        await _engine.RunOnceAsync(default);
        Assert.Equal(0, new FileInfo(Local("a.txt")).Length);
        Assert.Empty(Directory.GetFiles(_root, ".hydrant-*"));
    }
}
