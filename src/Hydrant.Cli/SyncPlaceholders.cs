using System.Runtime.Versioning;
using System.Security.Cryptography;
using Hydrant.Core;
using Hydrant.Interop;
using Microsoft.Win32.SafeHandles;

namespace Hydrant.Cli;

/// <summary>
/// The Cloud Files side of two-way sync: turns unmodified files into placeholders of a new remote version and marks
/// uploaded files in sync.
/// </summary>
/// <remarks>
/// Every change is made on an exclusive handle, which Windows refuses while anyone has the file open or mapped for
/// writing, and only after checking on that handle that the file is still the one sync decided about. An edit is
/// therefore either seen here, and the file left alone, or made afterwards, when Windows clears the in-sync mark.
/// </remarks>
/// <param name="root">The sync root.</param>
/// <param name="identify">Makes a remote version readable through the mount and returns its placeholder identity.</param>
[SupportedOSPlatform("windows10.0.16299")]
internal sealed unsafe class SyncPlaceholders(string root, Func<string, RemoteVersion, byte[]> identify)
{
    private const uint FileAttributeNormal = 0x80;
    private const int HrAccessDenied = unchecked((int)0x80070005);
    private const int InfoBytes = 4096 + 64;

    public void MakeReadable(string path, RemoteVersion version)
    {
        if (!version.IsNone)
        {
            identify(path, version);
        }
    }

    /// <summary>A cheap check from the directory entry, without opening the file. Missing files count as in sync, folders do not.</summary>
    public bool LooksInSync(string path)
    {
        nint find = Kernel32Native.FindFirstFileW(FullPath(path), out WIN32_FIND_DATAW data);
        if (find == Kernel32Native.InvalidHandleValue)
        {
            return true;
        }
        Kernel32Native.FindClose(find);
        return (CfNative.CfGetPlaceholderStateFromAttributeTag(data.dwFileAttributes, data.dwReserved0) &
            CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_IN_SYNC) != 0;
    }

    /// <summary>True for a placeholder that Cloud Files reports in sync with no modified data.</summary>
    public bool IsUnmodified(string path) => TryRead(path, out CF_PLACEHOLDER_STANDARD_INFO info, out _) && IsUnmodified(info);

    /// <summary>True when the file is an unmodified placeholder of exactly this version.</summary>
    public bool IsPlaceholderOf(string path, RemoteVersion version)
        => TryRead(path, out CF_PLACEHOLDER_STANDARD_INFO info, out byte[] identity) && IsUnmodified(info) &&
           identity.AsSpan().SequenceEqual(identify(path, version));

    /// <summary>
    /// The file's update sequence number. It moves with every write, and again when the writer closes the file, so an
    /// unchanged number on an exclusive handle means unchanged content. 0 when the volume keeps none.
    /// </summary>
    public long ReadUsn(string path)
    {
        using SafeFileHandle? h = OpenForAttributes(path);
        return h is null ? 0 : ReadUsn(h.DangerousGetHandle());
    }

    public PlaceholderUpdate Update(string path, RemoteVersion remote, LocalStamp? expected, out LocalStamp placed)
    {
        // An update cannot set the size to 0: Windows reads that as "leave the size alone".
        placed = new LocalStamp(remote.Size, DateTime.UtcNow.Ticks);
        if (remote.Size == 0)
        {
            return PlaceholderUpdate.Unsupported;
        }
        byte[] identity = identify(path, remote);
        long fileTime = new DateTime(placed.WriteTicks, DateTimeKind.Utc).ToFileTimeUtc();
        if (expected is null)
        {
            return Create(path, remote.Size, fileTime, identity);
        }

        using ExclusiveFile? file = ExclusiveFile.Open(FullPath(path), out int opened);
        if (file is null && opened == HrAccessDenied)
        {
            return PlaceholderUpdate.Unsupported; // Read-only, for example: waiting would not help.
        }
        if (file is null || file.Stamp != expected.Value)
        {
            return PlaceholderUpdate.Busy;
        }
        if (!TryRead(file.Handle, out CF_PLACEHOLDER_STANDARD_INFO info, out _) || !IsUnmodified(info) ||
            info.PinState == CF_PIN_STATE.CF_PIN_STATE_PINNED)
        {
            return PlaceholderUpdate.Unsupported; // A pinned file must stay on this device, so its new content is downloaded.
        }
        var metadata = new CF_FS_METADATA { FileSize = remote.Size, BasicInfo = new FILE_BASIC_INFO { LastWriteTime = fileTime } };
        return Apply(file.Handle, &metadata, identity, CF_UPDATE_FLAGS.CF_UPDATE_FLAG_VERIFY_IN_SYNC |
            CF_UPDATE_FLAGS.CF_UPDATE_FLAG_MARK_IN_SYNC | CF_UPDATE_FLAGS.CF_UPDATE_FLAG_DEHYDRATE) >= 0
            ? PlaceholderUpdate.Updated
            : PlaceholderUpdate.Unsupported;
    }

    /// <summary>
    /// Marks a file in sync at the version its content was agreed at. Returns false to try again later, because the
    /// file is open. A file edited since is left pending and true is returned: its own upload marks it.
    /// </summary>
    /// <param name="usn">The file's number when the agreed content was read, or 0 to check the content instead.</param>
    public bool MarkInSync(string path, SyncedFile agreed, long usn, CancellationToken cancellationToken)
    {
        string full = FullPath(path);
        var stamp = new LocalStamp(agreed.LocalSize, agreed.LocalWriteTicks);
        bool placeholder;
        bool unmodified;
        using (ExclusiveFile? file = ExclusiveFile.Open(full, out _))
        {
            if (file is null)
            {
                return !File.Exists(full);
            }
            if (file.Stamp != stamp)
            {
                return true;
            }
            placeholder = TryRead(file.Handle, out CF_PLACEHOLDER_STANDARD_INFO info, out _);
            // A rename clears the in-sync mark but leaves no modified data, so the content is still the agreed one.
            unmodified = placeholder && info.ModifiedDataSize == 0;
            if (unmodified || (usn != 0 && ReadUsn(file.Handle) == usn))
            {
                Mark(file, path, agreed, placeholder);
                return true;
            }
            usn = ReadUsn(file.Handle);
        }

        // Written to since it was read, or never compared. Hashed without the exclusive handle, so nobody waits for it.
        using (var content = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan))
        {
            if (Hash(content, cancellationToken) != agreed.ContentSha256)
            {
                return true;
            }
        }
        using (ExclusiveFile? file = ExclusiveFile.Open(full, out _))
        {
            if (file is null || ReadUsn(file.Handle) != usn)
            {
                return false;
            }
            if (file.Stamp == stamp)
            {
                Mark(file, path, agreed, placeholder);
            }
            return true;
        }
    }

    // A refusal on an exclusive handle will not pass with time, so it is not retried until the next mount.
    private void Mark(ExclusiveFile file, string path, SyncedFile agreed, bool placeholder)
    {
        byte[] identity = identify(path, agreed.Remote);
        if (placeholder)
        {
            // Without the size, bytes past the old end of the file would stay counted as modified.
            var metadata = new CF_FS_METADATA { FileSize = agreed.LocalSize };
            Apply(file.Handle, &metadata, identity, CF_UPDATE_FLAGS.CF_UPDATE_FLAG_MARK_IN_SYNC);
            return;
        }
        fixed (byte* id = identity)
        {
            CfNative.CfConvertToPlaceholder(file.Handle, id, (uint)identity.Length, CF_CONVERT_FLAGS.CF_CONVERT_FLAG_MARK_IN_SYNC, null, null);
        }
    }

    private static int Apply(nint handle, CF_FS_METADATA* metadata, byte[] identity, CF_UPDATE_FLAGS flags)
    {
        fixed (byte* id = identity)
        {
            return CfNative.CfUpdatePlaceholder(handle, metadata, id, (uint)identity.Length, null, 0, flags, null, null);
        }
    }

    private PlaceholderUpdate Create(string path, long size, long fileTime, byte[] identity)
    {
        string full = FullPath(path);
        string dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);
        fixed (char* name = Path.GetFileName(full))
        fixed (byte* id = identity)
        {
            var info = new CF_PLACEHOLDER_CREATE_INFO
            {
                RelativeFileName = name,
                FsMetadata = new CF_FS_METADATA
                {
                    BasicInfo = new FILE_BASIC_INFO
                    {
                        CreationTime = fileTime,
                        LastAccessTime = fileTime,
                        LastWriteTime = fileTime,
                        ChangeTime = fileTime,
                        FileAttributes = FileAttributeNormal,
                    },
                    FileSize = size,
                },
                FileIdentity = id,
                FileIdentityLength = (uint)identity.Length,
                Flags = CF_PLACEHOLDER_CREATE_FLAGS.CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC,
            };
            int hr = CfNative.CfCreatePlaceholders(dir, &info, 1, CF_CREATE_FLAGS.CF_CREATE_FLAG_STOP_ON_ERROR, out _);
            return hr >= 0 ? PlaceholderUpdate.Updated
                : File.Exists(full) ? PlaceholderUpdate.Busy // Someone made a file here meanwhile; it is theirs.
                : PlaceholderUpdate.Unsupported;
        }
    }

    private static string Hash(Stream content, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[1024 * 1024];
        int n;
        while ((n = content.Read(buffer)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, n);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static bool IsUnmodified(in CF_PLACEHOLDER_STANDARD_INFO info)
        => info.InSyncState == CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC && info.ModifiedDataSize == 0;

    private bool TryRead(string path, out CF_PLACEHOLDER_STANDARD_INFO info, out byte[] identity)
    {
        using SafeFileHandle? h = OpenForAttributes(path);
        if (h is null)
        {
            info = default;
            identity = [];
            return false;
        }
        return TryRead(h.DangerousGetHandle(), out info, out identity);
    }

    private static bool TryRead(nint handle, out CF_PLACEHOLDER_STANDARD_INFO info, out byte[] identity)
    {
        byte* buffer = stackalloc byte[InfoBytes];
        int hr = CfNative.CfGetPlaceholderInfo(handle, CF_PLACEHOLDER_INFO_CLASS.CF_PLACEHOLDER_INFO_STANDARD, buffer, InfoBytes, out _);
        if (hr < 0)
        {
            info = default;
            identity = [];
            return false;
        }
        info = *(CF_PLACEHOLDER_STANDARD_INFO*)buffer;
        identity = new ReadOnlySpan<byte>(&((CF_PLACEHOLDER_STANDARD_INFO*)buffer)->FileIdentityFirstByte, (int)info.FileIdentityLength).ToArray();
        return true;
    }

    private static long ReadUsn(nint handle)
    {
        const int UsnOffset = 24; // USN_RECORD_V2.Usn
        byte* record = stackalloc byte[1024];
        return Kernel32Native.DeviceIoControl(handle, Kernel32Native.FSCTL_READ_FILE_USN_DATA, null, 0, record, 1024, out uint n, null) &&
               n >= UsnOffset + sizeof(long)
            ? *(long*)(record + UsnOffset)
            : 0;
    }

    private SafeFileHandle? OpenForAttributes(string path)
    {
        var h = new SafeFileHandle(Kernel32Native.CreateFileW(
            FullPath(path),
            Kernel32Native.FILE_READ_ATTRIBUTES,
            Kernel32Native.FILE_SHARE_READ | Kernel32Native.FILE_SHARE_WRITE | Kernel32Native.FILE_SHARE_DELETE,
            null,
            Kernel32Native.OPEN_EXISTING,
            Kernel32Native.FILE_FLAG_OPEN_REPARSE_POINT,
            0), ownsHandle: true);
        if (h.IsInvalid)
        {
            h.Dispose();
            return null;
        }
        return h;
    }

    public string FullPath(string path) => Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>A file nobody else has open. Others who open it meanwhile wait until this is disposed.</summary>
    private sealed class ExclusiveFile : IDisposable
    {
        private readonly nint _protected;

        private ExclusiveFile(nint protectedHandle)
        {
            _protected = protectedHandle;
            Handle = CfNative.CfGetWin32HandleFromProtectedHandle(protectedHandle);
        }

        public nint Handle { get; }

        public LocalStamp Stamp
        {
            get
            {
                using var h = new SafeFileHandle(Handle, ownsHandle: false);
                return new LocalStamp(RandomAccess.GetLength(h), File.GetLastWriteTimeUtc(h).Ticks);
            }
        }

        public static ExclusiveFile? Open(string full, out int hr)
        {
            hr = CfNative.CfOpenFileWithOplock(full,
                CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_EXCLUSIVE | CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_WRITE_ACCESS, out nint handle);
            if (hr < 0)
            {
                return null;
            }
            if (!CfNative.CfReferenceProtectedHandle(handle))
            {
                CfNative.CfCloseHandle(handle);
                return null;
            }
            return new ExclusiveFile(handle);
        }

        public void Dispose()
        {
            CfNative.CfReleaseProtectedHandle(_protected);
            CfNative.CfCloseHandle(_protected);
        }
    }
}
