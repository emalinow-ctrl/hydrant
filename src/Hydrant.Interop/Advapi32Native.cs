using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Hydrant.Interop;

[SupportedOSPlatform("windows")]
public static unsafe partial class Advapi32Native
{
    public static readonly nint HkeyLocalMachine = unchecked((nint)0x80000002);
    public const uint KEY_READ = 0x20019;
    public const uint KEY_WRITE = 0x20006;
    public const uint REG_OPTION_NON_VOLATILE = 0;
    public const uint REG_SZ = 1;
    public const uint REG_DWORD = 4;
    public const int ERROR_SUCCESS = 0;

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int RegOpenKeyExW(
        nint hKey,
        string lpSubKey,
        uint ulOptions,
        uint samDesired,
        out nint phkResult);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int RegCreateKeyExW(
        nint hKey,
        string lpSubKey,
        uint reserved,
        string? lpClass,
        uint dwOptions,
        uint samDesired,
        void* lpSecurityAttributes,
        out nint phkResult,
        out uint lpdwDisposition);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int RegSetValueExW(
        nint hKey,
        string lpValueName,
        uint reserved,
        uint dwType,
        byte* lpData,
        uint cbData);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int RegDeleteTreeW(nint hKey, string lpSubKey);

    [LibraryImport("advapi32.dll")]
    public static partial int RegCloseKey(nint hKey);
}
