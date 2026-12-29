using System.Runtime.CompilerServices;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class SyncContractsTests
{
    [Theory]
    [InlineData(LocalChange.Clean, RemoteChange.Same, SyncAction.Nothing)]
    [InlineData(LocalChange.Clean, RemoteChange.Modified, SyncAction.PullRemote)]
    [InlineData(LocalChange.Clean, RemoteChange.Deleted, SyncAction.DropLocalRecord)]
    [InlineData(LocalChange.Modified, RemoteChange.Same, SyncAction.UploadLocal)]
    [InlineData(LocalChange.Modified, RemoteChange.Modified, SyncAction.KeepBothAsConflict)]
    [InlineData(LocalChange.Modified, RemoteChange.Deleted, SyncAction.RecreateRemote)]
    [InlineData(LocalChange.Deleted, RemoteChange.Same, SyncAction.DeleteRemote)]
    [InlineData(LocalChange.Deleted, RemoteChange.Modified, SyncAction.RestoreFromRemote)]
    [InlineData(LocalChange.Deleted, RemoteChange.Deleted, SyncAction.DropLocalRecord)]
    public void KeepBothResolver_FollowsStateTable(LocalChange local, RemoteChange remote, SyncAction expected)
        => Assert.Equal(expected, KeepBothConflictResolver.Instance.Resolve(local, remote));

    [Fact]
    public void KeepBothResolver_NeverDiscardsAChangedSide()
    {
        foreach (LocalChange local in Enum.GetValues<LocalChange>())
        {
            foreach (RemoteChange remote in Enum.GetValues<RemoteChange>())
            {
                SyncAction action = KeepBothConflictResolver.Instance.Resolve(local, remote);
                if (local == LocalChange.Modified)
                {
                    Assert.NotEqual(SyncAction.PullRemote, action);
                    Assert.NotEqual(SyncAction.DropLocalRecord, action);
                }
                if (remote == RemoteChange.Modified)
                {
                    Assert.NotEqual(SyncAction.UploadLocal, action);
                    Assert.NotEqual(SyncAction.DeleteRemote, action);
                }
            }
        }
    }

    [Fact]
    public void IfMatch_RequiresAKnownVersion()
    {
        Assert.Throws<ArgumentException>(() => Precondition.IfMatch(RemoteVersion.None));
        Precondition p = Precondition.IfMatch(new RemoteVersion("\"e1\"", 10));
        Assert.Equal(PreconditionKind.MustMatch, p.Kind);
        Assert.Equal("\"e1\"", p.Expected.Value);
    }

    [Fact]
    public async Task InMemoryFakes_UploadUnderPreconditionAndJournalReplay()
    {
        var store = new InMemoryMutableStore();
        var journal = new InMemoryJournal();

        await using (IUploadSession up = await store.BeginUploadAsync("a.bin", 6, Precondition.IfAbsent, default))
        {
            await journal.AppendAsync(Rec(JournalRecordKind.UploadStarted, "a.bin", detail: up.ResumeToken), default);
            await up.PutPartAsync(2, "def"u8.ToArray(), default);
            await up.PutPartAsync(1, "abc"u8.ToArray(), default);
            RemoteVersion v1 = await up.CommitAsync(default);
            await journal.AppendAsync(Rec(JournalRecordKind.Committed, "a.bin", v1), default);
            Assert.Equal("abcdef"u8.ToArray(), store.Content("a.bin"));
        }

        // A second create of the same path fails its precondition instead of overwriting.
        await using (IUploadSession again = await store.BeginUploadAsync("a.bin", 1, Precondition.IfAbsent, default))
        {
            await again.PutPartAsync(1, "x"u8.ToArray(), default);
            await Assert.ThrowsAsync<PreconditionFailedException>(async () => await again.CommitAsync(default));
        }

        // A stale If-Match fails too.
        await Assert.ThrowsAsync<PreconditionFailedException>(async () =>
            await store.DeleteAsync("a.bin", Precondition.IfMatch(new RemoteVersion("stale", 6)), default));

        var replayed = new List<JournalRecord>();
        await foreach (JournalRecord r in journal.ReplayAsync(0, default))
        {
            replayed.Add(r);
        }
        Assert.Equal(new[] { JournalRecordKind.UploadStarted, JournalRecordKind.Committed }, replayed.Select(r => r.Kind).ToArray());
        Assert.True(replayed[0].Lsn < replayed[1].Lsn);

        await journal.CheckpointAsync(replayed[0].Lsn, default);
        var afterCheckpoint = new List<JournalRecord>();
        await foreach (JournalRecord r in journal.ReplayAsync(0, default))
        {
            afterCheckpoint.Add(r);
        }
        Assert.Single(afterCheckpoint);
    }

    private static JournalRecord Rec(JournalRecordKind kind, string path, RemoteVersion version = default, string? detail = null)
        => new(0, kind, path, null, version, detail, DateTime.UtcNow.Ticks);

    private sealed class InMemoryMutableStore : IMutableBlobStore
    {
        private readonly Dictionary<string, (byte[] Data, RemoteVersion Version)> _objects = new(StringComparer.Ordinal);
        private int _nextVersion;

        public UploadCaps Caps { get; } = new(1, 1 << 20, 10_000, 4, Resumable: false, ServerSideCopy: false, ChunkAddressed: false);

        public byte[] Content(string path) => _objects[path].Data;

        public ValueTask<IUploadSession> BeginUploadAsync(string path, long size, Precondition precondition, CancellationToken cancellationToken)
            => ValueTask.FromResult<IUploadSession>(new Session(this, path, precondition));

        public ValueTask<IUploadSession> ResumeUploadAsync(string path, string resumeToken, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public ValueTask<RemoteVersion> RenameAsync(string fromPath, string toPath, Precondition precondition, CancellationToken cancellationToken)
        {
            Check(fromPath, precondition);
            var moved = _objects[fromPath];
            _objects.Remove(fromPath);
            _objects[toPath] = moved;
            return ValueTask.FromResult(moved.Version);
        }

        public ValueTask DeleteAsync(string path, Precondition precondition, CancellationToken cancellationToken)
        {
            Check(path, precondition);
            _objects.Remove(path);
            return ValueTask.CompletedTask;
        }

        private void Check(string path, Precondition precondition)
        {
            bool exists = _objects.TryGetValue(path, out var current);
            bool ok = precondition.Kind switch
            {
                PreconditionKind.None => true,
                PreconditionKind.MustNotExist => !exists,
                PreconditionKind.MustMatch => exists && current.Version == precondition.Expected,
                _ => false,
            };
            if (!ok)
            {
                throw new PreconditionFailedException(path, exists ? current.Version : RemoteVersion.None);
            }
        }

        private sealed class Session(InMemoryMutableStore owner, string path, Precondition precondition) : IUploadSession
        {
            private readonly SortedDictionary<int, byte[]> _parts = new();

            public string ResumeToken { get; } = Guid.NewGuid().ToString("N");

            public ValueTask PutPartAsync(int partNumber, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
            {
                ArgumentOutOfRangeException.ThrowIfLessThan(partNumber, 1);
                _parts[partNumber] = data.ToArray();
                return ValueTask.CompletedTask;
            }

            public ValueTask<RemoteVersion> CommitAsync(CancellationToken cancellationToken)
            {
                owner.Check(path, precondition);
                byte[] data = _parts.Values.SelectMany(p => p).ToArray();
                var version = new RemoteVersion($"v{++owner._nextVersion}", data.Length);
                owner._objects[path] = (data, version);
                return ValueTask.FromResult(version);
            }

            public ValueTask AbortAsync(CancellationToken cancellationToken)
            {
                _parts.Clear();
                return ValueTask.CompletedTask;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class InMemoryJournal : ISyncJournal
    {
        private readonly List<JournalRecord> _records = [];
        private long _nextLsn = 1;
        private long _checkpoint;

        public ValueTask<long> AppendAsync(JournalRecord record, CancellationToken cancellationToken)
        {
            long lsn = _nextLsn++;
            _records.Add(record with { Lsn = lsn });
            return ValueTask.FromResult(lsn);
        }

        public async IAsyncEnumerable<JournalRecord> ReplayAsync(long fromLsn, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (JournalRecord r in _records.ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (r.Lsn >= fromLsn && r.Lsn > _checkpoint)
                {
                    yield return r;
                }
            }
            await Task.CompletedTask;
        }

        public ValueTask CheckpointAsync(long lsn, CancellationToken cancellationToken)
        {
            _checkpoint = Math.Max(_checkpoint, lsn);
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
