using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class ChangeJournalRecorderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hydrant-recorder-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public async Task HostChangesLandInTheJournalInOrder()
    {
        var feed = new ChangeFeed();
        await using (FileSyncJournal journal = FileSyncJournal.Open(_dir))
        {
            await using (var recorder = new ChangeJournalRecorder(journal, feed))
            {
                Assert.True(feed.HasSubscribers);
                feed.Publish(new HostChange(HostChangeKind.Closed, "a.bin", null, 1));
                feed.Publish(new HostChange(HostChangeKind.Renamed, "a.bin", "b.bin", 2));
                feed.Publish(new HostChange(HostChangeKind.Deleted, "c.bin", null, 3));
            }
            Assert.False(feed.HasSubscribers);
        }

        await using FileSyncJournal reopened = FileSyncJournal.Open(_dir);
        var records = new List<JournalRecord>();
        await foreach (JournalRecord r in reopened.ReplayAsync(0, default))
        {
            records.Add(r);
        }

        Assert.Equal(3, records.Count);
        Assert.Equal(JournalRecordKind.Write, records[0].Kind);
        Assert.Equal(ChangeJournalRecorder.CloseDetail, records[0].Detail);
        Assert.Equal(JournalRecordKind.Rename, records[1].Kind);
        Assert.Equal("a.bin", records[1].Path);
        Assert.Equal("b.bin", records[1].OtherPath);
        Assert.Equal(JournalRecordKind.Delete, records[2].Kind);
        Assert.Equal(3, records[2].TimestampUtcTicks);
    }

    [Fact]
    public async Task ABurstFromManyThreadsIsRecordedOnce()
    {
        var feed = new ChangeFeed();
        await using FileSyncJournal journal = FileSyncJournal.Open(_dir);
        long recorded;
        await using (var recorder = new ChangeJournalRecorder(journal, feed))
        {
            Parallel.For(0, 2_000, i => feed.Publish(new HostChange(HostChangeKind.Closed, $"f/{i}.bin", null, i)));
            await recorder.DisposeAsync();
            recorded = recorder.Recorded;
            Assert.Equal(0, recorder.Failed);
        }

        Assert.Equal(2_000, recorded);
        var paths = new HashSet<string>();
        await foreach (JournalRecord r in journal.ReplayAsync(0, default))
        {
            Assert.True(paths.Add(r.Path));
        }
        Assert.Equal(2_000, paths.Count);
    }

    [Fact]
    public async Task AJournalFailureIsCountedAndReported()
    {
        var feed = new ChangeFeed();
        var seen = new List<string>();
        await using (var recorder = new ChangeJournalRecorder(new FailingJournal(), feed))
        {
            recorder.RecordFailed += (c, _) => { lock (seen) { seen.Add(c.RelativePath); } };
            feed.Publish(new HostChange(HostChangeKind.Closed, "x.bin", null, 1));
            await recorder.DisposeAsync();
            Assert.Equal(1, recorder.Failed);
            Assert.Equal(0, recorder.Recorded);
        }
        Assert.Equal(new[] { "x.bin" }, seen);
    }

    private sealed class FailingJournal : ISyncJournal
    {
        public ValueTask<long> AppendAsync(JournalRecord record, CancellationToken cancellationToken)
            => ValueTask.FromException<long>(new IOException("disk full"));

        public async IAsyncEnumerable<JournalRecord> ReplayAsync(long fromLsn, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }

        public ValueTask CheckpointAsync(long lsn, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
