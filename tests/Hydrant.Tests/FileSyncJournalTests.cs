using System.Text;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class FileSyncJournalTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hydrant-journal-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string LogPath => Path.Combine(_dir, FileSyncJournal.LogFileName);

    private static JournalRecord Rec(int i, JournalRecordKind kind = JournalRecordKind.Write) => new(
        0,
        kind,
        $"dir/file-{i}.bin",
        i % 3 == 0 ? $"dir/renamed-{i}.bin" : null,
        i % 2 == 0 ? new RemoteVersion($"\"etag-{i}\"", i * 10L) : RemoteVersion.None,
        i % 5 == 0 ? $"token-{i}-ünïcødé" : null,
        638_000_000_000_000_000L + i);

    private async Task<List<JournalRecord>> ReplayAll(FileSyncJournal j, long from = 0)
    {
        var list = new List<JournalRecord>();
        await foreach (JournalRecord r in j.ReplayAsync(from, default))
        {
            list.Add(r);
        }
        return list;
    }

    [Fact]
    public void Crc32C_MatchesKnownVectorAndSoftwarePath()
    {
        // RFC 3720 test vector: CRC-32C of "123456789".
        Assert.Equal(0xE3069283u, Crc32C.Compute("123456789"u8));
        byte[] data = new byte[1000];
        new Random(5).NextBytes(data);
        for (int len = 0; len < data.Length; len += 37)
        {
            Assert.Equal(Crc32C.ComputeSoftware(data.AsSpan(0, len)), Crc32C.Compute(data.AsSpan(0, len)));
        }
    }

    [Fact]
    public async Task AppendsAreAssignedIncreasingLsnsAndSurviveReopen()
    {
        await using (FileSyncJournal j = FileSyncJournal.Open(_dir))
        {
            for (int i = 1; i <= 50; i++)
            {
                Assert.Equal(i, await j.AppendAsync(Rec(i), default));
            }
        }

        await using FileSyncJournal again = FileSyncJournal.Open(_dir);
        Assert.Equal(0, again.RecoveredTornBytes);
        Assert.Equal(51, again.NextLsn);
        List<JournalRecord> all = await ReplayAll(again);
        Assert.Equal(50, all.Count);
        for (int i = 1; i <= 50; i++)
        {
            Assert.Equal(Rec(i) with { Lsn = i }, all[i - 1]);
        }
        Assert.Equal(51, await again.AppendAsync(Rec(51), default));
    }

    [Fact]
    public async Task ConcurrentAppendsAllLandOnceInLsnOrder()
    {
        await using (FileSyncJournal j = FileSyncJournal.Open(_dir))
        {
            Task<long>[] tasks = Enumerable.Range(1, 400)
                .Select(i => Task.Run(async () => await j.AppendAsync(Rec(i), default)))
                .ToArray();
            long[] lsns = await Task.WhenAll(tasks);
            Assert.Equal(Enumerable.Range(1, 400).Select(i => (long)i), lsns.Order());
        }

        await using FileSyncJournal again = FileSyncJournal.Open(_dir);
        List<JournalRecord> all = await ReplayAll(again);
        Assert.Equal(400, all.Count);
        Assert.Equal(400, all.Select(r => r.Path).Distinct().Count());
        Assert.True(all.Zip(all.Skip(1)).All(p => p.First.Lsn < p.Second.Lsn));
    }

    [Fact]
    public async Task TornTailAtEveryByteIsCutOffAndAppendsContinue()
    {
        await using (FileSyncJournal j = FileSyncJournal.Open(_dir))
        {
            for (int i = 1; i <= 3; i++)
            {
                await j.AppendAsync(Rec(i), default);
            }
        }
        long withThree = new FileInfo(LogPath).Length;

        await using (FileSyncJournal j = FileSyncJournal.Open(_dir))
        {
            await j.AppendAsync(Rec(4), default);
        }
        byte[] full = File.ReadAllBytes(LogPath);

        // A crash can stop the fourth record's write after any byte.
        for (long cut = withThree + 1; cut < full.Length; cut++)
        {
            File.WriteAllBytes(LogPath, full.AsSpan(0, (int)cut).ToArray());
            await using FileSyncJournal j = FileSyncJournal.Open(_dir);
            Assert.Equal(cut - withThree, j.RecoveredTornBytes);
            Assert.Equal(4, j.NextLsn);
            Assert.Equal(3, (await ReplayAll(j)).Count);
            Assert.Equal(4, await j.AppendAsync(Rec(40), default));
            Assert.Equal("dir/file-40.bin", (await ReplayAll(j))[^1].Path);
        }
    }

    [Fact]
    public async Task CorruptRecordStopsReplayThere()
    {
        await using (FileSyncJournal j = FileSyncJournal.Open(_dir))
        {
            for (int i = 1; i <= 5; i++)
            {
                await j.AppendAsync(Rec(i), default);
            }
        }
        byte[] bytes = File.ReadAllBytes(LogPath);
        int at = bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes("file-3.bin"));
        Assert.True(at > 0);
        bytes[at] ^= 0x20;
        File.WriteAllBytes(LogPath, bytes);

        await using FileSyncJournal again = FileSyncJournal.Open(_dir);
        Assert.Equal(new long[] { 1, 2 }, (await ReplayAll(again)).Select(r => r.Lsn).ToArray());
        Assert.True(again.RecoveredTornBytes > 0);
    }

    [Fact]
    public async Task CheckpointLimitsReplayAndSurvivesReopen()
    {
        await using (FileSyncJournal j = FileSyncJournal.Open(_dir))
        {
            for (int i = 1; i <= 10; i++)
            {
                await j.AppendAsync(Rec(i), default);
            }
            await j.CheckpointAsync(6, default);
            await j.CheckpointAsync(3, default); // never moves backwards
            Assert.Equal(6, j.CheckpointLsn);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await j.CheckpointAsync(11, default));
            Assert.Equal(new long[] { 7, 8, 9, 10 }, (await ReplayAll(j)).Select(r => r.Lsn).ToArray());
            Assert.Equal(new long[] { 9, 10 }, (await ReplayAll(j, from: 9)).Select(r => r.Lsn).ToArray());
        }

        await using FileSyncJournal again = FileSyncJournal.Open(_dir);
        Assert.Equal(6, again.CheckpointLsn);
        Assert.Equal(4, (await ReplayAll(again)).Count);
    }

    [Fact]
    public async Task DamagedCheckpointFallsBackToFullReplay()
    {
        await using (FileSyncJournal j = FileSyncJournal.Open(_dir))
        {
            for (int i = 1; i <= 4; i++)
            {
                await j.AppendAsync(Rec(i), default);
            }
            await j.CheckpointAsync(3, default);
        }
        string cp = Path.Combine(_dir, FileSyncJournal.CheckpointFileName);
        byte[] b = File.ReadAllBytes(cp);
        b[0] ^= 0xFF;
        File.WriteAllBytes(cp, b);

        await using FileSyncJournal again = FileSyncJournal.Open(_dir);
        Assert.Equal(0, again.CheckpointLsn);
        Assert.Equal(4, (await ReplayAll(again)).Count);
    }

    [Fact]
    public void RejectsAFileThatIsNotAJournal()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(LogPath, "not a journal at all");
        Assert.Throws<InvalidDataException>(() => FileSyncJournal.Open(_dir));
    }
}

public sealed class FileSyncJournalAccessTests
{
    [Fact]
    public async Task NewJournalFolderIsPrivateToTheUser()
    {
        string dir = Path.Combine(Path.GetTempPath(), "hydrant-journal-acl-" + Guid.NewGuid().ToString("N"), "nested");
        try
        {
            await using (FileSyncJournal.Open(dir))
            {
            }
            Assert.True(Directory.Exists(dir));
            if (OperatingSystem.IsWindows())
            {
                AssertWindowsFolderIsPrivate(dir);
            }
            else
            {
                UnixFileMode mode = File.GetUnixFileMode(dir);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, mode);
            }
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(dir)!, recursive: true); } catch { }
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void AssertWindowsFolderIsPrivate(string dir)
    {
        var security = new DirectoryInfo(dir).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);
        var rules = new HashSet<string>();
        foreach (System.Security.AccessControl.FileSystemAccessRule rule in
            security.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)))
        {
            rules.Add(rule.IdentityReference.Value);
        }
        using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
        Assert.Contains(me.User!.Value, rules);
        Assert.Contains("S-1-5-18", rules);
        Assert.Equal(2, rules.Count);
    }
}
