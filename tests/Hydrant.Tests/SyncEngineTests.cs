using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class SyncEngineTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hydrant-eng-root-").FullName;
    private readonly string _journalDir = Path.Combine(Path.GetTempPath(), "hydrant-eng-journal-" + Guid.NewGuid().ToString("N"));
    private readonly FakeS3Handler _s3 = new("bucket");
    private readonly S3MutableStore _store;
    private readonly FileSyncJournal _journal;

    public SyncEngineTests()
    {
        _store = S3MutableStore.Create(new Uri("https://s3.example.invalid/"), "bucket", "", "us-east-1", "AKID", "secret", innerHandler: _s3);
        _journal = FileSyncJournal.Open(_journalDir);
    }

    public void Dispose()
    {
        _journal.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _store.Dispose();
        try { Directory.Delete(_root, true); } catch (IOException) { }
        try { Directory.Delete(_journalDir, true); } catch (IOException) { }
    }

    [Fact]
    public async Task AClosedFileIsUploadedSoonWithoutListingTheRemote()
    {
        await using var engine = new SyncEngine(_journal, _store, _store, SyncStateStore.Open(_journalDir), _root)
        {
            RequestDebounce = TimeSpan.FromMilliseconds(50),
        };
        var uploaded = new TaskCompletionSource();
        engine.Progress += e => { if (e.Kind == SyncEventKind.Uploaded) uploaded.TrySetResult(); };
        var firstRound = new TaskCompletionSource();
        engine.RoundCompleted += _ => firstRound.TrySetResult();
        engine.Start(TimeSpan.FromHours(1));
        await firstRound.Task.WaitAsync(TimeSpan.FromSeconds(10));
        int lists = _s3.ListRequests;

        File.WriteAllText(Path.Combine(_root, "saved.txt"), "just saved");
        await _journal.AppendAsync(new JournalRecord(0, JournalRecordKind.Write, "saved.txt", null, RemoteVersion.None, "close", 0), default);
        engine.RequestRound();
        engine.RequestRound(); // merged with the first

        await uploaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("just saved", System.Text.Encoding.UTF8.GetString(_s3.Get("saved.txt")!));
        Assert.Equal(lists, _s3.ListRequests);
    }

    [Fact]
    public async Task UnmodifiedPlaceholdersAreAdoptedWithoutDownloadOrUpload()
    {
        File.WriteAllText(Path.Combine(_root, "ph.bin"), "remote bytes");
        File.WriteAllText(Path.Combine(_root, "edited.bin"), "edited here");
        _s3.Put("ph.bin", System.Text.Encoding.UTF8.GetBytes("remote bytes"));
        _s3.Put("edited.bin", System.Text.Encoding.UTF8.GetBytes("remote copy"));
        await _journal.AppendAsync(new JournalRecord(0, JournalRecordKind.RescanNeeded, "", null, RemoteVersion.None, null, 0), default);

        var options = new UploadPipelineOptions { DeviceName = "pc", IsInSync = p => p == "ph.bin" };
        await using var engine = new SyncEngine(_journal, _store, _store, SyncStateStore.Open(_journalDir), _root, options);
        SyncRunResult r = await engine.RunOnceAsync(default);

        Assert.Equal(1, r.Pull.Adopted);
        Assert.Equal(1, r.Pull.Conflicts); // the edited one is kept twice
        Assert.Equal(1, _s3.GetObjectRequests); // only the edited file was downloaded
        Assert.Equal("remote bytes", System.Text.Encoding.UTF8.GetString(_s3.Get("ph.bin")!));
    }
}
