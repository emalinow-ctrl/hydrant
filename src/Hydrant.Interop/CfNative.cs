using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Hydrant.Interop;

[SupportedOSPlatform("windows10.0.16299")]
public static unsafe partial class CfNative
{
    private const string LibraryName = "cldapi.dll";

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf16)]
    public static partial int CfRegisterSyncRoot(
        string syncRootPath,
        CF_SYNC_REGISTRATION* registration,
        CF_SYNC_POLICIES* policies,
        CF_REGISTER_FLAGS registerFlags);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf16)]
    public static partial int CfUnregisterSyncRoot(string syncRootPath);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf16)]
    public static partial int CfConnectSyncRoot(
        string syncRootPath,
        CF_CALLBACK_REGISTRATION* callbackTable,
        void* callbackContext,
        CF_CONNECT_FLAGS connectFlags,
        out long connectionKey);

    [LibraryImport(LibraryName)]
    public static partial int CfDisconnectSyncRoot(long connectionKey);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf16)]
    public static partial int CfCreatePlaceholders(
        string baseDirectoryPath,
        CF_PLACEHOLDER_CREATE_INFO* placeholderArray,
        uint placeholderCount,
        CF_CREATE_FLAGS createFlags,
        out uint entriesProcessed);

    [LibraryImport(LibraryName)]
    public static partial int CfExecute(
        CF_OPERATION_INFO* opInfo,
        CF_OPERATION_PARAMETERS* opParams);

    [LibraryImport(LibraryName)]
    public static partial int CfDehydratePlaceholder(
        nint fileHandle,
        long startingOffset,
        long length,
        CF_DEHYDRATE_FLAGS dehydrateFlags,
        void* overlapped);

    [LibraryImport(LibraryName)]
    public static partial int CfHydratePlaceholder(
        nint fileHandle,
        long startingOffset,
        long length,
        CF_HYDRATE_FLAGS hydrateFlags,
        void* overlapped);

    [LibraryImport(LibraryName)]
    public static partial int CfSetPinState(
        nint fileHandle,
        CF_PIN_STATE pinState,
        CF_SET_PIN_FLAGS pinFlags,
        void* overlapped);

    [LibraryImport(LibraryName)]
    public static partial int CfGetPlaceholderInfo(
        nint fileHandle,
        CF_PLACEHOLDER_INFO_CLASS infoClass,
        void* infoBuffer,
        uint infoBufferLength,
        out uint returnedLength);

    [LibraryImport(LibraryName)]
    public static partial int CfGetPlaceholderRangeInfo(
        nint fileHandle,
        CF_PLACEHOLDER_RANGE_INFO_CLASS infoClass,
        long startingOffset,
        long length,
        void* infoBuffer,
        uint infoBufferLength,
        out uint returnedLength);

    [LibraryImport(LibraryName)]
    public static partial CF_PLACEHOLDER_STATE CfGetPlaceholderStateFromAttributeTag(
        uint fileAttributes,
        uint reparseTag);
}
