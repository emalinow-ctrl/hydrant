using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class ConflictRegistryTests : IDisposable
{
    private static readonly DateTime Clock = new(2026, 12, 30, 15, 4, 5, DateTimeKind.Utc);
    private const string CopyName = "doc.conflict-laptop-20261230T150405Z.txt";

    private readonly string _root = Directory.CreateTempSubdirectory("hydrant-cr-root-").FullName;
    private readonly string _journalDir = Path.Combine(Path.GetTempPath(), "hydrant-cr-journal-" + Guid.NewGuid().ToString("N"));
    private readonly FakeS3Handler _s3 = new("bucket");
    private readonly S3MutableStore _store;
    private readonly FileSyncJournal _journal;
    private readonly SyncEngine _engine;
    private readonly ConflictRegistry _conflicts;

    public ConflictRegistryTests()
    {
        _store = S3MutableStore.Create(new Uri("https://s3.example.invalid/"), "bucket", "", "us-east-1", "AKID", "secret", innerHandler: _s3);
        _journal = FileSyncJournal.Open(_journalDir);
        _conflicts = ConflictRegistry.Open(_journalDir);
        _engine = new SyncEngine(_journal, _store, _store, SyncStateStore.Open(_journalDir), _root,
            new UploadPipelineOptions { DeviceName = "laptop", UtcNow = () => Clock });
        _engine.Progress += e => _conflicts.Record(e, Clock);
    }

    public void Dispose()
    {
        _engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _journal.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _store.Dispose();
        try { Directory.Delete(_root, true); } catch (IOException) { }
        try { Directory.Delete(_journalDir, true); } catch (IOException) { }
    }

    private string Local(string rel) => Path.Combine(_root, rel);

    private async Task<ConflictEntry> MakeConflictAsync()
    {
        File.WriteAllText(Local("doc.txt"), "base");
        await _journal.AppendAsync(new JournalRecord(0, JournalRecordKind.Write, "doc.txt", null, RemoteVersion.None, null, 0), default);
        await _engine.RunOnceAsync(default);

        _s3.Put("doc.txt", Encoding.UTF8.GetBytes("theirs"));
        File.WriteAllText(Local("doc.txt"), "mine, longer");
        File.SetLastWriteTimeUtc(Local("doc.txt"), Clock.AddMinutes(5));
        await _journal.AppendAsync(new JournalRecord(0, JournalRecordKind.Write, "doc.txt", null, RemoteVersion.None, null, 0), default);
        await _engine.RunOnceAsync(default);
        return Assert.Single(_conflicts.List());
    }

    [Fact]
    public async Task ConflictsAreRecordedAndSurviveARestart()
    {
        ConflictEntry c = await MakeConflictAsync();
        Assert.Equal("doc.txt", c.Path);
        Assert.Equal(CopyName, c.CopyPath);
        Assert.True(c.IsOpen);

        ConflictRegistry reopened = ConflictRegistry.Open(_journalDir);
        Assert.Equal(c, Assert.Single(reopened.List()));
    }

    [Fact]
    public async Task KeepLocalPutsYourVersionBackEverywhere()
    {
        ConflictEntry c = await MakeConflictAsync();
        ConflictEntry done = await _conflicts.ResolveAsync(c.Id[..4], ConflictChoice.KeepLocal, _root, _journal, default);
        Assert.Equal("kept-local", done.State);
        Assert.Empty(_conflicts.List());

        SyncRunResult r = await _engine.RunOnceAsync(default);
        Assert.Equal((0, 0), (r.Pull.Conflicts, r.Push.Conflicts));
        Assert.Equal("mine, longer", File.ReadAllText(Local("doc.txt")));
        Assert.False(File.Exists(Local(CopyName)));
        Assert.Equal("mine, longer", Encoding.UTF8.GetString(_s3.Get("doc.txt")!));
        Assert.Null(_s3.Get(CopyName));
    }

    [Fact]
    public async Task KeepRemoteDropsYourCopyEverywhere()
    {
        ConflictEntry c = await MakeConflictAsync();
        await _conflicts.ResolveAsync(c.Id, ConflictChoice.KeepRemote, _root, _journal, default);
        await _engine.RunOnceAsync(default);
        Assert.Equal("theirs", File.ReadAllText(Local("doc.txt")));
        Assert.False(File.Exists(Local(CopyName)));
        Assert.Null(_s3.Get(CopyName));
        Assert.Equal(new[] { "doc.txt" }, _s3.Keys);
    }

    [Fact]
    public async Task UnknownIdsAreRefused()
    {
        await MakeConflictAsync();
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _conflicts.ResolveAsync("zzzz", ConflictChoice.KeepBoth, _root, _journal, default));
    }

    [Fact]
    public void LinesWithTabsAndNewlinesInPathsRoundTrip()
    {
        string dir = Directory.CreateTempSubdirectory("hydrant-cr-tsv-").FullName;
        try
        {
            ConflictRegistry r = ConflictRegistry.Open(dir);
            ConflictEntry e = r.Record(new SyncEvent(SyncEventKind.Conflict, "a\tb\\c\nd.txt", null, 0, "why"), Clock)!;
            Assert.Null(r.Record(new SyncEvent(SyncEventKind.Uploaded, "x", null, 0, null), Clock));
            Assert.Equal(e, Assert.Single(ConflictRegistry.Open(dir).List()));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private sealed class EventHandlerHost : IControlPlaneHandler
    {
        public event Action<SyncEvent>? Events;

        public void Raise(SyncEvent e) => Events?.Invoke(e);

        public int Subscribers => Events?.GetInvocationList().Length ?? 0;

        public DaemonStatusDto GetStatus() => new();
        public ControlActionDto AddMount(string[] commandAndArgs) => new();
        public ControlActionDto RemoveMount(string syncRoot, bool unregister) => new();
        public ControlActionDto DehydrateAll() => new();
        public ControlActionDto RequestStop() => new();

        public ConflictListDto ListConflicts() => new() { Conflicts = [new ConflictDto { Id = "abcd1234", Path = "p.txt" }] };

        public IDisposable? SubscribeSyncEvents(Action<SyncEvent> onEvent)
        {
            Events += onEvent;
            return new Off(() => Events -= onEvent);
        }

        private sealed class Off(Action a) : IDisposable
        {
            public void Dispose() => a();
        }
    }

    [Fact]
    public async Task ThePipeStreamsEventsAndStillAnswersOtherRequests()
    {
        string pipe = "hydrant-test-" + Guid.NewGuid().ToString("N")[..12];
        var host = new EventHandlerHost();
        using var server = new ControlPlaneServer(host, pipe);

        await using var sub = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await sub.ConnectAsync(5000);
        await sub.WriteAsync("subscribe\n"u8.ToArray());
        await sub.FlushAsync();
        using var reader = new StreamReader(sub, Encoding.UTF8, leaveOpen: true);
        string? hello = await reader.ReadLineAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("\"ok\":true", hello);

        // While a stream is open, ordinary requests are still served.
        string list = await ControlPlaneServer.SendRequestAsync(new ControlRequestDto { Action = "conflicts" }, pipe, 5000);
        Assert.Equal("abcd1234", JsonSerializer.Deserialize(list, ControlPlaneJsonContext.Default.ConflictListDto)!.Conflicts[0].Id);

        Assert.Equal(1, host.Subscribers);
        host.Raise(new SyncEvent(SyncEventKind.Uploaded, "dir/a.bin", null, 42, null));
        string? line = await reader.ReadLineAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        SyncEventDto dto = JsonSerializer.Deserialize(line!, ControlPlaneJsonContext.Default.SyncEventDto)!;
        Assert.Equal(("uploaded", "dir/a.bin", 42L), (dto.Kind, dto.Path, dto.Bytes));
    }
}
