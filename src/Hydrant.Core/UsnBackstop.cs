using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Hydrant.Core;

/// <summary>What one <see cref="UsnBackstop.CatchUpAsync"/> pass found.</summary>
public readonly record struct UsnCatchUpResult(int RecordsRead, int ChangesRecorded, bool RescanNeeded, long NextUsn);

/// <summary>
/// Backstop for changes the Cloud Files notices did not report, such as edits made while Hydrant was not running.
/// Reads the volume's USN change journal from a saved cursor, keeps the changes under the sync root, appends them to
/// the sync journal (detail <c>"usn"</c>), and only then moves the cursor, so a crash replays rather than loses them.
/// </summary>
/// <remarks>
/// Reading the USN journal of a whole volume needs administrator rights. Without them the backstop falls back to
/// the unprivileged read Windows 10 1709 and later offer. When neither works, <see cref="Open"/> returns null and
/// mounts rely on the Cloud Files notices alone.
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed partial class UsnBackstop : IDisposable
{
    public const string Detail = "usn";

    private const uint FsctlQueryUsnJournal = 0x000900F4;
    private const uint FsctlReadUsnJournal = 0x000900BB;
    private const uint FsctlReadUnprivilegedUsnJournal = 0x000903AB;

    private const uint GenericRead = 0x80000000;
    private const uint FileReadAttributes = 0x0080;
    private const uint FileShareAll = 0x7;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const int ErrorHandleEof = 38;
    private const int ErrorJournalEntryDeleted = 1181;

    private readonly string _syncRoot;
    private readonly string _cursorPath;
    private readonly ISyncJournal _journal;
    private readonly SafeHandleWrapper _volume;
    private readonly SafeHandleWrapper _rootHint;
    private readonly uint _readFsctl;
    private readonly Dictionary<UInt128, string?> _parentCache = [];
    private readonly UsnChangeMapper _mapper;
    private readonly SemaphoreSlim _pass = new(1, 1);

    private UsnBackstop(string syncRoot, string cursorDir, ISyncJournal journal, SafeHandleWrapper volume, SafeHandleWrapper rootHint, uint readFsctl)
    {
        _rootHint = rootHint;
        // Compare against the root's final path, so short names, letter case and links match what file IDs resolve to.
        _syncRoot = FinalPath(rootHint.Handle) ?? syncRoot;
        _cursorPath = Path.Combine(cursorDir, UsnCursor.FileName);
        _journal = journal;
        _volume = volume;
        _readFsctl = readFsctl;
        _mapper = new UsnChangeMapper(ResolveParent);
        _mapper.DirectoryLayoutChanged += () => _parentCache.Clear();
    }

    /// <summary>True when the backstop reads through the unprivileged interface.</summary>
    public bool Unprivileged => _readFsctl == FsctlReadUnprivilegedUsnJournal;

    /// <summary>Opens the backstop for <paramref name="syncRoot"/>, or returns null with the reason when the USN journal cannot be read.</summary>
    public static unsafe UsnBackstop? Open(string syncRoot, string cursorDir, ISyncJournal journal, out string? unavailableReason)
    {
        ArgumentNullException.ThrowIfNull(journal);
        unavailableReason = null;
        string root = Path.GetFullPath(syncRoot).TrimEnd('\\');
        string? drive = Path.GetPathRoot(root);
        if (string.IsNullOrEmpty(drive) || drive.StartsWith(@"\\", StringComparison.Ordinal) && !drive.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            unavailableReason = "the sync root is not on a local drive";
            return null;
        }
        string volumePath = @"\\.\" + drive.TrimEnd('\\');

        var rootHint = new SafeHandleWrapper(CreateFileW(root, FileReadAttributes, FileShareAll, null, OpenExisting, FileFlagBackupSemantics, 0));
        if (rootHint.IsInvalid)
        {
            unavailableReason = $"cannot open the sync root (Win32 error {Marshal.GetLastPInvokeError()})";
            rootHint.Dispose();
            return null;
        }

        foreach ((uint access, uint fsctl) in new[] { (GenericRead, FsctlReadUsnJournal), (FileReadAttributes, FsctlReadUnprivilegedUsnJournal) })
        {
            var volume = new SafeHandleWrapper(CreateFileW(volumePath, access, FileShareAll, null, OpenExisting, 0, 0));
            if (volume.IsInvalid)
            {
                unavailableReason = $"cannot open volume {volumePath} (Win32 error {Marshal.GetLastPInvokeError()})";
                volume.Dispose();
                continue;
            }
            if (TryQuery(volume, out _, out int err))
            {
                return new UsnBackstop(root, cursorDir, journal, volume, rootHint, fsctl);
            }
            unavailableReason = $"cannot query the USN journal on {volumePath} (Win32 error {err})";
            volume.Dispose();
        }
        rootHint.Dispose();
        return null;
    }

    /// <summary>
    /// Records every change under the sync root since the saved cursor. On the first run there is no cursor:
    /// the pass starts from now and records nothing. When the journal was recreated or has wrapped past the cursor,
    /// a <see cref="JournalRecordKind.RescanNeeded"/> record is written instead.
    /// </summary>
    public async Task<UsnCatchUpResult> CatchUpAsync(CancellationToken cancellationToken)
    {
        await _pass.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!TryQuery(_volume, out JournalInfo info, out int qerr))
            {
                throw new IOException($"Querying the USN journal failed (Win32 error {qerr}).");
            }

            UsnCursor? saved = UsnCursor.Load(_cursorPath);
            if (saved is null)
            {
                new UsnCursor(info.JournalId, info.NextUsn).Save(_cursorPath);
                return new UsnCatchUpResult(0, 0, false, info.NextUsn);
            }
            if (saved.Value.JournalId != info.JournalId || saved.Value.NextUsn < info.FirstUsn)
            {
                await _journal.AppendAsync(new JournalRecord(0, JournalRecordKind.RescanNeeded, string.Empty, null, RemoteVersion.None, Detail, DateTime.UtcNow.Ticks), cancellationToken).ConfigureAwait(false);
                new UsnCursor(info.JournalId, info.NextUsn).Save(_cursorPath);
                return new UsnCatchUpResult(0, 1, true, info.NextUsn);
            }

            long usn = saved.Value.NextUsn;
            int read = 0;
            int recorded = 0;
            var records = new List<UsnRecord>(256);
            var changes = new List<HostChange>(64);
            byte[] buffer = GC.AllocateUninitializedArray<byte>(64 * 1024, pinned: true);
            while (usn < info.NextUsn)
            {
                cancellationToken.ThrowIfCancellationRequested();
                records.Clear();
                if (!TryRead(usn, info.JournalId, buffer, out int got, out int rerr))
                {
                    if (rerr == ErrorJournalEntryDeleted)
                    {
                        await _journal.AppendAsync(new JournalRecord(0, JournalRecordKind.RescanNeeded, string.Empty, null, RemoteVersion.None, Detail, DateTime.UtcNow.Ticks), cancellationToken).ConfigureAwait(false);
                        new UsnCursor(info.JournalId, info.NextUsn).Save(_cursorPath);
                        return new UsnCatchUpResult(read, recorded + 1, true, info.NextUsn);
                    }
                    if (rerr == ErrorHandleEof)
                    {
                        break;
                    }
                    throw new IOException($"Reading the USN journal failed (Win32 error {rerr}).");
                }
                long next = UsnRecordParser.Parse(buffer.AsSpan(0, got), records);
                if (next <= usn)
                {
                    break;
                }
                foreach (UsnRecord r in records)
                {
                    read++;
                    changes.Clear();
                    _mapper.Map(r, changes);
                    foreach (HostChange c in changes)
                    {
                        await _journal.AppendAsync(ChangeJournalRecorder.ToRecord(c) with { Detail = c.Kind == HostChangeKind.Closed ? ChangeJournalRecorder.CloseDetail + "," + Detail : Detail }, cancellationToken).ConfigureAwait(false);
                        recorded++;
                    }
                }
                usn = next;
            }

            // Every change up to here is durable in the sync journal, so the cursor can move past it.
            new UsnCursor(info.JournalId, usn).Save(_cursorPath);
            return new UsnCatchUpResult(read, recorded, false, usn);
        }
        finally
        {
            _pass.Release();
        }
    }

    private string? ResolveParent(UInt128 parentId)
    {
        if (_parentCache.TryGetValue(parentId, out string? cached))
        {
            return cached;
        }
        string? rel = null;
        string? full = PathFromFileId(parentId);
        if (full is not null)
        {
            if (string.Equals(full, _syncRoot, StringComparison.OrdinalIgnoreCase))
            {
                rel = string.Empty;
            }
            else if (full.StartsWith(_syncRoot + "\\", StringComparison.OrdinalIgnoreCase))
            {
                rel = full[(_syncRoot.Length + 1)..].Replace('\\', '/');
            }
        }
        _parentCache[parentId] = rel;
        return rel;
    }

    private unsafe string? PathFromFileId(UInt128 id)
    {
        FILE_ID_DESCRIPTOR desc = default;
        desc.Size = (uint)sizeof(FILE_ID_DESCRIPTOR);
        desc.Type = 2; // ExtendedFileIdType: works for 64-bit NTFS IDs and 128-bit ReFS IDs alike
        desc.FileIdLow = (ulong)id;
        desc.FileIdHigh = (ulong)(id >> 64);
        nint h = OpenFileById(_rootHint.Handle, &desc, FileReadAttributes, FileShareAll, null, FileFlagBackupSemantics);
        if (h == -1 || h == 0)
        {
            return null;
        }
        try
        {
            return FinalPath(h);
        }
        finally
        {
            CloseHandle(h);
        }
    }

    private static unsafe string? FinalPath(nint handle)
    {
        char* buf = stackalloc char[1024];
        uint n = GetFinalPathNameByHandleW(handle, buf, 1024, 0);
        if (n == 0 || n >= 1024)
        {
            return null;
        }
        string path = new(buf, 0, (int)n);
        return path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? null
            : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..].TrimEnd('\\') : path.TrimEnd('\\');
    }

    private readonly record struct JournalInfo(ulong JournalId, long FirstUsn, long NextUsn);

    private static unsafe bool TryQuery(SafeHandleWrapper volume, out JournalInfo info, out int error)
    {
        info = default;
        byte* outBuf = stackalloc byte[80];
        if (!DeviceIoControl(volume.Handle, FsctlQueryUsnJournal, null, 0, outBuf, 80, out uint got, null) || got < 24)
        {
            error = Marshal.GetLastPInvokeError();
            return false;
        }
        var span = new ReadOnlySpan<byte>(outBuf, (int)got);
        info = new JournalInfo(
            BinaryPrimitives.ReadUInt64LittleEndian(span),
            BinaryPrimitives.ReadInt64LittleEndian(span[8..]),
            BinaryPrimitives.ReadInt64LittleEndian(span[16..]));
        error = 0;
        return true;
    }

    private unsafe bool TryRead(long startUsn, ulong journalId, byte[] buffer, out int got, out int error)
    {
        // READ_USN_JOURNAL_DATA_V1: StartUsn, ReasonMask, ReturnOnlyOnClose, Timeout, BytesToWaitFor, UsnJournalID,
        // MinMajorVersion, MaxMajorVersion. Versions 2 and 3 cover NTFS and ReFS.
        byte* req = stackalloc byte[48];
        var r = new Span<byte>(req, 48);
        r.Clear();
        BinaryPrimitives.WriteInt64LittleEndian(r, startUsn);
        BinaryPrimitives.WriteUInt32LittleEndian(r[8..], 0xFFFFFFFF);
        BinaryPrimitives.WriteUInt32LittleEndian(r[12..], 0);
        BinaryPrimitives.WriteUInt64LittleEndian(r[16..], 0);
        BinaryPrimitives.WriteUInt64LittleEndian(r[24..], 0);
        BinaryPrimitives.WriteUInt64LittleEndian(r[32..], journalId);
        BinaryPrimitives.WriteUInt16LittleEndian(r[40..], 2);
        BinaryPrimitives.WriteUInt16LittleEndian(r[42..], 3);
        fixed (byte* outBuf = buffer)
        {
            if (!DeviceIoControl(_volume.Handle, _readFsctl, req, 48, outBuf, (uint)buffer.Length, out uint n, null))
            {
                got = 0;
                error = Marshal.GetLastPInvokeError();
                return false;
            }
            got = (int)n;
            error = 0;
            return got >= 8;
        }
    }

    public void Dispose()
    {
        _volume.Dispose();
        _rootHint.Dispose();
        _pass.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_ID_DESCRIPTOR
    {
        public uint Size;
        public int Type;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }

    private sealed class SafeHandleWrapper(nint handle) : IDisposable
    {
        public nint Handle { get; private set; } = handle;

        public bool IsInvalid => Handle == -1 || Handle == 0;

        public void Dispose()
        {
            if (!IsInvalid)
            {
                CloseHandle(Handle);
            }
            Handle = -1;
        }
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static unsafe partial nint CreateFileW(string name, uint access, uint share, void* security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool DeviceIoControl(nint device, uint code, void* inBuf, uint inSize, void* outBuf, uint outSize, out uint returned, void* overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial nint OpenFileById(nint volumeHint, FILE_ID_DESCRIPTOR* id, uint access, uint share, void* security, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandleW(nint file, char* path, uint chars, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
