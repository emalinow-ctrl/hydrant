using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Hydrant.Interop;

[StructLayout(LayoutKind.Sequential)]
public struct WIN32_FIND_DATAW
{
    public uint dwFileAttributes;
    public ulong ftCreationTime;
    public ulong ftLastAccessTime;
    public ulong ftLastWriteTime;
    public uint nFileSizeHigh;
    public uint nFileSizeLow;
    public uint dwReserved0; // ReparseTag when FILE_ATTRIBUTE_REPARSE_POINT is set
    public uint dwReserved1;
    public unsafe fixed char cFileName[260];
    public unsafe fixed char cAlternateFileName[14];
}

[StructLayout(LayoutKind.Sequential)]
public struct NATIVE_OVERLAPPED
{
    public nuint Internal;
    public nuint InternalHigh;
    public uint OffsetLow;
    public uint OffsetHigh;
    public nint EventHandle;
}

/// <summary>FILE_ID_DESCRIPTOR with Type = FileIdType (0), a 64-bit NTFS file ID.</summary>
[StructLayout(LayoutKind.Explicit, Size = 24)]
public struct FILE_ID_DESCRIPTOR
{
    [FieldOffset(0)] public uint Size;
    [FieldOffset(4)] public int Type;
    [FieldOffset(8)] public long FileId;
}

[SupportedOSPlatform("windows")]
public static unsafe partial class Kernel32Native
{
    public const uint GENERIC_READ = 0x80000000;
    public const uint FILE_READ_ATTRIBUTES = 0x0080;
    public const uint FILE_SHARE_READ = 0x00000001;
    public const uint FILE_SHARE_WRITE = 0x00000002;
    public const uint FILE_SHARE_DELETE = 0x00000004;
    public const uint OPEN_EXISTING = 3;
    public const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    public const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    public const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;

    public const uint FILE_ATTRIBUTE_SPARSE_FILE = 0x00000200;
    public const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400;
    public const uint FILE_ATTRIBUTE_OFFLINE = 0x00001000;
    public const uint FILE_ATTRIBUTE_RECALL_ON_OPEN = 0x00040000;
    public const uint FILE_ATTRIBUTE_PINNED = 0x00080000;
    public const uint FILE_ATTRIBUTE_UNPINNED = 0x00100000;
    public const uint FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS = 0x00400000;

    public const uint IO_REPARSE_TAG_CLOUD = 0x9000001A;
    public const uint IO_REPARSE_TAG_CLOUD_MASK = 0x0000F000;

    public const uint ERROR_IO_PENDING = 997;
    public const uint ERROR_OPERATION_ABORTED = 995;
    public const uint ERROR_NOT_FOUND = 1168;
    public const uint INVALID_FILE_SIZE = 0xFFFFFFFF;
    public const uint WAIT_OBJECT_0 = 0;
    public const uint INFINITE = 0xFFFFFFFF;

    public const uint DDD_RAW_TARGET_PATH = 0x00000001;
    public const uint DDD_REMOVE_DEFINITION = 0x00000002;
    public const uint DDD_EXACT_MATCH_ON_REMOVE = 0x00000004;
    public const uint DDD_NO_BROADCAST_SYSTEM = 0x00000008;

    public static readonly nint InvalidHandleValue = new(-1);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial nint CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        void* lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nint hTemplateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint OpenFileById(
        nint hVolumeHint,
        FILE_ID_DESCRIPTOR* lpFileId,
        uint dwDesiredAccess,
        uint dwShareMode,
        void* lpSecurityAttributes,
        uint dwFlagsAndAttributes);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ReadFile(
        nint hFile,
        void* lpBuffer,
        uint nNumberOfBytesToRead,
        out uint lpNumberOfBytesRead,
        NATIVE_OVERLAPPED* lpOverlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CancelIoEx(nint hFile, NATIVE_OVERLAPPED* lpOverlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetOverlappedResult(
        nint hFile,
        NATIVE_OVERLAPPED* lpOverlapped,
        out uint lpNumberOfBytesTransferred,
        [MarshalAs(UnmanagedType.Bool)] bool bWait);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseHandle(nint hObject);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint CreateEventW(
        void* lpEventAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bManualReset,
        [MarshalAs(UnmanagedType.Bool)] bool bInitialState,
        void* lpName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial uint GetCompressedFileSizeW(string lpFileName, out uint lpFileSizeHigh);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial nint FindFirstFileW(string lpFileName, out WIN32_FIND_DATAW lpFindFileData);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FindClose(nint hFindFile);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial int GetCurrentPackageFullName(ref uint packageFullNameLength, char* packageFullName);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DefineDosDeviceW(uint dwFlags, string lpDeviceName, string? lpTargetPath);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial uint QueryDosDeviceW(string lpDeviceName, char* lpTargetPath, uint ucchMax);

    public static bool IsCloudReparseTag(uint tag) => (tag & ~IO_REPARSE_TAG_CLOUD_MASK) == IO_REPARSE_TAG_CLOUD;
}
