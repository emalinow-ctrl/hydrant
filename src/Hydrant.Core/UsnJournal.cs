using System.Buffers.Binary;
using System.Text;

namespace Hydrant.Core;

/// <summary>One change record from the NTFS (or ReFS) USN change journal, from a version 2 or 3 record.</summary>
public readonly record struct UsnRecord(
    long Usn,
    UInt128 FileId,
    UInt128 ParentFileId,
    uint Reason,
    uint SourceInfo,
    uint FileAttributes,
    long TimestampUtcTicks,
    string FileName)
{
    public bool IsDirectory => (FileAttributes & 0x10) != 0;
}

/// <summary>USN_REASON_* flags used to decide what a record means.</summary>
public static class UsnReason
{
    public const uint DataOverwrite = 0x00000001;
    public const uint DataExtend = 0x00000002;
    public const uint DataTruncation = 0x00000004;
    public const uint FileCreate = 0x00000100;
    public const uint FileDelete = 0x00000200;
    public const uint RenameOldName = 0x00001000;
    public const uint RenameNewName = 0x00002000;
    public const uint Close = 0x80000000;

    public const uint ContentChanged = DataOverwrite | DataExtend | DataTruncation | FileCreate;
}

/// <summary>Parses the buffer FSCTL_READ_USN_JOURNAL returns: an 8-byte next USN, then packed records.</summary>
public static class UsnRecordParser
{
    private const int V2HeaderBytes = 60;
    private const int V3HeaderBytes = 76;

    /// <summary>
    /// Appends every well-formed version 2 or 3 record in <paramref name="buffer"/> to <paramref name="output"/> and
    /// returns the next USN to read from. Stops at the first record whose length or name bounds do not fit;
    /// records of other versions are skipped by their length.
    /// </summary>
    public static long Parse(ReadOnlySpan<byte> buffer, List<UsnRecord> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (buffer.Length < 8)
        {
            throw new InvalidDataException("USN read buffer is shorter than its 8-byte header.");
        }
        long next = BinaryPrimitives.ReadInt64LittleEndian(buffer);
        int pos = 8;
        while (pos + 8 <= buffer.Length)
        {
            ReadOnlySpan<byte> rest = buffer[pos..];
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(rest);
            if (length < 8 || length > (uint)rest.Length)
            {
                break;
            }
            ReadOnlySpan<byte> rec = rest[..(int)length];
            ushort major = BinaryPrimitives.ReadUInt16LittleEndian(rec[4..]);
            if (major == 2 && rec.Length >= V2HeaderBytes)
            {
                UInt128 file = BinaryPrimitives.ReadUInt64LittleEndian(rec[8..]);
                UInt128 parent = BinaryPrimitives.ReadUInt64LittleEndian(rec[16..]);
                if (!TryRead(rec, 24, file, parent, nameAt: 56, out UsnRecord r))
                {
                    break;
                }
                output.Add(r);
            }
            else if (major == 3 && rec.Length >= V3HeaderBytes)
            {
                UInt128 file = BinaryPrimitives.ReadUInt128LittleEndian(rec[8..]);
                UInt128 parent = BinaryPrimitives.ReadUInt128LittleEndian(rec[24..]);
                if (!TryRead(rec, 40, file, parent, nameAt: 72, out UsnRecord r))
                {
                    break;
                }
                output.Add(r);
            }
            pos += (int)((length + 7) & ~7u);
        }
        return next;
    }

    private static bool TryRead(ReadOnlySpan<byte> rec, int usnAt, UInt128 file, UInt128 parent, int nameAt, out UsnRecord record)
    {
        record = default;
        long usn = BinaryPrimitives.ReadInt64LittleEndian(rec[usnAt..]);
        long fileTime = BinaryPrimitives.ReadInt64LittleEndian(rec[(usnAt + 8)..]);
        uint reason = BinaryPrimitives.ReadUInt32LittleEndian(rec[(usnAt + 16)..]);
        uint source = BinaryPrimitives.ReadUInt32LittleEndian(rec[(usnAt + 20)..]);
        uint attrs = BinaryPrimitives.ReadUInt32LittleEndian(rec[(usnAt + 28)..]);
        ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(rec[nameAt..]);
        ushort nameOff = BinaryPrimitives.ReadUInt16LittleEndian(rec[(nameAt + 2)..]);
        if ((nameLen & 1) != 0 || nameOff < nameAt + 4 || nameOff + nameLen > rec.Length)
        {
            return false;
        }
        string name = Encoding.Unicode.GetString(rec.Slice(nameOff, nameLen));
        long ticks = fileTime > 0 && fileTime < DateTime.MaxValue.ToFileTimeUtc() ? DateTime.FromFileTimeUtc(fileTime).Ticks : 0;
        record = new UsnRecord(usn, file, parent, reason, source, attrs, ticks, name);
        return true;
    }
}

/// <summary>Where a USN read should resume: the journal's identity and the next USN.</summary>
public readonly record struct UsnCursor(ulong JournalId, long NextUsn)
{
    public const string FileName = "usn.cursor";

    public static UsnCursor? Load(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }
        byte[] b = File.ReadAllBytes(path);
        if (b.Length != 20 || BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(16)) != Crc32C.Compute(b.AsSpan(0, 16)))
        {
            return null;
        }
        return new UsnCursor(BinaryPrimitives.ReadUInt64LittleEndian(b), BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(8)));
    }

    /// <summary>Writes the cursor through a temporary file, so a crash leaves the old cursor or the new one.</summary>
    public void Save(string path)
    {
        Span<byte> b = stackalloc byte[20];
        BinaryPrimitives.WriteUInt64LittleEndian(b, JournalId);
        BinaryPrimitives.WriteInt64LittleEndian(b[8..], NextUsn);
        BinaryPrimitives.WriteUInt32LittleEndian(b[16..], Crc32C.Compute(b[..16]));
        string tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(b);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }
}

/// <summary>
/// Turns USN records into sync-root changes. Only close records count, because a close carries every reason
/// gathered while the file was open; a rename's old name is remembered from its own record until the close.
/// </summary>
/// <remarks>
/// The resolver maps a parent directory's file ID to its path relative to the sync root ("" for the root itself),
/// or null when the directory is outside the root or no longer exists. Records with only metadata changes are
/// ignored. Writes the Cloud Files filter makes while hydrating may also appear here; the sync engine checks each
/// candidate against the file's in-sync state before treating it as an edit.
/// </remarks>
public sealed class UsnChangeMapper(Func<UInt128, string?> resolveParent)
{
    private readonly Dictionary<UInt128, string?> _pendingOldPath = [];

    /// <summary>Raised when a directory was renamed or deleted, so cached parent paths must be dropped.</summary>
    public event Action? DirectoryLayoutChanged;

    public void Map(in UsnRecord r, List<HostChange> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if ((r.Reason & UsnReason.RenameOldName) != 0 && (r.Reason & UsnReason.Close) == 0)
        {
            _pendingOldPath.TryAdd(r.FileId, PathOf(r));
            return;
        }
        if ((r.Reason & UsnReason.Close) == 0)
        {
            return;
        }

        if (r.IsDirectory && (r.Reason & (UsnReason.RenameNewName | UsnReason.FileDelete)) != 0)
        {
            DirectoryLayoutChanged?.Invoke();
        }

        string? path = PathOf(r);
        long ts = r.TimestampUtcTicks;

        if ((r.Reason & UsnReason.FileDelete) != 0)
        {
            _pendingOldPath.Remove(r.FileId, out string? oldBeforeDelete);
            string? gone = path ?? oldBeforeDelete;
            if (gone is not null)
            {
                output.Add(new HostChange(HostChangeKind.Deleted, gone, null, ts));
            }
            return;
        }

        if ((r.Reason & UsnReason.RenameNewName) != 0 && _pendingOldPath.Remove(r.FileId, out string? oldPath))
        {
            if (oldPath is not null && path is not null)
            {
                output.Add(new HostChange(HostChangeKind.Renamed, oldPath, path, ts));
            }
            else if (oldPath is not null)
            {
                output.Add(new HostChange(HostChangeKind.Deleted, oldPath, null, ts));
                return;
            }
            else if (path is not null)
            {
                output.Add(new HostChange(HostChangeKind.Closed, path, null, ts));
                return;
            }
        }

        if (path is not null && !r.IsDirectory && (r.Reason & UsnReason.ContentChanged) != 0)
        {
            output.Add(new HostChange(HostChangeKind.Closed, path, null, ts));
        }
    }

    private string? PathOf(in UsnRecord r)
    {
        string? dir = resolveParent(r.ParentFileId);
        if (dir is null || string.IsNullOrEmpty(r.FileName))
        {
            return null;
        }
        return dir.Length == 0 ? r.FileName : dir + "/" + r.FileName;
    }
}
