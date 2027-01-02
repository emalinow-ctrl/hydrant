using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class RemoteChangePullerTests : IDisposable
{
    private static readonly DateTime Clock = new(2026, 12, 30, 15, 4, 5, DateTimeKind.Utc);
    private const string Copy = ".conflict-laptop-20261230T150405Z";

    private readonly string _root = Directory.CreateTempSubdirectory("hydrant-pull-root-").FullName;
    private readonly string _journalDir = Path.Combine(Path.GetTempPath(), "hydrant-pull-journal-" + Guid.NewGuid().ToString("N"));
    private readonly FakeS3Handler _s3 = new("bucket");
    private readonly S3MutableStore _store;
    private readonly FileSyncJournal _journal;
    private readonly SyncStateStore _state;
    private readonly SyncEngine _engine;

    public RemoteChangePullerTests()
    {
        _store = S3MutableStore.Create(new Uri("https://s3.example.invalid/"), "bucket", "root/", "us-east-1", "AKID", "secret", innerHandler: _s3);
        _journal = FileSyncJournal.Open(_journalDir);
        _state = SyncStateStore.Open(_journalDir);
        _engine = new SyncEngine(_journal, _store, _store, _state, _root, new UploadPipelineOptions { DeviceName = "laptop", UtcNow = () => Clock });
    }

    public void Dispose()
    {
        _engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _journal.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _store.Dispose();
        try { Directory.Delete(_root, true); } catch (IOException) { }
        try { Directory.Delete(_journalDir, true); } catch (IOException) { }
    }

    private string Local(string rel) => Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));

    private void WriteLocal(string rel, byte[] data, int minute = 0)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Local(rel))!);
        File.WriteAllBytes(Local(rel), data);
        File.SetLastWriteTimeUtc(Local(rel), Clock.AddMinutes(-60 + minute));
    }

    private Task Touch(string rel) => _journal.AppendAsync(
        new JournalRecord(0, JournalRecordKind.Write, rel, null, RemoteVersion.None, "close", Clock.Ticks), default).AsTask();

    private static byte[] B(string s) => System.Text.Encoding.UTF8.GetBytes(s);

    [Fact]
    public async Task NewAndChangedRemoteFilesComeDown()
    {
        _s3.Put("root/a.txt", B("one"));
        _s3.Put("root/sub/b.txt", B("two"));
        SyncRunResult r = await _engine.RunOnceAsync(default);
        Assert.Equal((2, 0, 0), (r.Pull.Pulled, r.Pull.Conflicts, r.Push.Uploaded));
        Assert.Equal(B("one"), File.ReadAllBytes(Local("a.txt")));
        Assert.Equal(B("two"), File.ReadAllBytes(Local("sub/b.txt")));

        r = await _engine.RunOnceAsync(default);
        Assert.Equal((0, 0), (r.Pull.Pulled, r.Push.Uploaded));

        _s3.Put("root/a.txt", B("one, edited elsewhere"));
        r = await _engine.RunOnceAsync(default);
        Assert.Equal(1, r.Pull.Pulled);
        Assert.Equal(B("one, edited elsewhere"), File.ReadAllBytes(Local("a.txt")));
        Assert.Empty(Directory.EnumerateFiles(_root, ".hydrant-*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task AnObjectListedWithoutAnETagWaitsAndIsNotRecorded()
    {
        _s3.Put("root/a.txt", B("one"));
        _s3.ListWithoutETags = true;
        SyncRunResult r = await _engine.RunOnceAsync(default);
        Assert.Equal((0, 1), (r.Pull.Pulled, r.Pull.Failed));
        Assert.Contains("without an ETag", Assert.Single(r.Pull.Errors));
        Assert.False(_state.TryGet("a.txt", out _));

        _s3.ListWithoutETags = false;
        r = await _engine.RunOnceAsync(default);
        Assert.Equal((1, 0), (r.Pull.Pulled, r.Pull.Failed));
        Assert.Equal(B("one"), File.ReadAllBytes(Local("a.txt")));
    }

    [Fact]
    public async Task AnAgreedVersionWithNoTagIsPulledAgainInsteadOfFailingEveryRound()
    {
        // A state file can hold a file agreed with no remote version; comparing against it used to throw every round.
        WriteLocal("d.bin", B("old"));
        _state.Set("d.bin", new SyncedFile(RemoteVersion.None, 3, File.GetLastWriteTimeUtc(Local("d.bin")).Ticks, string.Empty));
        _s3.Put("root/d.bin", B("newer"));
        SyncRunResult r = await _engine.RunOnceAsync(default);
        Assert.Equal((1, 0), (r.Pull.Pulled, r.Pull.Failed));
        Assert.Equal(B("newer"), File.ReadAllBytes(Local("d.bin")));

        r = await _engine.RunOnceAsync(default);
        Assert.Equal((0, 0, 0), (r.Pull.Pulled, r.Pull.Failed, r.Push.Uploaded));
    }

    [Fact]
    public async Task AFileChangedOnBothSidesIsKeptTwiceHereAndThere()
    {
        WriteLocal("notes.md", B("base"));
        await Touch("notes.md");
        await _engine.RunOnceAsync(default);

        _s3.Put("root/notes.md", B("theirs"));
        WriteLocal("notes.md", B("mine!"), minute: 1);
        await Touch("notes.md");

        SyncRunResult r = await _engine.RunOnceAsync(default);
        Assert.Equal(1, r.Pull.Conflicts);
        Assert.Equal(B("theirs"), File.ReadAllBytes(Local("notes.md")));
        Assert.Equal(B("mine!"), File.ReadAllBytes(Local("notes" + Copy + ".md")));
        // The push half of the same round uploads the conflict copy, so the remote has both too.
        Assert.Equal(B("theirs"), _s3.Get("root/notes.md"));
        Assert.Equal(B("mine!"), _s3.Get("root/notes" + Copy + ".md"));

        r = await _engine.RunOnceAsync(default);
        Assert.Equal((0, 0, 0, 0), (r.Pull.Pulled, r.Pull.Conflicts, r.Push.Uploaded, r.Push.Conflicts));
    }

    [Fact]
    public async Task APushRefusalAndTheFollowingPullEndWithBothVersionsAndNoDuplicates()
    {
        WriteLocal("plan.txt", B("v1"));
        await Touch("plan.txt");
        await _engine.RunOnceAsync(default);

        // The remote changes after this round's pull listed it, so the push is the side that finds out.
        var pipeline = new UploadPipeline(_journal, _store, _state, _root, new UploadPipelineOptions { DeviceName = "laptop", UtcNow = () => Clock });
        _s3.Put("root/plan.txt", B("v2 theirs"));
        WriteLocal("plan.txt", B("v2 mine"), minute: 1);
        await Touch("plan.txt");
        UploadRunResult push = await pipeline.RunOnceAsync(default);
        Assert.Equal(1, push.Conflicts);

        SyncRunResult r = await _engine.RunOnceAsync(default);
        Assert.Equal((1, 0), (r.Pull.Pulled, r.Pull.Conflicts));
        Assert.Equal(B("v2 theirs"), File.ReadAllBytes(Local("plan.txt")));
        Assert.Equal(B("v2 mine"), File.ReadAllBytes(Local("plan" + Copy + ".txt")));
        Assert.Equal(2, Directory.GetFiles(_root).Length);
        Assert.Equal(2, _s3.Keys.Count);
    }

    [Fact]
    public async Task RemoteDeletesRemoveCleanFilesButNeverAnEdit()
    {
        WriteLocal("keep.txt", B("k"));
        WriteLocal("gone.txt", B("g"));
        await Touch("keep.txt");
        await Touch("gone.txt");
        await _engine.RunOnceAsync(default);

        _s3.Put("root/keep.txt", B("k")); // new version, same bytes, then deleted below
        Assert.Contains("root/gone.txt", _s3.Keys);
        await _store.DeleteAsync("gone.txt", Precondition.Unconditional, default);
        await _store.DeleteAsync("keep.txt", Precondition.Unconditional, default);
        WriteLocal("keep.txt", B("k, edited here"), minute: 2);
        await Touch("keep.txt");

        SyncRunResult r = await _engine.RunOnceAsync(default);
        Assert.Equal((1, 1), (r.Pull.DeletedLocal, r.Pull.Recreated));
        Assert.False(File.Exists(Local("gone.txt")));
        Assert.Equal(B("k, edited here"), File.ReadAllBytes(Local("keep.txt")));
        Assert.Equal(B("k, edited here"), _s3.Get("root/keep.txt")); // uploaded again by the push half
        Assert.Null(_s3.Get("root/gone.txt"));
    }

    [Fact]
    public async Task FilesOnBothSidesBeforeTheFirstSyncAreAdoptedWhenIdentical()
    {
        WriteLocal("same.bin", B("identical"));
        WriteLocal("diff.bin", B("local text"));
        _s3.Put("root/same.bin", B("identical"));
        _s3.Put("root/diff.bin", B("remote txt"));

        SyncRunResult r = await _engine.RunOnceAsync(default);
        Assert.Equal((1, 1), (r.Pull.Adopted, r.Pull.Conflicts));
        Assert.Equal(B("identical"), File.ReadAllBytes(Local("same.bin")));
        Assert.Equal(B("remote txt"), File.ReadAllBytes(Local("diff.bin")));
        Assert.Equal(B("local text"), File.ReadAllBytes(Local("diff" + Copy + ".bin")));
        Assert.Equal(B("local text"), _s3.Get("root/diff" + Copy + ".bin"));
    }

    [Fact]
    public async Task ListingFollowsContinuationTokens()
    {
        _s3.ListPageSize = 2;
        for (int i = 0; i < 7; i++)
        {
            _s3.Put($"root/p/{i}.txt", B(i.ToString()));
        }
        _s3.Put("elsewhere.txt", B("x"));
        IReadOnlyList<RemoteObject> all = await _store.ListAsync(default);
        Assert.Equal(7, all.Count);
        Assert.All(all, o => Assert.StartsWith("p/", o.Path));
    }

    [Fact]
    public async Task TheStateIsRepairedFromPullRecordsAfterACrash()
    {
        _s3.Put("root/r.txt", B("remote"));
        await _engine.RunOnceAsync(default);
        await _engine.DisposeAsync();
        await _journal.DisposeAsync();
        File.Delete(Path.Combine(_journalDir, SyncStateStore.FileName));
        File.Delete(Path.Combine(_journalDir, FileSyncJournal.CheckpointFileName));

        await using var journal = FileSyncJournal.Open(_journalDir);
        var state = SyncStateStore.Open(_journalDir);
        var puller = new RemoteChangePuller(journal, _store, state, _root);
        PullRunResult r = await puller.RunOnceAsync(default);
        Assert.Equal((0, 0, 0), (r.Pulled, r.Adopted, r.Conflicts));
        Assert.True(state.TryGet("r.txt", out _));
    }

    private SyncEngine EngineWith(UpdatePlaceholderHook hook, Action<string, SyncedFile, long>? onSynced = null)
        => new(_journal, _store, _store, _state, _root, new UploadPipelineOptions
        {
            DeviceName = "laptop",
            UtcNow = () => Clock,
            UpdatePlaceholder = hook,
            OnSynced = onSynced,
        });

    [Fact]
    public async Task AChangedFileBecomesAPlaceholderWithoutADownload()
    {
        _s3.Put("root/a.txt", B("one"));
        await _engine.RunOnceAsync(default);
        _s3.Put("root/a.txt", B("version two"));
        int gets = _s3.GetObjectRequests;

        LocalStamp? asked = null;
        await using var engine = EngineWith((string path, RemoteVersion remote, LocalStamp? expected, out LocalStamp placed) =>
        {
            asked = expected;
            WriteLocal(path, new byte[remote.Size], minute: 5);
            placed = new LocalStamp(remote.Size, new FileInfo(Local(path)).LastWriteTimeUtc.Ticks);
            return PlaceholderUpdate.Updated;
        });
        SyncRunResult r = await engine.RunOnceAsync(default);
        Assert.Equal((1, 0L, 0), (r.Pull.Pulled, r.Pull.BytesReceived, r.Push.Uploaded));
        Assert.Equal(3, asked!.Value.Size);
        Assert.Equal(gets, _s3.GetObjectRequests);

        r = await engine.RunOnceAsync(default);
        Assert.Equal((0, 0, 0), (r.Pull.Pulled, r.Pull.Conflicts, r.Push.Uploaded));
    }

    [Fact]
    public async Task AnEditRightAfterThePlaceholderUpdateIsStillSeenAsAnEdit()
    {
        _s3.Put("root/a.txt", B("one"));
        await _engine.RunOnceAsync(default);
        _s3.Put("root/a.txt", B("two"));

        await using var engine = EngineWith((string path, RemoteVersion remote, LocalStamp? expected, out LocalStamp placed) =>
        {
            placed = new LocalStamp(remote.Size, Clock.Ticks);
            WriteLocal(path, B("mine, on top of two"), minute: 5); // saved before the engine records the update
            return PlaceholderUpdate.Updated;
        });
        await Touch("a.txt");
        SyncRunResult r = await engine.RunOnceAsync(default);
        Assert.Equal((1, 1, 0), (r.Pull.Pulled, r.Push.Uploaded, r.Push.Conflicts));
        Assert.Equal(B("mine, on top of two"), _s3.Get("root/a.txt"));
    }

    [Fact]
    public async Task ABusyFileIsLeftAloneAndAnEditToItBecomesAConflict()
    {
        _s3.Put("root/a.txt", B("one"));
        await _engine.RunOnceAsync(default);
        _s3.Put("root/a.txt", B("theirs"));
        int gets = _s3.GetObjectRequests;

        await using var engine = EngineWith((string path, RemoteVersion remote, LocalStamp? expected, out LocalStamp placed) =>
        {
            placed = default;
            return PlaceholderUpdate.Busy;
        });
        SyncRunResult r = await engine.RunOnceAsync(default);
        Assert.Equal((0, 0, 0), (r.Pull.Pulled, r.Pull.Failed, r.Pull.Conflicts));
        Assert.Equal(gets, _s3.GetObjectRequests);
        Assert.Equal(B("one"), File.ReadAllBytes(Local("a.txt")));

        WriteLocal("a.txt", B("mine"), minute: 5);
        await Touch("a.txt");
        r = await engine.RunOnceAsync(default);
        Assert.Equal(1, r.Pull.Conflicts);
        Assert.Equal(B("theirs"), File.ReadAllBytes(Local("a.txt")));
        Assert.Equal(B("mine"), _s3.Get("root/a" + Copy + ".txt"));
    }

    [Fact]
    public async Task AFileOpenForWritingIsNotReplacedOrDeleted()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // Other systems do not enforce share modes.
        }
        _s3.Put("root/a.txt", B("one"));
        _s3.Put("root/b.txt", B("bee"));
        await _engine.RunOnceAsync(default);
        _s3.Put("root/a.txt", B("theirs"));
        await _store.DeleteAsync("b.txt", Precondition.Unconditional, default);

        using (var a = new FileStream(Local("a.txt"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        using (var b = new FileStream(Local("b.txt"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            SyncRunResult r = await _engine.RunOnceAsync(default);
            Assert.Equal((0, 0, 0), (r.Pull.Pulled, r.Pull.DeletedLocal, r.Pull.Failed));
            a.Write(B("mine"));
            b.Write(B("kept"));
        }
        await Touch("a.txt");
        await Touch("b.txt");
        await _engine.RunOnceAsync(default);
        Assert.Equal(B("theirs"), File.ReadAllBytes(Local("a.txt")));
        Assert.Equal(B("mine"), _s3.Get("root/a" + Copy + ".txt"));
        Assert.Equal(B("kept"), _s3.Get("root/b.txt"));
    }

    [Fact]
    public async Task ADownloadedFileIsReportedSyncedAtTheStampItWasPlacedWith()
    {
        _s3.Put("root/a.txt", B("one"));
        var synced = new List<(string, SyncedFile)>();
        await using var engine = EngineWith(
            (string path, RemoteVersion remote, LocalStamp? expected, out LocalStamp placed) =>
            {
                placed = default;
                return PlaceholderUpdate.Unsupported;
            },
            (path, file, _) => synced.Add((path, file)));
        await engine.RunOnceAsync(default);
        (string p, SyncedFile f) = Assert.Single(synced);
        Assert.Equal("a.txt", p);
        Assert.Equal(new FileInfo(Local(p)).LastWriteTimeUtc.Ticks, f.LocalWriteTicks);
        Assert.Equal(f, _state.TryGet(p, out SyncedFile s) ? s : null);
    }

    [Fact]
    public async Task WhatADeadProcessLeftBehindIsClearedWithoutLosingAnEdit()
    {
        foreach (string name in new[] { "missing.txt", "same.txt", "edited.txt" })
        {
            _s3.Put("root/" + name, B("v1"));
        }
        await _engine.RunOnceAsync(default);

        string partial = Local(".hydrant-" + Guid.NewGuid().ToString("N") + ".partial");
        File.WriteAllText(partial, "half a down");
        File.WriteAllText(Local(".hydrant-notes.partial"), "the user's own");
        File.Move(Local("missing.txt"), Local(".hydrant-0a1b2c3d.old.missing.txt"));
        File.Copy(Local("same.txt"), Local(".hydrant-0a1b2c3e.old.same.txt"));
        WriteLocal(".hydrant-0a1b2c3f.old.edited.txt", B("edited just before the crash"), minute: 9);

        await using var engine = new SyncEngine(_journal, _store, _store, _state, _root, new UploadPipelineOptions { DeviceName = "laptop", UtcNow = () => Clock });
        SyncRunResult r = await engine.RunOnceAsync(default);

        Assert.Equal(0, r.Push.Deleted);
        Assert.Equal(B("v1"), File.ReadAllBytes(Local("missing.txt")));
        Assert.Equal(B("v1"), File.ReadAllBytes(Local("edited.txt")));
        Assert.Equal(B("edited just before the crash"), _s3.Get("root/edited" + Copy + ".txt"));
        Assert.Equal([".hydrant-notes.partial"], Directory.GetFiles(_root, ".hydrant-*").Select(f => Path.GetFileName(f)));
    }

    [Fact]
    public async Task AStartUpProbeLeftOnTheServerIsNotSynced()
    {
        _s3.Put("root/.hydrant-precondition-probe-0123456789abcdef0123456789abcdef", B("1"));
        _s3.Put("root/real.txt", B("r"));
        SyncRunResult r = await _engine.RunOnceAsync(default);
        Assert.Equal(1, r.Pull.Pulled);
        Assert.Equal("real.txt", Path.GetFileName(Assert.Single(Directory.GetFiles(_root))));
    }

    [Theory]
    [InlineData(".hydrant-0a1b2c3d.old.report.txt", false)]
    [InlineData("sub/.hydrant-0123456789abcdef0123456789abcdef.partial", false)]
    [InlineData(".hydrant-precondition-probe-0123456789abcdef0123456789abcdef", false)]
    [InlineData(".hydrant-precondition-probe-notes.txt", true)]
    [InlineData(".hydrant-settings.json", true)]
    [InlineData(".hydrant-my-notes.old.txt", true)]
    public void OnlyHydrantsOwnFilesAreSkipped(string path, bool syncable)
        => Assert.Equal(syncable, UploadPipeline.IsSyncablePath(path));

    private Task Rescan() => _journal.AppendAsync(
        new JournalRecord(0, JournalRecordKind.RescanNeeded, "", null, RemoteVersion.None, "start", Clock.Ticks), default).AsTask();

    private async Task SyncThreeFiles()
    {
        foreach (string name in new[] { "a.txt", "sub/b.txt", "sub/c.txt" })
        {
            _s3.Put("root/" + name, B(name));
        }
        await _engine.RunOnceAsync(default);
    }

    [Fact]
    public async Task ARescanSendsARealDelete()
    {
        await SyncThreeFiles();
        File.Delete(Local("sub/b.txt"));
        await Rescan();
        SyncRunResult r = await _engine.RunOnceAsync(default);
        Assert.Equal(1, r.Push.Deleted);
        Assert.Equal(["root/a.txt", "root/sub/c.txt"], _s3.Keys);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMissingOrEmptyFolderStopsTheRoundAndDeletesNothing(bool missing)
    {
        await SyncThreeFiles();
        Directory.Delete(_root, true);
        if (!missing)
        {
            Directory.CreateDirectory(Local("sub"));
        }
        _s3.Put("root/a.txt", B("changed, so a pull would put it back"));
        await Rescan();
        for (int round = 0; round < 2; round++)
        {
            await Assert.ThrowsAnyAsync<IOException>(() => _engine.RunOnceAsync(default));
            await Assert.ThrowsAnyAsync<IOException>(() => _engine.PushOnceAsync(default));
        }
        Assert.Equal(3, _s3.Keys.Count);
        Assert.Equal(!missing, Directory.Exists(_root));
    }

    [Fact]
    public async Task AnEmptyFolderCanBeAllowed()
    {
        await SyncThreeFiles();
        Directory.Delete(Local("sub"), true);
        File.Delete(Local("a.txt"));
        await Rescan();
        await using var engine = new SyncEngine(_journal, _store, _store, _state, _root, new UploadPipelineOptions { AllowEmptyFolder = true });
        SyncRunResult r = await engine.RunOnceAsync(default);
        Assert.Equal(3, r.Push.Deleted);
    }

    [Fact]
    public async Task FilesInAFolderThatCannotBeReadAreNotDeleted()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        await SyncThreeFiles();
        var sub = new DirectoryInfo(Local("sub"));
        var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        var deny = new System.Security.AccessControl.FileSystemAccessRule(me,
            System.Security.AccessControl.FileSystemRights.Read | System.Security.AccessControl.FileSystemRights.ExecuteFile,
            System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
            System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Deny);
        var acl = sub.GetAccessControl();
        acl.AddAccessRule(deny);
        sub.SetAccessControl(acl);
        try
        {
            Assert.False(File.Exists(Local("sub/b.txt"))); // what made them look deleted
            await Rescan();
            SyncRunResult r = await _engine.RunOnceAsync(default);
            Assert.Equal((0, 2, false), (r.Push.Deleted, r.Push.Failed, r.Push.Checkpointed));
            Assert.Equal(3, _s3.Keys.Count);
        }
        finally
        {
            acl.RemoveAccessRule(deny);
            sub.SetAccessControl(acl);
        }
        SyncRunResult after = await _engine.RunOnceAsync(default);
        Assert.Equal((0, 0, 3), (after.Push.Deleted, after.Push.Failed, _s3.Keys.Count));
    }

    [Fact]
    public async Task OnAMountARescanNeverTurnsAMissingPlaceholderIntoADelete()
    {
        await SyncThreeFiles();
        File.Delete(Local("a.txt"));
        File.Delete(Local("sub/b.txt"));
        await _journal.AppendAsync(new JournalRecord(0, JournalRecordKind.Delete, "sub/b.txt", null, RemoteVersion.None, null, 0), default);
        await Rescan();
        await using var engine = new SyncEngine(_journal, _store, _store, _state, _root, new UploadPipelineOptions { RescanFindsDeletes = false });
        SyncRunResult r = await engine.RunOnceAsync(default);
        Assert.Equal(1, r.Push.Deleted); // the one that was reported
        Assert.Equal(["root/a.txt", "root/sub/c.txt"], _s3.Keys);
    }

    [Fact]
    public async Task TheStartUpProbeIsRemovedEvenWhenTheCheckFails()
    {
        Assert.True(await _store.VerifyPreconditionSupportAsync(default));
        _s3.FailPutsAfter = _s3.PutObjectRequests + 1; // the second write fails, with the first already stored
        await Assert.ThrowsAnyAsync<Exception>(() => _store.VerifyPreconditionSupportAsync(default));
        Assert.Empty(_s3.Keys);
    }
}
