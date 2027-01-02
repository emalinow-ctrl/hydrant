using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Hydrant.Core;
using Xunit;
using Xunit.Abstractions;

namespace Hydrant.Tests;

/// <summary>
/// The same users as <see cref="SyncRandomTests"/>, but the devices are real <c>hydrant sync</c> processes that run
/// at the same time against a real server, lose connections, and are killed. Needs HYDRANT_EXE as well as the server.
/// </summary>
/// <remarks>The seed fixes what users do and when processes die, not how two processes interleave, so a failure may need several runs to repeat.</remarks>
public sealed class SyncProcessTests(ITestOutputHelper output)
{
    private static readonly string Exe = Environment.GetEnvironmentVariable("HYDRANT_EXE") ?? "hydrant";

    [RealS3Fact]
    public async Task NoVersionIsLostWhenProcessesDieAndConnectionsDrop()
    {
        int first = int.TryParse(Environment.GetEnvironmentVariable("HYDRANT_SYNC_SEED"), out int s) ? s : 1;
        int count = int.TryParse(Environment.GetEnvironmentVariable("HYDRANT_SYNC_PROCESS_SEEDS"), out int n) ? n : 10;
        var failures = new List<string>();
        int versions = 0, runs = 0, kills = 0, drops = 0;
        for (int seed = first; seed < first + count; seed++)
        {
            var rng = new Random(seed);
            var model = new SyncModel(rng) { BigFiles = 0.1 };
            string dir = Directory.CreateTempSubdirectory("hydrant-proc-").FullName;
            string prefix = "proc-" + Guid.NewGuid().ToString("N") + "/";
            using var flaky = new FlakyProxy(new Uri(RealS3.Endpoint), seed);
            string[] names = ["A", "B"];
            foreach (string d in names) Directory.CreateDirectory(Path.Combine(dir, d));

            async Task<string> Sync(string device, string endpoint, int killAfterMs)
            {
                using var p = Process.Start(new ProcessStartInfo(Exe,
                    ["sync", Path.Combine(dir, device), endpoint, RealS3.Bucket, "--prefix", prefix, "--journal", Path.Combine(dir, device + "-journal"),
                     "--once", "--allow-empty", "--device", device])
                { RedirectStandardOutput = true, RedirectStandardError = true })!;
                runs++;
                Task<string> text = p.StandardOutput.ReadToEndAsync(), err = p.StandardError.ReadToEndAsync();
                if (killAfterMs > 0 && !p.WaitForExit(killAfterMs))
                {
                    p.Kill();
                    kills++;
                }
                try
                {
                    await p.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
                }
                catch (TimeoutException)
                {
                    // Say what the stuck process was waiting on before it goes, so a hang can be told apart from a slow run.
                    string sockets = Sockets(p.Id);
                    p.Kill();
                    await p.WaitForExitAsync();
                    throw new TimeoutException(
                        $"seed {seed}: {device} via {(endpoint == flaky.Url ? "the flaky proxy" : "the server")} did not exit in 2 minutes.\n" +
                        $"Its connections:\n{sockets}\nIts output:\n{await text}{await err}\nSteps so far:\n{string.Join("\n", model.Trace)}");
                }
                return $"{device} (exit {p.ExitCode})\n{await text}{await err}";
            }

            for (int step = 0; step < 12; step++)
            {
                for (int i = rng.Next(1, 5); i > 0; i--)
                {
                    string d = names[rng.Next(2)];
                    model.Act(d, Path.Combine(dir, d));
                }
                var running = new List<Task<string>>();
                foreach (string d in names.Where(_ => rng.Next(4) != 0))
                {
                    string endpoint = rng.Next(3) == 0 ? flaky.Url : RealS3.Endpoint;
                    int kill = rng.Next(3) == 0 ? rng.Next(20, 400) : 0;
                    running.Add(Task.Run(() => Sync(d, endpoint, kill)));
                }
                model.Trace.AddRange(await Task.WhenAll(running));
            }

            model.Trace.Add("-- settle");
            using S3MutableStore s3 = RealS3.Open(prefix);
            SortedDictionary<string, int> a = [], b = [], r = [];
            bool same = false;
            for (int i = 0; i < 6 && !same; i++)
            {
                foreach (string d in names) model.Trace.Add(await Sync(d, RealS3.Endpoint, 0));
                a = SyncModel.Tree(Path.Combine(dir, "A"));
                b = SyncModel.Tree(Path.Combine(dir, "B"));
                r = await Remote(s3);
                same = a.SequenceEqual(r) && b.SequenceEqual(r);
            }
            string trees = $"A has [{SyncModel.Show(a)}], B has [{SyncModel.Show(b)}], S3 has [{SyncModel.Show(r)}]";
            List<string> lost = model.Lost(a.Values.Concat(b.Values).Concat(r.Values));
            string[] stray = [.. Directory.EnumerateFiles(dir, ".hydrant-*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(dir, f))];
            if (lost.Count > 0) failures.Add($"seed {seed}: {string.Join(", ", lost)} is gone; {trees}");
            else if (!same) failures.Add($"seed {seed}: did not converge; {trees}");
            if (stray.Length > 0) failures.Add($"seed {seed}: left behind {string.Join(", ", stray)}");
            if (failures.Count > 0 && failures[^1].StartsWith($"seed {seed}:", StringComparison.Ordinal) && failures.Count <= 3)
            {
                output.WriteLine($"Steps of seed {seed}:\n{string.Join("\n", model.Trace)}\n{trees}");
            }
            versions += model.Versions;
            drops += flaky.Dropped;
            Directory.Delete(dir, true);
        }
        output.WriteLine($"{count} seeds, {versions} versions, {runs} sync processes, {kills} killed, {drops} connections dropped, {failures.Count} failures");
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>The TCP connections a process holds, as netstat lists them.</summary>
    private static string Sockets(int pid)
    {
        try
        {
            using var netstat = Process.Start(new ProcessStartInfo("netstat", "-ano -p tcp") { RedirectStandardOutput = true })!;
            string all = netstat.StandardOutput.ReadToEnd();
            netstat.WaitForExit();
            string id = pid.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return string.Join("\n", all.Split('\n').Where(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [.., var last] && last.Trim() == id));
        }
        catch (Exception ex)
        {
            return "netstat failed: " + ex.Message;
        }
    }

    private static async Task<SortedDictionary<string, int>> Remote(S3MutableStore s3)
    {
        var tree = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (RemoteObject o in await s3.ListAsync(default))
        {
            if (Path.GetFileName(o.Path).StartsWith(".hydrant-", StringComparison.Ordinal)) continue;
            var ms = new MemoryStream();
            await s3.DownloadAsync(o.Path, o.Version, ms, default);
            tree[o.Path] = SyncModel.VersionOf(ms.ToArray());
        }
        return tree;
    }

    /// <summary>Forwards TCP connections to the server and cuts one in four after a random number of bytes.</summary>
    private sealed class FlakyProxy : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Uri _target;
        private readonly Random _rng;
        public int Dropped;

        public FlakyProxy(Uri target, int seed)
        {
            _target = target;
            _rng = new Random(seed);
            _listener.Start();
            _ = AcceptAsync();
        }

        public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    TcpClient client = await _listener.AcceptTcpClientAsync();
                    int budget = _rng.Next(4) == 0 ? _rng.Next(1, _rng.Next(2) == 0 ? 3000 : 3_000_000) : int.MaxValue;
                    _ = ForwardAsync(client, budget);
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
            }
        }

        private async Task ForwardAsync(TcpClient client, int budget)
        {
            using (client)
            using (var server = new TcpClient())
            {
                try
                {
                    await server.ConnectAsync(_target.Host, _target.Port);
                    async Task Pump(NetworkStream from, NetworkStream to)
                    {
                        var buf = new byte[16384];
                        int n;
                        while ((n = await from.ReadAsync(buf)) > 0)
                        {
                            if (Interlocked.Add(ref budget, -n) <= 0)
                            {
                                Interlocked.Increment(ref Dropped);
                                return;
                            }
                            await to.WriteAsync(buf.AsMemory(0, n));
                        }
                    }
                    await Task.WhenAny(Pump(client.GetStream(), server.GetStream()), Pump(server.GetStream(), client.GetStream()));
                }
                catch (Exception ex) when (ex is IOException or SocketException)
                {
                }
            }
        }

        public void Dispose() => _listener.Stop();
    }
}
