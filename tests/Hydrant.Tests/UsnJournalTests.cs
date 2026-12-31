using System.Buffers.Binary;
using System.Text;
using Hydrant.Core;
using Xunit;
using Xunit.Abstractions;

namespace Hydrant.Tests;

public sealed class UsnJournalTests
{
    internal static byte[] V2(long usn, ulong file, ulong parent, uint reason, string name, uint attrs = 0x20)
    {
        byte[] nameBytes = Encoding.Unicode.GetBytes(name);
        int len = (60 + nameBytes.Length + 7) & ~7;
        byte[] b = new byte[len];
        Span<byte> s = b;
        BinaryPrimitives.WriteUInt32LittleEndian(s, (uint)len);
        BinaryPrimitives.WriteUInt16LittleEndian(s[4..], 2);
        BinaryPrimitives.WriteUInt64LittleEndian(s[8..], file);
        BinaryPrimitives.WriteUInt64LittleEndian(s[16..], parent);
        BinaryPrimitives.WriteInt64LittleEndian(s[24..], usn);
        BinaryPrimitives.WriteInt64LittleEndian(s[32..], new DateTime(2026, 12, 30, 0, 0, 0, DateTimeKind.Utc).ToFileTimeUtc());
        BinaryPrimitives.WriteUInt32LittleEndian(s[40..], reason);
        BinaryPrimitives.WriteUInt32LittleEndian(s[52..], attrs);
        BinaryPrimitives.WriteUInt16LittleEndian(s[56..], (ushort)nameBytes.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(s[58..], 60);
        nameBytes.CopyTo(s[60..]);
        return b;
    }

    internal static byte[] V3(long usn, UInt128 file, UInt128 parent, uint reason, string name)
    {
        byte[] nameBytes = Encoding.Unicode.GetBytes(name);
        int len = (76 + nameBytes.Length + 7) & ~7;
        byte[] b = new byte[len];
        Span<byte> s = b;
        BinaryPrimitives.WriteUInt32LittleEndian(s, (uint)len);
        BinaryPrimitives.WriteUInt16LittleEndian(s[4..], 3);
        BinaryPrimitives.WriteUInt128LittleEndian(s[8..], file);
        BinaryPrimitives.WriteUInt128LittleEndian(s[24..], parent);
        BinaryPrimitives.WriteInt64LittleEndian(s[40..], usn);
        BinaryPrimitives.WriteUInt32LittleEndian(s[56..], reason);
        BinaryPrimitives.WriteUInt32LittleEndian(s[68..], 0x20);
        BinaryPrimitives.WriteUInt16LittleEndian(s[72..], (ushort)nameBytes.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(s[74..], 76);
        nameBytes.CopyTo(s[76..]);
        return b;
    }

    internal static byte[] Buffer(long next, params byte[][] records)
    {
        var ms = new MemoryStream();
        byte[] head = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(head, next);
        ms.Write(head);
        foreach (byte[] r in records)
        {
            ms.Write(r);
        }
        return ms.ToArray();
    }

    [Fact]
    public void Parser_ReadsVersion2And3Records()
    {
        UInt128 big = (UInt128.One << 100) + 7;
        byte[] buf = Buffer(999,
            V2(10, 5, 1, UsnReason.DataExtend | UsnReason.Close, "a.txt"),
            V3(11, big, 1, UsnReason.FileDelete | UsnReason.Close, "ünï.bin"));
        var list = new List<UsnRecord>();
        Assert.Equal(999, UsnRecordParser.Parse(buf, list));
        Assert.Equal(2, list.Count);
        Assert.Equal("a.txt", list[0].FileName);
        Assert.Equal((UInt128)5, list[0].FileId);
        Assert.Equal(10, list[0].Usn);
        Assert.Equal(new DateTime(2026, 12, 30, 0, 0, 0, DateTimeKind.Utc).Ticks, list[0].TimestampUtcTicks);
        Assert.Equal(big, list[1].FileId);
        Assert.Equal("ünï.bin", list[1].FileName);
    }

    [Fact]
    public void Parser_StopsAtARecordThatDoesNotFit()
    {
        byte[] good = V2(1, 2, 3, UsnReason.Close, "ok");
        byte[] bad = V2(2, 2, 3, UsnReason.Close, "bad");
        BinaryPrimitives.WriteUInt16LittleEndian(bad.AsSpan(56), 2000); // name runs past the record
        var list = new List<UsnRecord>();
        UsnRecordParser.Parse(Buffer(5, good, bad, V2(3, 2, 3, UsnReason.Close, "after")), list);
        Assert.Single(list);

        list.Clear();
        byte[] huge = V2(4, 2, 3, UsnReason.Close, "x");
        BinaryPrimitives.WriteUInt32LittleEndian(huge, 1_000_000);
        UsnRecordParser.Parse(Buffer(5, huge), list);
        Assert.Empty(list);
        Assert.Throws<InvalidDataException>(() => UsnRecordParser.Parse(new byte[4], list));
    }

    private static UsnChangeMapper Mapper() => new(parent => parent switch
    {
        _ when parent == 1UL => string.Empty,     // the sync root
        _ when parent == 2UL => "sub",
        _ => null,                              // outside the root
    });

    private static UsnRecord Rec(ulong file, ulong parent, uint reason, string name, uint attrs = 0x20)
        => new(0, file, parent, reason, 0, attrs, 1, name);

    [Fact]
    public void Mapper_TurnsCloseRecordsIntoChanges()
    {
        var m = Mapper();
        var changes = new List<HostChange>();
        m.Map(Rec(10, 1, UsnReason.DataOverwrite, "a.txt"), changes);                    // not a close yet
        m.Map(Rec(10, 1, UsnReason.DataOverwrite | UsnReason.Close, "a.txt"), changes);
        m.Map(Rec(11, 2, UsnReason.FileDelete | UsnReason.Close, "b.txt"), changes);
        m.Map(Rec(12, 9, UsnReason.DataExtend | UsnReason.Close, "elsewhere.txt"), changes);
        m.Map(Rec(13, 1, 0x00008000 | UsnReason.Close, "meta-only.txt"), changes);       // basic info change only

        Assert.Equal(2, changes.Count);
        Assert.Equal(new HostChange(HostChangeKind.Closed, "a.txt", null, 1), changes[0]);
        Assert.Equal(new HostChange(HostChangeKind.Deleted, "sub/b.txt", null, 1), changes[1]);
    }

    [Fact]
    public void Mapper_PairsRenameOldAndNewNames()
    {
        var m = Mapper();
        var changes = new List<HostChange>();
        m.Map(Rec(20, 1, UsnReason.RenameOldName, "old.txt"), changes);
        m.Map(Rec(20, 2, UsnReason.RenameNewName, "new.txt"), changes);
        m.Map(Rec(20, 2, UsnReason.RenameNewName | UsnReason.Close, "new.txt"), changes);
        Assert.Equal(new[] { new HostChange(HostChangeKind.Renamed, "old.txt", "sub/new.txt", 1) }, changes);

        changes.Clear();
        m.Map(Rec(21, 1, UsnReason.RenameOldName, "leaving.txt"), changes);
        m.Map(Rec(21, 9, UsnReason.RenameNewName | UsnReason.Close, "gone.txt"), changes);
        m.Map(Rec(22, 9, UsnReason.RenameOldName, "arriving.txt"), changes);
        m.Map(Rec(22, 1, UsnReason.RenameNewName | UsnReason.Close, "arrived.txt"), changes);
        Assert.Equal(new[]
        {
            new HostChange(HostChangeKind.Deleted, "leaving.txt", null, 1),
            new HostChange(HostChangeKind.Closed, "arrived.txt", null, 1),
        }, changes);
    }

    [Fact]
    public void Mapper_SignalsDirectoryLayoutChanges()
    {
        var m = Mapper();
        int signals = 0;
        m.DirectoryLayoutChanged += () => signals++;
        var changes = new List<HostChange>();
        m.Map(Rec(30, 1, UsnReason.RenameOldName, "dir", attrs: 0x10), changes);
        m.Map(Rec(30, 1, UsnReason.RenameNewName | UsnReason.Close, "dir2", attrs: 0x10), changes);
        Assert.Equal(1, signals);
        Assert.Equal(new[] { new HostChange(HostChangeKind.Renamed, "dir", "dir2", 1) }, changes);
    }

    [Fact]
    public void Cursor_RoundTripsAndRejectsDamage()
    {
        string dir = Path.Combine(Path.GetTempPath(), "hydrant-usn-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, UsnCursor.FileName);
            Assert.Null(UsnCursor.Load(path));
            new UsnCursor(0xABCDEF, 123_456).Save(path);
            Assert.Equal(new UsnCursor(0xABCDEF, 123_456), UsnCursor.Load(path));
            byte[] b = File.ReadAllBytes(path);
            b[3] ^= 1;
            File.WriteAllBytes(path, b);
            Assert.Null(UsnCursor.Load(path));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

public sealed class UsnBackstopLiveTests(ITestOutputHelper output)
{
    [Fact]
    public async Task CatchesEditsRenamesAndDeletesUnderTheRoot()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        await RunOnWindows();
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private async Task RunOnWindows()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "hydrant-usn-live-" + Guid.NewGuid().ToString("N"));
        string root = Path.Combine(baseDir, "root");
        string journalDir = Path.Combine(baseDir, "journal");
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        File.WriteAllText(Path.Combine(root, "edit.txt"), "v1");
        File.WriteAllText(Path.Combine(root, "move.txt"), "m");
        File.WriteAllText(Path.Combine(root, "sub", "delete.txt"), "d");
        File.WriteAllText(Path.Combine(baseDir, "outside.txt"), "o");
        try
        {
            await using FileSyncJournal journal = FileSyncJournal.Open(journalDir);
            using UsnBackstop? backstop = UsnBackstop.Open(root, journalDir, journal, out string? why);
            if (backstop is null)
            {
                output.WriteLine($"USN journal unavailable: {why}");
                Assert.Null(Environment.GetEnvironmentVariable("GITHUB_ACTIONS")); // CI runners can always read it
                return;
            }
            output.WriteLine($"unprivileged={backstop.Unprivileged}");

            UsnCatchUpResult first = await backstop.CatchUpAsync(default);
            Assert.Equal(0, first.ChangesRecorded); // first run only sets the cursor

            File.WriteAllText(Path.Combine(root, "edit.txt"), "v2 is longer");
            File.Move(Path.Combine(root, "move.txt"), Path.Combine(root, "sub", "moved.txt"));
            File.Delete(Path.Combine(root, "sub", "delete.txt"));
            File.WriteAllText(Path.Combine(baseDir, "outside.txt"), "changed outside the root");

            UsnCatchUpResult second = await backstop.CatchUpAsync(default);
            output.WriteLine($"read={second.RecordsRead} recorded={second.ChangesRecorded}");

            var records = new List<JournalRecord>();
            await foreach (JournalRecord r in journal.ReplayAsync(0, default))
            {
                output.WriteLine($"{r.Kind} {r.Path} -> {r.OtherPath} ({r.Detail})");
                records.Add(r);
            }
            Assert.Contains(records, r => r.Kind == JournalRecordKind.Write && r.Path == "edit.txt");
            Assert.Contains(records, r => r.Kind == JournalRecordKind.Rename && r.Path == "move.txt" && r.OtherPath == "sub/moved.txt");
            Assert.Contains(records, r => r.Kind == JournalRecordKind.Delete && r.Path == "sub/delete.txt");
            Assert.DoesNotContain(records, r => r.Path.Contains("outside", StringComparison.Ordinal));
            Assert.All(records, r => Assert.Contains(UsnBackstop.Detail, r.Detail ?? string.Empty));

            UsnCatchUpResult third = await backstop.CatchUpAsync(default);
            Assert.Equal(0, third.ChangesRecorded); // the cursor moved past everything
        }
        finally
        {
            try { Directory.Delete(baseDir, recursive: true); } catch { }
        }
    }
}
