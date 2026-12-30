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
        Assert.True(_s3.Keys.Contains("root/gone.txt"));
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
}
