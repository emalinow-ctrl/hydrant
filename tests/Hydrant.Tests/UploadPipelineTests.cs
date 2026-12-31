using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class UploadPipelineTests : IDisposable
{
    private static readonly DateTime Clock = new(2026, 12, 30, 15, 4, 5, DateTimeKind.Utc);

    private readonly string _root = Directory.CreateTempSubdirectory("hydrant-up-root-").FullName;
    private readonly string _journalDir = Path.Combine(Path.GetTempPath(), "hydrant-up-journal-" + Guid.NewGuid().ToString("N"));
    private readonly FakeS3Handler _s3 = new("bucket");
    private readonly S3MutableStore _store;

    public UploadPipelineTests()
    {
        _store = S3MutableStore.Create(new Uri("https://s3.example.invalid/"), "bucket", "", "us-east-1", "AKID", "secret", innerHandler: _s3);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_root, true); } catch (IOException) { }
        try { Directory.Delete(_journalDir, true); } catch (IOException) { }
    }

    private sealed class Rig : IAsyncDisposable
    {
        public required FileSyncJournal Journal { get; init; }
        public required SyncStateStore State { get; init; }
        public required UploadPipeline Pipeline { get; init; }
        public List<SyncEvent> Events { get; } = [];

        public ValueTask DisposeAsync() => Journal.DisposeAsync();
    }

    private Rig Open(int parallelParts = 4)
    {
        var journal = FileSyncJournal.Open(_journalDir);
        var state = SyncStateStore.Open(_journalDir);
        var pipeline = new UploadPipeline(journal, _store, state, _root, new UploadPipelineOptions
        {
            DeviceName = "laptop",
            UtcNow = () => Clock,
            PartSize = 5 * 1024 * 1024,
            MaxParallelParts = parallelParts,
        });
        var rig = new Rig { Journal = journal, State = state, Pipeline = pipeline };
        pipeline.Progress += e => { lock (rig.Events) { rig.Events.Add(e); } };
        return rig;
    }

    private byte[] WriteLocal(string rel, int size, int seed, int minuteOffset = 0)
    {
        byte[] data = new byte[size];
        new Random(seed).NextBytes(data);
        string full = Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, data);
        File.SetLastWriteTimeUtc(full, Clock.AddMinutes(-100 + minuteOffset));
        return data;
    }

    private static Task Record(Rig rig, JournalRecordKind kind, string path, string? other = null)
        => rig.Journal.AppendAsync(new JournalRecord(0, kind, path, other, RemoteVersion.None, null, Clock.Ticks), default).AsTask();

    [Fact]
    public async Task NewAndEditedFilesGoUpAndTheJournalIsCheckpointed()
    {
        await using Rig rig = Open();
        byte[] a = WriteLocal("docs/a.txt", 1000, 1);
        await Record(rig, JournalRecordKind.Write, "docs/a.txt");

        UploadRunResult r = await rig.Pipeline.RunOnceAsync(default);
        Assert.Equal((1, 0, 0), (r.Uploaded, r.Failed, r.Conflicts));
        Assert.True(r.Checkpointed);
        Assert.Equal(a, _s3.Get("docs/a.txt"));
        Assert.True(rig.State.TryGet("docs/a.txt", out SyncedFile synced));
        Assert.Equal(_s3.ETagOf("docs/a.txt"), synced.Remote.Value);

        // A close with no write is skipped without reading the file.
        await Record(rig, JournalRecordKind.Write, "docs/a.txt");
        r = await rig.Pipeline.RunOnceAsync(default);
        Assert.Equal((0, 1), (r.Uploaded, r.Skipped));

        byte[] a2 = WriteLocal("docs/a.txt", 2000, 2, minuteOffset: 1);
        await Record(rig, JournalRecordKind.Write, "docs/a.txt");
        r = await rig.Pipeline.RunOnceAsync(default);
        Assert.Equal(1, r.Uploaded);
        Assert.Equal(a2, _s3.Get("docs/a.txt"));
    }

    [Fact]
    public async Task ARemoteChangeIsNeverOverwrittenAndBothVersionsSurvive()
    {
        await using Rig rig = Open();
        WriteLocal("report.docx", 500, 3);
        await Record(rig, JournalRecordKind.Write, "report.docx");
        await rig.Pipeline.RunOnceAsync(default);

        byte[] theirs = [1, 2, 3];
        _s3.Put("report.docx", theirs);
        byte[] mine = WriteLocal("report.docx", 600, 4, minuteOffset: 1);
        await Record(rig, JournalRecordKind.Write, "report.docx");

        UploadRunResult r = await rig.Pipeline.RunOnceAsync(default);
        Assert.Equal((0, 1, 0), (r.Uploaded, r.Conflicts, r.Failed));
        Assert.Equal(theirs, _s3.Get("report.docx"));
        const string copy = "report.conflict-laptop-20261230T150405Z.docx";
        Assert.Equal(mine, _s3.Get(copy));
        Assert.Equal(mine, File.ReadAllBytes(Path.Combine(_root, copy)));
        Assert.False(File.Exists(Path.Combine(_root, "report.docx"))); // the pull side brings theirs down
        Assert.False(rig.State.TryGet("report.docx", out _));
        Assert.True(rig.State.TryGet(copy, out _));
        Assert.Contains(rig.Events, e => e.Kind == SyncEventKind.Conflict && e.OtherPath == copy);
        Assert.Equal(0, _s3.OpenUploads);
    }

    [Fact]
    public async Task DeletesAreConditionalToo()
    {
        await using Rig rig = Open();
        WriteLocal("a.bin", 10, 5);
        WriteLocal("b.bin", 10, 6);
        await Record(rig, JournalRecordKind.Write, "a.bin");
        await Record(rig, JournalRecordKind.Write, "b.bin");
        await rig.Pipeline.RunOnceAsync(default);

        File.Delete(Path.Combine(_root, "a.bin"));
        File.Delete(Path.Combine(_root, "b.bin"));
        _s3.Put("b.bin", [9, 9]); // changed remotely after we last saw it
        await Record(rig, JournalRecordKind.Delete, "a.bin");
        await Record(rig, JournalRecordKind.Delete, "b.bin");

        UploadRunResult r = await rig.Pipeline.RunOnceAsync(default);
        Assert.Equal((1, 1), (r.Deleted, r.Conflicts));
        Assert.Null(_s3.Get("a.bin"));
        Assert.Equal(new byte[] { 9, 9 }, _s3.Get("b.bin"));
        Assert.False(rig.State.TryGet("b.bin", out _));
    }

    [Fact]
    public async Task ARenamedFolderIsCopiedOnTheServerNotSentAgain()
    {
        await using Rig rig = Open();
        byte[] x = WriteLocal("old/x.bin", 6 * 1024 * 1024, 7);
        byte[] y = WriteLocal("old/sub/y.bin", 100, 8);
        await Record(rig, JournalRecordKind.Write, "old/x.bin");
        await Record(rig, JournalRecordKind.Write, "old/sub/y.bin");
        await rig.Pipeline.RunOnceAsync(default);
        int parts = _s3.PartRequests, puts = _s3.PutObjectRequests;

        Directory.Move(Path.Combine(_root, "old"), Path.Combine(_root, "new"));
        await Record(rig, JournalRecordKind.Rename, "old", "new");
        UploadRunResult r = await rig.Pipeline.RunOnceAsync(default);

        Assert.Equal((2, 0, 0, 0), (r.Renamed, r.Uploaded, r.Deleted, r.Failed));
        Assert.Equal((parts, puts), (_s3.PartRequests, _s3.PutObjectRequests));
        Assert.Equal(x, _s3.Get("new/x.bin"));
        Assert.Equal(y, _s3.Get("new/sub/y.bin"));
        Assert.DoesNotContain(_s3.Keys, k => k.StartsWith("old/", StringComparison.Ordinal));
        Assert.True(rig.State.TryGet("new/sub/y.bin", out _));
        Assert.False(rig.State.TryGet("old/sub/y.bin", out _));
    }

    [Fact]
    public async Task AnInterruptedUploadResumesAfterARestartWithoutResendingParts()
    {
        byte[] data = WriteLocal("big.iso", 21 * 1024 * 1024, 9); // five 5 MiB parts
        await using (Rig first = Open(parallelParts: 1))
        {
            await Record(first, JournalRecordKind.Write, "big.iso");
            _s3.FailPartsAfter = 3;
            UploadRunResult r = await first.Pipeline.RunOnceAsync(default);
            Assert.Equal((0, 1, false), (r.Uploaded, r.Failed, r.Checkpointed));
            Assert.Equal(1, _s3.OpenUploads); // kept for resume, not aborted
        }

        _s3.FailPartsAfter = int.MaxValue;
        int before = _s3.PartRequests; // 3 stored, 1 refused
        await using Rig second = Open(parallelParts: 1); // a fresh process: journal and state reopened from disk
        UploadRunResult r2 = await second.Pipeline.RunOnceAsync(default);
        Assert.Equal((1, 0, true), (r2.Uploaded, r2.Failed, r2.Checkpointed));
        Assert.Equal(2, _s3.PartRequests - before); // only parts 4 and 5
        Assert.Equal(data, _s3.Get("big.iso"));
        Assert.Contains(second.Events, e => e.Kind == SyncEventKind.Uploaded && e.Detail == "resumed");
        Assert.Equal(0, _s3.OpenUploads);
    }

    // Syncs big.bin, edits it, and stops the upload of the edit after two of its three parts.
    private async Task<byte[]> StopAnEditHalfway()
    {
        WriteLocal("big.bin", 11 * 1024 * 1024, 20);
        await using Rig rig = Open(parallelParts: 1);
        await Record(rig, JournalRecordKind.Write, "big.bin");
        Assert.Equal(1, (await rig.Pipeline.RunOnceAsync(default)).Uploaded);

        byte[] edit = WriteLocal("big.bin", 11 * 1024 * 1024, 21, minuteOffset: 1);
        await Record(rig, JournalRecordKind.Write, "big.bin");
        _s3.FailPartsAfter = _s3.PartRequests + 2;
        Assert.Equal(1, (await rig.Pipeline.RunOnceAsync(default)).Failed);
        _s3.FailPartsAfter = int.MaxValue;
        Assert.Equal(1, _s3.OpenUploads);
        return edit;
    }

    [Theory]
    [InlineData("nothing", 1)]
    [InlineData("object deleted", 4)] // the last part, then all three for the new object
    [InlineData("upload expired", 3)]
    public async Task AnInterruptedEditIsSentWhateverHappenedOnTheServer(string meanwhile, int partsSent)
    {
        byte[] edit = await StopAnEditHalfway();
        if (meanwhile == "object deleted") _s3.Delete("big.bin");
        if (meanwhile == "upload expired") _s3.DropUploads();

        int before = _s3.PartRequests;
        await using Rig rig = Open(parallelParts: 1);
        UploadRunResult r = await rig.Pipeline.RunOnceAsync(default);
        Assert.Equal((1, 0, 0, true), (r.Uploaded, r.Failed, r.Conflicts, r.Checkpointed));
        Assert.Equal(["big.bin"], _s3.Keys);
        Assert.Equal(edit, _s3.Get("big.bin"));
        Assert.Equal((partsSent, 0), (_s3.PartRequests - before, _s3.OpenUploads));
    }

    [Fact]
    public async Task AnInterruptedEditIsSentAfterAPullSawTheObjectDeleted()
    {
        byte[] edit = await StopAnEditHalfway();
        _s3.Delete("big.bin");
        await using Rig rig = Open(parallelParts: 1);
        await using var engine = new SyncEngine(rig.Journal, _store, _store, rig.State, _root, new UploadPipelineOptions { PartSize = 5 * 1024 * 1024 });
        SyncRunResult r = await engine.RunOnceAsync(default);
        Assert.Equal((1, 0, 0), (r.Push.Uploaded, r.Push.Failed, r.Push.Conflicts));
        Assert.Equal(["big.bin"], _s3.Keys);
        Assert.Equal(edit, _s3.Get("big.bin"));
        Assert.Equal(0, _s3.OpenUploads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoConflictsOnOneFileInTheSameSecondKeepBothCopies(bool pullFirst)
    {
        await using Rig rig = Open(); // its clock stands still
        await using var engine = new SyncEngine(rig.Journal, _store, _store, rig.State, _root, new UploadPipelineOptions { DeviceName = "laptop", UtcNow = () => Clock });
        WriteLocal("a.txt", 100, 30);
        await Record(rig, JournalRecordKind.Write, "a.txt");
        await engine.RunOnceAsync(default);

        var edits = new List<byte[]>();
        for (int i = 1; i <= 2; i++)
        {
            edits.Add(WriteLocal("a.txt", 100, 30 + i, minuteOffset: i));
            await Record(rig, JournalRecordKind.Write, "a.txt");
            _s3.Put("a.txt", [(byte)i]);
            SyncRunResult r = await (pullFirst ? engine.RunOnceAsync(default) : engine.PushOnceAsync(default));
            Assert.Equal((0, 0, 1), (r.Pull.Failed, r.Push.Failed, r.Pull.Conflicts + r.Push.Conflicts));
            await engine.RunOnceAsync(default);
        }

        string[] copies = [.. _s3.Keys.Where(k => k.StartsWith("a.conflict-laptop-", StringComparison.Ordinal))];
        Assert.Equal(edits, copies.Select(k => _s3.Get(k)!));
        Assert.Equal(edits, copies.Select(k => File.ReadAllBytes(Path.Combine(_root, k))));
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(Path.Combine(_root, "a.txt")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnInterruptedEditNeverReplacesANewerVersion(bool pullFirst)
    {
        byte[] edit = await StopAnEditHalfway();
        byte[] theirs = [1, 2, 3];
        _s3.Put("big.bin", theirs);
        await using Rig rig = Open(parallelParts: 1);
        await using var engine = new SyncEngine(rig.Journal, _store, _store, rig.State, _root, new UploadPipelineOptions { PartSize = 5 * 1024 * 1024, DeviceName = "laptop" });
        await (pullFirst ? engine.RunOnceAsync(default) : engine.PushOnceAsync(default));
        await engine.RunOnceAsync(default);
        Assert.Equal(theirs, _s3.Get("big.bin"));
        string copy = Assert.Single(_s3.Keys, k => k.StartsWith("big.conflict-laptop-", StringComparison.Ordinal));
        Assert.Equal(edit, _s3.Get(copy));
        Assert.Equal(theirs, File.ReadAllBytes(Path.Combine(_root, "big.bin")));
        Assert.Equal(edit, File.ReadAllBytes(Path.Combine(_root, copy)));
    }

    [Fact]
    public async Task ASmallEditOfAnObjectDeletedMeanwhileIsSentUnderItsOwnName()
    {
        await using Rig rig = Open();
        WriteLocal("a.txt", 100, 22);
        await Record(rig, JournalRecordKind.Write, "a.txt");
        await rig.Pipeline.RunOnceAsync(default);
        _s3.Delete("a.txt");
        byte[] edit = WriteLocal("a.txt", 100, 23, minuteOffset: 1);
        await Record(rig, JournalRecordKind.Write, "a.txt");
        UploadRunResult r = await rig.Pipeline.RunOnceAsync(default);
        Assert.Equal((1, 0, 0), (r.Uploaded, r.Failed, r.Conflicts));
        Assert.Equal(["a.txt"], _s3.Keys);
        Assert.Equal(edit, _s3.Get("a.txt"));
    }

    [Fact]
    public async Task AFileChangedSinceTheInterruptedUploadStartsOver()
    {
        WriteLocal("v.bin", 11 * 1024 * 1024, 10);
        await using (Rig first = Open(parallelParts: 1))
        {
            await Record(first, JournalRecordKind.Write, "v.bin");
            _s3.FailPartsAfter = 1;
            await first.Pipeline.RunOnceAsync(default);
        }
        _s3.FailPartsAfter = int.MaxValue;
        byte[] newer = WriteLocal("v.bin", 12 * 1024 * 1024, 11, minuteOffset: 5);

        await using Rig second = Open();
        await Record(second, JournalRecordKind.Write, "v.bin");
        UploadRunResult r = await second.Pipeline.RunOnceAsync(default);
        Assert.Equal(1, r.Uploaded);
        Assert.Equal(newer, _s3.Get("v.bin"));
        Assert.Equal(0, _s3.OpenUploads); // the stale upload was aborted
    }

    [Fact]
    public async Task StateIsRebuiltFromCommittedRecordsAfterACrashBeforeItWasSaved()
    {
        WriteLocal("c.txt", 50, 12);
        await using (Rig first = Open())
        {
            await Record(first, JournalRecordKind.Write, "c.txt");
            await first.Pipeline.RunOnceAsync(default);
        }
        // Lose the state file and the checkpoint, as if the process died right after the commit was journaled.
        File.Delete(Path.Combine(_journalDir, SyncStateStore.FileName));
        File.Delete(Path.Combine(_journalDir, FileSyncJournal.CheckpointFileName));

        await using Rig second = Open();
        Assert.Equal(0, second.State.Count);
        UploadRunResult r = await second.Pipeline.RunOnceAsync(default);
        Assert.Equal((0, 0), (r.Uploaded, r.Conflicts));
        Assert.True(second.State.TryGet("c.txt", out _));
    }

    [Fact]
    public async Task ARescanUploadsEverythingNotYetSynced()
    {
        await using Rig rig = Open();
        for (int i = 0; i < 20; i++)
        {
            WriteLocal($"many/f{i:D2}.txt", 100 + i, 100 + i);
        }
        await rig.Journal.AppendAsync(new JournalRecord(0, JournalRecordKind.RescanNeeded, "", null, RemoteVersion.None, null, Clock.Ticks), default);
        UploadRunResult r = await rig.Pipeline.RunOnceAsync(default);
        Assert.Equal(20, r.Uploaded);
        Assert.Equal(20, _s3.Keys.Count);

        await rig.Journal.AppendAsync(new JournalRecord(0, JournalRecordKind.RescanNeeded, "", null, RemoteVersion.None, null, Clock.Ticks), default);
        r = await rig.Pipeline.RunOnceAsync(default);
        Assert.Equal((0, 20), (r.Uploaded, r.Skipped));
    }

    [Fact]
    public async Task InSyncPlaceholdersAreLeftAlone()
    {
        var journal = FileSyncJournal.Open(_journalDir);
        await using var _ = journal;
        WriteLocal("placeholder.bin", 10, 13);
        var pipeline = new UploadPipeline(journal, _store, SyncStateStore.Open(_journalDir), _root,
            new UploadPipelineOptions { IsInSync = p => p == "placeholder.bin" });
        await journal.AppendAsync(new JournalRecord(0, JournalRecordKind.Write, "placeholder.bin", null, RemoteVersion.None, null, 0), default);
        UploadRunResult r = await pipeline.RunOnceAsync(default);
        Assert.Equal((0, 1), (r.Uploaded, r.Skipped));
        Assert.Empty(_s3.Keys);
    }

    [Fact]
    public async Task ManyFilesUploadInParallelWithinASmallBufferBudget()
    {
        var journal = FileSyncJournal.Open(_journalDir);
        await using var _ = journal;
        var expected = new Dictionary<string, byte[]>();
        for (int i = 0; i < 60; i++)
        {
            expected[$"many/s{i:D2}.bin"] = WriteLocal($"many/s{i:D2}.bin", 2000 + i * 37, 500 + i);
        }
        expected["many/big.bin"] = WriteLocal("many/big.bin", 13 * 1024 * 1024, 600); // three parts, each larger than the budget
        await journal.AppendAsync(new JournalRecord(0, JournalRecordKind.RescanNeeded, "", null, RemoteVersion.None, null, 0), default);

        var pipeline = new UploadPipeline(journal, _store, SyncStateStore.Open(_journalDir), _root, new UploadPipelineOptions
        {
            MaxParallelFiles = 32,
            MaxParallelParts = 8,
            MaxBufferedBytes = 1024 * 1024,
            PartSize = 5 * 1024 * 1024,
        });
        UploadRunResult r = await pipeline.RunOnceAsync(default).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal((61, 0), (r.Uploaded, r.Failed));
        // One 5 MiB part at a time (it is larger than the 1 MiB budget, so it goes alone), plus the small-file budget.
        Assert.InRange(pipeline.PeakBufferedBytes, 1, 5 * 1024 * 1024 + 4 * 1024 * 1024);
        foreach ((string path, byte[] data) in expected)
        {
            Assert.Equal(data, _s3.Get(path));
        }
    }

    [Fact]
    public void SyncStateRoundTripsAndRejectsDamage()
    {
        var files = new Dictionary<string, SyncedFile>(StringComparer.OrdinalIgnoreCase)
        {
            ["a/b.txt"] = new(new RemoteVersion("\"e\"", 5), 5, 638_000_000_000_000_000, "ab"),
            ["c.txt"] = new(RemoteVersion.None, 0, 1, ""),
        };
        byte[] bytes = SyncStateStore.Serialize(files);
        var back = new Dictionary<string, SyncedFile>();
        SyncStateStore.Load(bytes, back);
        Assert.Equal(files["a/b.txt"], back["a/b.txt"]);
        Assert.Equal(files["c.txt"], back["c.txt"]);

        bytes[10] ^= 1;
        Assert.Throws<InvalidDataException>(() => SyncStateStore.Load(bytes, new Dictionary<string, SyncedFile>()));
    }

    [Theory]
    [InlineData("dir/name.txt", "dir/name.conflict-my_pc-20261230T150405Z.txt")]
    [InlineData("noext", "noext.conflict-my_pc-20261230T150405Z")]
    [InlineData(".bashrc", ".bashrc.conflict-my_pc-20261230T150405Z")]
    [InlineData("a/b.tar.gz", "a/b.tar.conflict-my_pc-20261230T150405Z.gz")]
    public void ConflictCopiesAreNamedPredictably(string path, string expected)
        => Assert.Equal(expected, UploadPipeline.ConflictCopyName(path, "my pc", Clock));
}
