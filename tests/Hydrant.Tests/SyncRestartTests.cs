using System.Diagnostics;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

/// <summary>
/// What a real <c>hydrant</c> process does with a folder that changed while it was not running: send what the user
/// did, and never take a folder it cannot see for one the user emptied. Needs HYDRANT_EXE and a server.
/// </summary>
public sealed class SyncRestartTests : IDisposable
{
    private static readonly string Exe = Environment.GetEnvironmentVariable("HYDRANT_EXE") ?? "hydrant";

    private readonly string _dir = Directory.CreateTempSubdirectory("hydrant-restart-").FullName;
    private readonly string _root;
    private readonly string _prefix = "restart-" + Guid.NewGuid().ToString("N") + "/";
    private string _output = "";

    public SyncRestartTests()
    {
        _root = Path.Combine(_dir, "files");
        Write("old.txt", "before");
        Write("unwanted.txt", "before");
        Write("sub/deep.txt", "before");
    }

    private const string All = "old.txt=before, sub/deep.txt=before, unwanted.txt=before";

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    [RealS3Fact]
    public async Task ChangesMadeWhileSyncWasStoppedAreSentWhenItStartsAgain()
    {
        await RunUntil(SyncArgs("--interval", "1"), All);
        Write("old.txt", "edited while stopped");
        Write("new.txt", "new");
        File.Delete(Local("unwanted.txt"));
        await RunUntil(SyncArgs("--interval", "1"), "new.txt=new, old.txt=edited while stopped, sub/deep.txt=before");
    }

    [RealS3Fact]
    public async Task OneFileDeletedWhileSyncWasStoppedDeletesOneObject()
    {
        await RunUntil(SyncArgs("--interval", "1"), All);
        File.Delete(Local("unwanted.txt"));
        await RunUntil(SyncArgs("--interval", "1"), "old.txt=before, sub/deep.txt=before");
    }

    [RealS3Fact]
    public async Task ASecondOnceRunSendsAnEditMadeInBetween()
    {
        await Once(0);
        Assert.Equal(All, await Remote());
        Write("old.txt", "edited in between");
        await Once(0);
        Assert.Equal("old.txt=edited in between, sub/deep.txt=before, unwanted.txt=before", await Remote());
    }

    // An unplugged drive, a folder that was moved, or a typing error in the path.
    [RealS3Fact]
    public async Task AMissingFolderIsAnErrorAndDeletesNothing()
    {
        await Once(0);
        Directory.Delete(_root, true);
        int exit = await Once(null);
        Assert.Equal((All, true), (await Remote(), exit != 0));
    }

    // The drive's mount point without the drive: the folder is there, with nothing in it.
    [RealS3Fact]
    public async Task AFolderThatIsSuddenlyEmptyIsAnErrorAndDeletesNothing()
    {
        await Once(0);
        Directory.Delete(_root, true);
        Directory.CreateDirectory(_root);
        int exit = await Once(null);
        Assert.Equal((All, true), (await Remote(), exit != 0));
    }

    [RealS3Fact]
    public async Task FilesInAFolderThatCannotBeReadStayOnTheRemote()
    {
        await Once(0);
        string sub = Path.GetDirectoryName(Local("sub/deep.txt"))!;
        await Run("icacls", [sub, "/deny", "*S-1-1-0:(OI)(CI)(RX)"]);
        try
        {
            Assert.ThrowsAny<UnauthorizedAccessException>(() => Directory.GetFiles(sub));
            await Once(null);
        }
        finally
        {
            await Run("icacls", [sub, "/remove:d", "*S-1-1-0"]);
        }
        Assert.Equal(All, await Remote());
    }

    [RealS3Fact]
    public async Task AMountSendsAnEditMadeWhileItWasStopped()
    {
        await Once(0);
        string mount = Path.Combine(_dir, "mount");
        string[] args = ["mount-s3", RealS3.Endpoint, RealS3.Bucket, mount, "--prefix", _prefix, "--region", "us-east-1",
            "--journal", Path.Combine(_dir, "mount-journal"), "--sync", "--sync-interval", "1", "--pipe", "hydrant-restart-mount", "--sync-pipe", "hydrant-restart-sync"];
        try
        {
            await RunUntil(args, "old.txt=edited on the mount, sub/deep.txt=before, unwanted.txt=before",
                ready: () => File.Exists(Path.Combine(_dir, "mount-journal", SyncStateStore.FileName)), // the first round is done
                whenReady: () => File.WriteAllText(Path.Combine(mount, "old.txt"), "edited on the mount"));
            File.WriteAllText(Path.Combine(mount, "old.txt"), "edited while stopped");
            await RunUntil(args, "old.txt=edited while stopped, sub/deep.txt=before, unwanted.txt=before");
        }
        finally
        {
            await Run(Exe, ["unmount", mount]);
        }
    }

    private string Local(string path) => Path.Combine(_root, path.Replace('/', Path.DirectorySeparatorChar));

    private void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Local(path))!);
        File.WriteAllText(Local(path), text);
    }

    private string[] SyncArgs(params string[] more)
        => ["sync", _root, RealS3.Endpoint, RealS3.Bucket, "--prefix", _prefix, "--journal", Path.Combine(_dir, "journal"), "--pipe", "hydrant-restart-test", .. more];

    private async Task<int> Once(int? expectedExit, params string[] more)
    {
        int exit = await Run(Exe, SyncArgs(["--once", .. more]));
        Assert.True(expectedExit is null || exit == expectedExit, $"exit {exit}\n{_output}");
        return exit;
    }

    private async Task<int> Run(string exe, string[] args)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, args) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        Task<string> o = p.StandardOutput.ReadToEndAsync(), e = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
        _output = await o + await e;
        return p.ExitCode;
    }

    // Runs hydrant until the bucket holds what it should, then a little longer, and kills it.
    private async Task RunUntil(string[] args, string want, Func<bool>? ready = null, Action? whenReady = null)
    {
        using var p = new Process { StartInfo = new ProcessStartInfo(Exe, args) { RedirectStandardOutput = true, RedirectStandardError = true } };
        var said = new List<string>();
        void Hear(object _, DataReceivedEventArgs e) { lock (said) said.Add(e.Data ?? ""); }
        string Said() { lock (said) return string.Join("\n", said); }
        p.OutputDataReceived += Hear;
        p.ErrorDataReceived += Hear;
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        string got = "";
        try
        {
            var sw = Stopwatch.StartNew();
            if (whenReady is not null)
            {
                while (!Said().Contains("Hydrant connected", StringComparison.Ordinal) || ready?.Invoke() == false)
                {
                    Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20) && !p.HasExited, "No mount:\n" + Said());
                    await Task.Delay(100);
                }
                whenReady();
            }
            while ((got = await Remote()) != want && sw.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(200);
            await Task.Delay(1500); // let the round finish and checkpoint
            got = await Remote();
        }
        finally
        {
            if (!p.HasExited) p.Kill();
            await p.WaitForExitAsync();
        }
        Assert.True(got == want, $"Want: {want}\nGot:  {got}\n{Said()}");
    }

    private async Task<string> Remote()
    {
        using S3MutableStore s3 = RealS3.Open(_prefix);
        var all = new List<string>();
        foreach (RemoteObject o in await s3.ListAsync(default))
        {
            if (o.Path.StartsWith(".hydrant-", StringComparison.Ordinal)) continue;
            var ms = new MemoryStream();
            try { await s3.DownloadAsync(o.Path, o.Version, ms, default); }
            catch (Exception ex) when (ex is PreconditionFailedException or CloudStoreException) { continue; } // changed since the listing
            all.Add($"{o.Path}={System.Text.Encoding.UTF8.GetString(ms.ToArray())}");
        }
        return string.Join(", ", all.Order(StringComparer.Ordinal));
    }
}
