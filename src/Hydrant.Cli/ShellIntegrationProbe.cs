using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Hydrant.Interop;

namespace Hydrant.Cli;

/// <summary>
/// Day-1 Windows 11 Explorer shell integration spike:
/// probes package identity (Sparse MSIX), SyncRootManager registry presence, and reversible HKLM registration.
/// </summary>
[SupportedOSPlatform("windows10.0.16299")]
internal static unsafe class ShellIntegrationProbe
{
    private const string SyncRootManagerBase = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager";
    private const string SyncRootId = "Hydrant!Local!Default";
    private static readonly string SyncRootKeyPath = $@"{SyncRootManagerBase}\{SyncRootId}";

    public static int Run(string syncRootPath, string mode)
    {
        string full = Path.GetFullPath(syncRootPath);
        return mode.ToLowerInvariant() switch
        {
            "check" => Check(full),
            "register-registry" => RegisterRegistry(full),
            "unregister-registry" => UnregisterRegistry(),
            _ => UnknownMode(mode),
        };
    }

    private static int UnknownMode(string mode)
    {
        Console.Error.WriteLine($"Unknown shell-probe mode: {mode}. Use check | register-registry | unregister-registry.");
        return 1;
    }

    private static int Check(string syncRootPath)
    {
        const int AppModelErrorNoPackage = 15700;
        uint len = 0;
        int pkgRc = Kernel32Native.GetCurrentPackageFullName(ref len, null);
        bool hasIdentity = pkgRc != AppModelErrorNoPackage;

        Console.WriteLine($"Sync root:          {syncRootPath}");
        Console.WriteLine($"MSIX pkg identity:  {(hasIdentity ? "PRESENT (sparse/packaged)" : "ABSENT (unpackaged)")}");

        int regRc = Advapi32Native.RegOpenKeyExW(
            Advapi32Native.HkeyLocalMachine,
            SyncRootKeyPath,
            0,
            Advapi32Native.KEY_READ,
            out nint key);
        if (regRc == Advapi32Native.ERROR_SUCCESS)
        {
            Advapi32Native.RegCloseKey(key);
            Console.WriteLine($@"SyncRootManager HKLM\{SyncRootKeyPath}: PRESENT");
        }
        else
        {
            Console.WriteLine($@"SyncRootManager HKLM\{SyncRootKeyPath}: ABSENT (rc={regRc})");
        }

        Console.WriteLine();
        Console.WriteLine("Explorer integration paths:");
        Console.WriteLine("  1. Sparse MSIX (recommended): run packaging\\register-sparse.ps1, then relaunch hydrant.");
        Console.WriteLine("  2. HKLM Registry fallback (requires Admin): hydrant shell-probe <syncRoot> --mode register-registry");
        Console.WriteLine("  3. Unpackaged cfapi only: cldflt.sys placeholders + attrib + hydrant torture all work without Explorer icons.");
        return 0;
    }

    private static int RegisterRegistry(string syncRootPath)
    {
        string sid = GetCurrentUserSid();
        int rc = Advapi32Native.RegCreateKeyExW(
            Advapi32Native.HkeyLocalMachine,
            SyncRootKeyPath,
            0,
            null,
            Advapi32Native.REG_OPTION_NON_VOLATILE,
            Advapi32Native.KEY_WRITE,
            null,
            out nint key,
            out _);

        if (rc != Advapi32Native.ERROR_SUCCESS)
        {
            Console.Error.WriteLine($"RegCreateKeyExW failed (rc={rc}). Re-run from an elevated PowerShell prompt.");
            return 1;
        }

        try
        {
            SetSz(key, "DisplayNameResource", "Hydrant");
            SetSz(key, "IconResource", @"%SystemRoot%\System32\shell32.dll,-17");
            SetDword(key, "Flags", 34u); // Hydration + Dehydration + Pinning shell flags (Q&A 934208)

            int subRc = Advapi32Native.RegCreateKeyExW(
                key,
                "UserSyncRoots",
                0,
                null,
                Advapi32Native.REG_OPTION_NON_VOLATILE,
                Advapi32Native.KEY_WRITE,
                null,
                out nint userRootsKey,
                out _);
            if (subRc != Advapi32Native.ERROR_SUCCESS)
            {
                Console.Error.WriteLine($"RegCreateKeyExW(UserSyncRoots) failed (rc={subRc}).");
                return 1;
            }
            try
            {
                SetSz(userRootsKey, sid, syncRootPath);
            }
            finally
            {
                Advapi32Native.RegCloseKey(userRootsKey);
            }
        }
        finally
        {
            Advapi32Native.RegCloseKey(key);
        }

        Console.WriteLine($@"Registered HKLM\{SyncRootKeyPath} -> {sid} = {syncRootPath}.");
        Console.WriteLine("Restart Explorer or open a new File Explorer window to verify cloud status icons and context menus.");
        Console.WriteLine("To revert cleanly: hydrant shell-probe <syncRoot> --mode unregister-registry");
        return 0;
    }

    private static int UnregisterRegistry()
    {
        int rc = Advapi32Native.RegDeleteTreeW(Advapi32Native.HkeyLocalMachine, SyncRootKeyPath);
        if (rc != Advapi32Native.ERROR_SUCCESS)
        {
            Console.Error.WriteLine($@"RegDeleteTreeW(HKLM\{SyncRootKeyPath}) returned rc={rc}.");
            return 1;
        }
        Console.WriteLine($@"Removed HKLM\{SyncRootKeyPath}.");
        return 0;
    }

    private static void SetSz(nint key, string name, string value)
    {
        byte[] bytes = Encoding.Unicode.GetBytes(value + '\0');
        fixed (byte* ptr = bytes)
        {
            int rc = Advapi32Native.RegSetValueExW(key, name, 0, Advapi32Native.REG_SZ, ptr, (uint)bytes.Length);
            if (rc != Advapi32Native.ERROR_SUCCESS)
            {
                throw new InvalidOperationException($"RegSetValueExW({name}) failed: rc={rc}");
            }
        }
    }

    private static void SetDword(nint key, string name, uint value)
    {
        byte* ptr = (byte*)&value;
        int rc = Advapi32Native.RegSetValueExW(key, name, 0, Advapi32Native.REG_DWORD, ptr, sizeof(uint));
        if (rc != Advapi32Native.ERROR_SUCCESS)
        {
            throw new InvalidOperationException($"RegSetValueExW({name}) failed: rc={rc}");
        }
    }

    private static string GetCurrentUserSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? Environment.UserName;
    }
}
