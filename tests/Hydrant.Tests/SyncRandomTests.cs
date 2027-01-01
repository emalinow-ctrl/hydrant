using System.Net;
using Hydrant.Core;
using Xunit;
using Xunit.Abstractions;

namespace Hydrant.Tests;

/// <summary>
/// Two devices sync one S3 prefix while their users edit, rename and delete the same few files. Requests fail before
/// or after the server acts on them, edits land and the other device syncs in the middle of a round, and the
/// sync process dies between any two requests or journal writes.
/// </summary>
/// <remarks>
/// Everything runs in one thread order decided by the seed, so a seed replays exactly. HYDRANT_SYNC_SEED=n runs one
/// seed and prints its steps; HYDRANT_SYNC_FIRST and HYDRANT_SYNC_SEEDS pick another range.
/// </remarks>
public sealed class SyncRandomTests(ITestOutputHelper output)
{
    [Fact]
    public async Task NoVersionIsLostAndBothDevicesEndUpTheSame()
    {
        int only = Env("HYDRANT_SYNC_SEED", 0);
        int first = only > 0 ? only : Env("HYDRANT_SYNC_FIRST", 1);
        int count = only > 0 ? 1 : Env("HYDRANT_SYNC_SEEDS", 25);
        var lost = new SortedDictionary<int, string>();
        var apart = new SortedDictionary<int, string>();
        var traces = new SortedDictionary<int, string>();
        int versions = 0, kills = 0, errors = 0, conflicts = 0, twice = 0;
        // Seeds share nothing, so they can run side by side without changing what any of them does.
        var side = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 4) };
        await Parallel.ForEachAsync(Enumerable.Range(first, count), side, async (seed, _) =>
        {
            using var w = new World(seed);
            await w.RunAsync();
            lock (lost)
            {
                versions += w.Model.Versions;
                kills += w.Kills;
                errors += w.Errors;
                conflicts += w.Conflicts;
                twice += w.Twice;
                if (w.Lost is not null) lost[seed] = $"seed {seed}: {w.Lost}";
                if (w.Apart is not null) apart[seed] = $"seed {seed}: {w.Apart}";
                if (only > 0 || w.Lost is not null || w.Apart is not null)
                {
                    traces[seed] = $"Steps of seed {seed}:\n{string.Join("\n", w.Model.Trace)}";
                }
            }
        });
        output.WriteLine($"{versions} versions, {kills} kills, {errors} failed requests, {conflicts} conflicts");
        output.WriteLine($"{twice} versions ended up under two names, the file and a conflict copy with the same content");
        output.WriteLine($"{lost.Count} seeds lost a version, {apart.Count} did not converge");
        output.WriteLine(traces.Values.FirstOrDefault() ?? "");
        Assert.True(lost.Count + apart.Count == 0,
            $"Lost versions in {lost.Count} seeds, no convergence in {apart.Count}. Replay one with HYDRANT_SYNC_SEED.\n" +
            string.Join("\n", lost.Values.Concat(apart.Values).Take(20)));
    }

    private static int Env(string name, int fallback) => int.TryParse(Environment.GetEnvironmentVariable(name), out int n) ? n : fallback;

    private sealed class World : IDisposable
    {
        private readonly string _dir = Directory.CreateTempSubdirectory("hydrant-rand-").FullName;
        private readonly FakeS3Handler _s3 = new("bucket");
        private readonly Random _rng;
        private readonly Device _a, _b;

        public readonly SyncModel Model;
        public int Kills, Errors, Conflicts, Twice;
        public string? Lost, Apart;

        public World(int seed)
        {
            _rng = new Random(seed);
            Model = new SyncModel(_rng);
            _a = new Device(this, "A");
            _b = new Device(this, "B");
        }

        public async Task RunAsync()
        {
            for (int step = 0; step < 25; step++)
            {
                Device d = _rng.Next(2) == 0 ? _a : _b;
                if (_rng.Next(100) < 55)
                {
                    d.UserActs();
                    continue;
                }
                d.KillAt = _rng.Next(4) == 0 ? _rng.Next(1, 25) : 0;
                d.EditAt = _rng.Next(4) == 0 ? _rng.Next(1, 15) : 0;
                d.OtherAt = _rng.Next(4) == 0 ? _rng.Next(1, 15) : 0;
                d.ErrorRate = _rng.Next(3) == 0 ? 0.15 : 0;
                await d.RoundAsync(pull: _rng.Next(5) != 0);
            }

            // Quiet rounds until neither side has anything left to do.
            Model.Trace.Add("-- settle");
            bool busy = true;
            for (int i = 0; i < 10 && busy; i++)
            {
                busy = await _a.RoundAsync(pull: true) | await _b.RoundAsync(pull: true);
            }

            var a = SyncModel.Tree(_a.Root);
            var b = SyncModel.Tree(_b.Root);
            var s = new SortedDictionary<string, int>(_s3.Keys.ToDictionary(k => k, k => SyncModel.VersionOf(_s3.Get(k)!)), StringComparer.Ordinal);
            Twice = s.Count - s.Values.Distinct().Count();
            List<string> lost = Model.Lost(a.Values.Concat(b.Values).Concat(s.Values));
            string trees = $"A has [{SyncModel.Show(a)}], B has [{SyncModel.Show(b)}], S3 has [{SyncModel.Show(s)}]";
            Lost = lost.Count == 0 ? null : $"{string.Join(", ", lost)} is gone; {trees}";
            Apart = !busy && a.SequenceEqual(s) && b.SequenceEqual(s) ? null : (busy ? "still busy; " : "") + trees;
            Model.Trace.Add(trees);
        }

        public void Dispose()
        {
            _a.Stop();
            _b.Stop();
            try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private sealed class Device
        {
            private readonly World _w;
            private readonly string _name, _journalDir;
            private FileSyncJournal? _journal;
            private SyncEngine? _engine;
            private Dictionary<string, (long, long)> _seen = [];
            private TaskCompletionSource _died = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _point;
            private bool _inRound;

            public string Root { get; private set; }
            public int KillAt, EditAt, OtherAt;
            public double ErrorRate;

            public Device(World w, string name)
            {
                _w = w;
                _name = name;
                Root = Path.Combine(w._dir, name);
                _journalDir = Path.Combine(w._dir, name + "-journal");
                Directory.CreateDirectory(Root);
            }

            private Device Other => this == _w._a ? _w._b : _w._a;

            // Like `hydrant sync --allow-empty`: these users do delete everything now and then.
            private async Task StartAsync()
            {
                _died = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _journal = FileSyncJournal.Open(_journalDir);
                await _journal.AppendAsync(new JournalRecord(0, JournalRecordKind.RescanNeeded, "", null, RemoteVersion.None, "start", 0), default);
                _seen = Scan();
                var store = S3MutableStore.Create(new Uri("https://s3.example.invalid/"), "bucket", "", "us-east-1", "AKID", "secret", innerHandler: new Wire(this, _died));
                _engine = new SyncEngine(new Log(this, _died, _journal), store, store, SyncStateStore.Open(_journalDir), Root,
                    new UploadPipelineOptions { DeviceName = _name, UtcNow = _w.Model.Now, MaxParallelFiles = 1, MaxParallelParts = 1, AllowEmptyFolder = true });
                _engine.Progress += e =>
                {
                    if (e.Kind == SyncEventKind.Conflict) _w.Conflicts++;
                    _w.Model.Trace.Add($"    {_name} {e.Kind} {e.Path}{(e.OtherPath is null ? "" : " -> " + e.OtherPath)} {e.Detail}");
                };
            }

            public void Stop()
            {
                _journal?.DisposeAsync().AsTask().GetAwaiter().GetResult();
                _journal = null;
                _engine = null;
            }

            public void UserActs()
            {
                _w.Model.Act(_name, Root);
                Watch();
            }

            /// <summary>Returns true when the round changed something, failed or was killed.</summary>
            public async Task<bool> RoundAsync(bool pull)
            {
                if (_engine is null) await StartAsync();
                _w.Model.Trace.Add($"{_name} syncs{(pull ? "" : " (push only)")}");
                _point = 0;
                _inRound = true;
                Task<SyncRunResult> round = pull ? _engine!.RunOnceAsync(default) : _engine!.PushOnceAsync(default);
                await Task.WhenAny(round, _died.Task);
                _inRound = false;
                (KillAt, EditAt, OtherAt, ErrorRate) = (0, 0, 0, 0);
                if (_died.Task.IsCompleted)
                {
                    // The round is stuck for good at the point of death: none of its catch or finally blocks ever run.
                    _w.Kills++;
                    _w.Model.Trace.Add($"{_name} is killed at point {_point}");
                    Stop();
                    LeaveOpenFilesBehind();
                    return true;
                }
                Watch();
                try
                {
                    SyncRunResult r = await round;
                    foreach (string e in r.Pull.Errors.Concat(r.Push.Errors)) _w.Model.Trace.Add("    " + e);
                    return r.Pull.Pulled + r.Pull.DeletedLocal + r.Pull.Recreated + r.Pull.Conflicts + r.Pull.Failed +
                        r.Push.Uploaded + r.Push.Deleted + r.Push.Renamed + r.Push.Conflicts + r.Push.Failed > 0;
                }
                catch (Exception ex) when (ex is HttpRequestException or CloudStoreException)
                {
                    _w.Model.Trace.Add($"    {_name} round failed: {ex.Message}");
                    return true;
                }
            }

            // Windows closes a dead process's files, but the stuck round still holds its own. So carry on in a copy of the
            // folder. Only partial downloads are left out: they are locked, and SyncProcessTests covers them.
            private void LeaveOpenFilesBehind()
            {
                string copy = Path.Combine(_w._dir, $"{_name}{_w.Kills}");
                Directory.CreateDirectory(copy);
                foreach (string d in Directory.EnumerateDirectories(Root, "*", SearchOption.AllDirectories))
                {
                    Directory.CreateDirectory(Path.Combine(copy, Path.GetRelativePath(Root, d)));
                }
                foreach (string f in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".partial", StringComparison.Ordinal)))
                {
                    string to = Path.Combine(copy, Path.GetRelativePath(Root, f));
                    File.Copy(f, to);
                    File.SetLastWriteTimeUtc(to, File.GetLastWriteTimeUtc(f));
                }
                Root = copy;
            }

            /// <summary>Called before and after every request and journal write.</summary>
            private async Task PointAsync(TaskCompletionSource life)
            {
                Watch();
                _point++;
                if (life.Task.IsCompleted || _point == KillAt)
                {
                    life.TrySetResult();
                    await new TaskCompletionSource().Task;
                }
                if (_point == EditAt)
                {
                    UserActs();
                }
                if (_point == OtherAt && !Other._inRound)
                {
                    await Other.RoundAsync(pull: true);
                }
            }

            private Dictionary<string, (long, long)> Scan()
                => new DirectoryInfo(Root).EnumerateFiles("*", SearchOption.AllDirectories)
                    .ToDictionary(f => Path.GetRelativePath(Root, f.FullName).Replace('\\', '/'), f => (f.Length, f.LastWriteTimeUtc.Ticks));

            // What the folder watcher records, for the user's changes and for sync's own.
            private void Watch()
            {
                if (_journal is null) return;
                Dictionary<string, (long, long)> now = Scan();
                var gone = _seen.Where(kv => !now.ContainsKey(kv.Key)).ToList();
                foreach ((string path, (long, long) id) in now)
                {
                    if (_seen.TryGetValue(path, out (long, long) before))
                    {
                        if (before != id) Record(JournalRecordKind.Write, path, null);
                        continue;
                    }
                    int from = gone.FindIndex(g => g.Value == id);
                    if (from >= 0)
                    {
                        Record(JournalRecordKind.Rename, gone[from].Key, path);
                        gone.RemoveAt(from);
                    }
                    else
                    {
                        Record(JournalRecordKind.Write, path, null);
                    }
                }
                foreach (var g in gone) Record(JournalRecordKind.Delete, g.Key, null);
                _seen = now;
            }

            private void Record(JournalRecordKind kind, string path, string? other)
                => _journal!.AppendAsync(new JournalRecord(0, kind, path, other, RemoteVersion.None, "watch", 0), default).AsTask().GetAwaiter().GetResult();

            private sealed class Wire(Device d, TaskCompletionSource life) : DelegatingHandler(d._w._s3)
            {
                protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                {
                    await d.PointAsync(life);
                    double luck = d._w._rng.NextDouble();
                    if (luck < d.ErrorRate) d._w.Errors++;
                    if (luck < d.ErrorRate / 3) throw new HttpRequestException("connection refused");
                    if (luck < d.ErrorRate * 2 / 3) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("") };
                    HttpResponseMessage r = await base.SendAsync(request, cancellationToken);
                    if (luck < d.ErrorRate) throw new HttpRequestException("connection reset before the response arrived");
                    await d.PointAsync(life);
                    // As on AWS: If-Match on an object that is gone is a 404, not a 412.
                    return r.StatusCode == HttpStatusCode.PreconditionFailed && request.Headers.Contains("If-Match") && request.Method != HttpMethod.Delete &&
                        d._w._s3.Get(Uri.UnescapeDataString(request.RequestUri!.AbsolutePath)["/bucket/".Length..]) is null
                        ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") }
                        : r;
                }
            }

            private sealed class Log(Device d, TaskCompletionSource life, FileSyncJournal inner) : ISyncJournal
            {
                public async ValueTask<long> AppendAsync(JournalRecord record, CancellationToken cancellationToken)
                {
                    await d.PointAsync(life);
                    long lsn = await inner.AppendAsync(record, cancellationToken);
                    await d.PointAsync(life);
                    return lsn;
                }

                public IAsyncEnumerable<JournalRecord> ReplayAsync(long fromLsn, CancellationToken cancellationToken) => inner.ReplayAsync(fromLsn, cancellationToken);

                public async ValueTask CheckpointAsync(long lsn, CancellationToken cancellationToken)
                {
                    await d.PointAsync(life);
                    await inner.CheckpointAsync(lsn, cancellationToken);
                    await d.PointAsync(life);
                }

                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
        }
    }
}
