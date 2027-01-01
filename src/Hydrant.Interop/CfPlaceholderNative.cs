using System.Runtime.InteropServices;

namespace Hydrant.Interop;

[Flags]
public enum CF_OPEN_FILE_FLAGS : uint
{
    CF_OPEN_FILE_FLAG_NONE = 0x00000000,
    CF_OPEN_FILE_FLAG_EXCLUSIVE = 0x00000001,
    CF_OPEN_FILE_FLAG_WRITE_ACCESS = 0x00000002,
    CF_OPEN_FILE_FLAG_DELETE_ACCESS = 0x00000004,
    CF_OPEN_FILE_FLAG_FOREGROUND = 0x00000008,
}

[Flags]
public enum CF_UPDATE_FLAGS : uint
{
    CF_UPDATE_FLAG_NONE = 0x00000000,
    CF_UPDATE_FLAG_VERIFY_IN_SYNC = 0x00000001,
    CF_UPDATE_FLAG_MARK_IN_SYNC = 0x00000002,
    CF_UPDATE_FLAG_DEHYDRATE = 0x00000004,
}

[Flags]
public enum CF_CONVERT_FLAGS : uint
{
    CF_CONVERT_FLAG_NONE = 0x00000000,
    CF_CONVERT_FLAG_MARK_IN_SYNC = 0x00000001,
}

/// <summary>Calls that change an existing file's placeholder state, used by two-way sync.</summary>
public static unsafe partial class CfNative
{
    /// <summary>
    /// Opens a file so that another opener makes this handle give way instead of failing. With EXCLUSIVE it fails
    /// while anyone else has the file open or mapped for writing.
    /// </summary>
    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf16)]
    public static partial int CfOpenFileWithOplock(string filePath, CF_OPEN_FILE_FLAGS flags, out nint protectedHandle);

    [LibraryImport(LibraryName)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool CfReferenceProtectedHandle(nint protectedHandle);

    [LibraryImport(LibraryName)]
    public static partial nint CfGetWin32HandleFromProtectedHandle(nint protectedHandle);

    [LibraryImport(LibraryName)]
    public static partial void CfReleaseProtectedHandle(nint protectedHandle);

    [LibraryImport(LibraryName)]
    public static partial void CfCloseHandle(nint protectedHandle);

    [LibraryImport(LibraryName)]
    public static partial int CfUpdatePlaceholder(
        nint fileHandle,
        CF_FS_METADATA* fsMetadata,
        void* fileIdentity,
        uint fileIdentityLength,
        CF_FILE_RANGE* dehydrateRangeArray,
        uint dehydrateRangeCount,
        CF_UPDATE_FLAGS updateFlags,
        long* updateUsn,
        void* overlapped);

    [LibraryImport(LibraryName)]
    public static partial int CfConvertToPlaceholder(
        nint fileHandle,
        void* fileIdentity,
        uint fileIdentityLength,
        CF_CONVERT_FLAGS convertFlags,
        long* convertUsn,
        void* overlapped);
}

public static unsafe partial class Kernel32Native
{
    public const uint FSCTL_READ_FILE_USN_DATA = 0x000900EB;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeviceIoControl(
        nint hDevice,
        uint dwIoControlCode,
        void* lpInBuffer,
        uint nInBufferSize,
        void* lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        NATIVE_OVERLAPPED* lpOverlapped);
}
