using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Hydrant.Interop;

namespace Hydrant.Cli;

/// <summary>
/// Manages reversible Windows 11 Explorer shell integration for an active mount:
/// optional drive-letter mapping via <c>DefineDosDeviceW</c>, folder <c>desktop.ini</c> custom icons,
/// per-user <c>HKCU\...\Explorer\DriveIcons</c> branding, and <c>SHChangeNotify</c> refreshes.
/// </summary>
[SupportedOSPlatform("windows10.0.16299")]
internal sealed unsafe class ShellMountBinding : IDisposable
{
    private const string DriveIconsRoot = @"Software\Microsoft\Windows\CurrentVersion\Explorer\DriveIcons";

    private readonly string _syncRoot;
    private readonly bool _mappedDrive;
    private readonly bool _wroteDesktopIni;
    private readonly bool _wroteDriveIconsKey;
    private int _disposed;

    public string? DriveLetter { get; }
    public string? IconResource { get; }
    public string? Label { get; }

    private ShellMountBinding(
        string syncRoot,
        string? driveLetter,
        string? iconResource,
        string? label,
        bool mappedDrive,
        bool wroteDesktopIni,
        bool wroteDriveIconsKey)
    {
        _syncRoot = syncRoot;
        DriveLetter = driveLetter;
        IconResource = iconResource;
        Label = label;
        _mappedDrive = mappedDrive;
        _wroteDesktopIni = wroteDesktopIni;
        _wroteDriveIconsKey = wroteDriveIconsKey;
    }

    public static string? NormalizeDriveLetter(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        string trimmed = raw.Trim();
        if (trimmed.EndsWith('\\') || trimmed.EndsWith('/'))
        {
            trimmed = trimmed[..^1];
        }
        if (trimmed.Length == 1 && char.IsAsciiLetter(trimmed[0]))
        {
            return $"{char.ToUpperInvariant(trimmed[0])}:";
        }
        if (trimmed.Length == 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return $"{char.ToUpperInvariant(trimmed[0])}:";
        }
        throw new ArgumentException($"Invalid --drive-letter '{raw}'. Expected a single drive letter like 'H:' or 'H'.");
    }

    public static string? NormalizeIconResource(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        string trimmed = raw.Trim();
        // Allow shell resource strings like "%SystemRoot%\System32\shell32.dll,-17" or "C:\path\my.ico,0"
        int commaIdx = trimmed.LastIndexOf(',');
        string filePart = commaIdx > 0 ? trimmed[..commaIdx].Trim() : trimmed;
        string indexPart = commaIdx > 0 ? trimmed[(commaIdx + 1)..].Trim() : "0";

        if (!filePart.Contains('%', StringComparison.Ordinal))
        {
            string fullPath = Path.GetFullPath(filePart);
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException($"Custom icon file not found: '{fullPath}'.", fullPath);
            }
            filePart = fullPath;
        }

        return $"{filePart},{indexPart}";
    }

    public static ShellMountBinding? Attach(string syncRootPath, string? driveLetterRaw, string? iconRaw, string? labelRaw)
    {
        string? driveLetter = NormalizeDriveLetter(driveLetterRaw);
        string? iconResource = NormalizeIconResource(iconRaw);
        string? label = string.IsNullOrWhiteSpace(labelRaw) ? null : labelRaw.Trim();

        if (driveLetter is null && iconResource is null && label is null)
        {
            return null;
        }

        string fullRoot = Path.GetFullPath(syncRootPath).TrimEnd(Path.DirectorySeparatorChar);
        bool mappedDrive = false;
        bool wroteDesktopIni = false;
        bool wroteDriveIconsKey = false;

        try
        {
            if (iconResource is not null || label is not null)
            {
                WriteDesktopIni(fullRoot, iconResource, label);
                wroteDesktopIni = true;
                NotifyShellPath(Shell32Native.SHCNE_UPDATEDIR | Shell32Native.SHCNE_ATTRIBUTES, fullRoot);
            }

            if (driveLetter is not null)
            {
                if (IsDriveLetterInUse(driveLetter))
                {
                    throw new InvalidOperationException($"Drive letter '{driveLetter}' is already in use.");
                }

                if (!Kernel32Native.DefineDosDeviceW(0, driveLetter, fullRoot))
                {
                    int err = Marshal.GetLastPInvokeError();
                    throw new Win32Exception(err, $"DefineDosDeviceW({driveLetter} -> {fullRoot}) failed (Win32 error {err}).");
                }
                mappedDrive = true;

                if (iconResource is not null || label is not null)
                {
                    WriteDriveIconsRegistry(driveLetter[0], iconResource, label);
                    wroteDriveIconsKey = true;
                }

                NotifyShellPath(Shell32Native.SHCNE_DRIVEADD, $"{driveLetter}\\");
            }

            return new ShellMountBinding(fullRoot, driveLetter, iconResource, label, mappedDrive, wroteDesktopIni, wroteDriveIconsKey);
        }
        catch
        {
            Cleanup(fullRoot, driveLetter, mappedDrive, wroteDesktopIni, wroteDriveIconsKey);
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        Cleanup(_syncRoot, DriveLetter, _mappedDrive, _wroteDesktopIni, _wroteDriveIconsKey);
    }

    private static bool IsDriveLetterInUse(string driveLetter)
    {
        char* buf = stackalloc char[512];
        uint len = Kernel32Native.QueryDosDeviceW(driveLetter, buf, 512);
        return len > 0;
    }

    private static void WriteDesktopIni(string syncRoot, string? iconResource, string? label)
    {
        if ((iconResource is not null && (iconResource.Contains('\r') || iconResource.Contains('\n') || iconResource.Contains('['))) ||
            (label is not null && (label.Contains('\r') || label.Contains('\n') || label.Contains('['))))
        {
            throw new ArgumentException("Invalid control or INI section characters in --icon or --label.");
        }

        string iniPath = Path.Combine(syncRoot, "desktop.ini");
        if (File.Exists(iniPath))
        {
            File.SetAttributes(iniPath, FileAttributes.Normal);
        }

        var sb = new StringBuilder();
        sb.AppendLine("[.ShellClassInfo]");
        if (iconResource is not null)
        {
            sb.Append("IconResource=").AppendLine(iconResource);
        }
        if (label is not null)
        {
            sb.Append("LocalizedResourceName=").AppendLine(label);
            sb.Append("InfoTip=Hydrant Cloud Mount: ").AppendLine(label);
        }
        else
        {
            sb.AppendLine("InfoTip=Hydrant Cloud Files Mount");
        }

        File.WriteAllText(iniPath, sb.ToString(), Encoding.Unicode);
        File.SetAttributes(iniPath, FileAttributes.Hidden | FileAttributes.System);

        FileAttributes dirAttrs = File.GetAttributes(syncRoot);
        if ((dirAttrs & FileAttributes.ReadOnly) == 0)
        {
            File.SetAttributes(syncRoot, dirAttrs | FileAttributes.ReadOnly);
        }
    }

    private static void WriteDriveIconsRegistry(char letter, string? iconResource, string? label)
    {
        string baseKey = $@"{DriveIconsRoot}\{char.ToUpperInvariant(letter)}";
        if (iconResource is not null)
        {
            SetHkcuDefaultSz($@"{baseKey}\DefaultIcon", iconResource);
        }
        if (label is not null)
        {
            SetHkcuDefaultSz($@"{baseKey}\DefaultLabel", label);
        }
    }

    private static void SetHkcuDefaultSz(string subKey, string value)
    {
        int rc = Advapi32Native.RegCreateKeyExW(
            Advapi32Native.HkeyCurrentUser,
            subKey,
            0,
            null,
            Advapi32Native.REG_OPTION_NON_VOLATILE,
            Advapi32Native.KEY_WRITE,
            null,
            out nint key,
            out _);
        if (rc != Advapi32Native.ERROR_SUCCESS)
        {
            return;
        }
        try
        {
            byte[] bytes = Encoding.Unicode.GetBytes(value + '\0');
            fixed (byte* ptr = bytes)
            {
                Advapi32Native.RegSetValueExW(key, string.Empty, 0, Advapi32Native.REG_SZ, ptr, (uint)bytes.Length);
            }
        }
        finally
        {
            Advapi32Native.RegCloseKey(key);
        }
    }

    private static void NotifyShellPath(int eventId, string path)
    {
        fixed (char* ptr = path)
        {
            Shell32Native.SHChangeNotify(eventId, Shell32Native.SHCNF_PATHW | Shell32Native.SHCNF_FLUSH, ptr, null);
        }
    }

    private static void Cleanup(string syncRoot, string? driveLetter, bool mappedDrive, bool wroteDesktopIni, bool wroteDriveIconsKey)
    {
        if (wroteDriveIconsKey && driveLetter is not null)
        {
            Advapi32Native.RegDeleteTreeW(Advapi32Native.HkeyCurrentUser, $@"{DriveIconsRoot}\{char.ToUpperInvariant(driveLetter[0])}");
        }

        if (mappedDrive && driveLetter is not null)
        {
            if (!Kernel32Native.DefineDosDeviceW(
                Kernel32Native.DDD_REMOVE_DEFINITION | Kernel32Native.DDD_EXACT_MATCH_ON_REMOVE,
                driveLetter,
                syncRoot))
            {
                Kernel32Native.DefineDosDeviceW(Kernel32Native.DDD_REMOVE_DEFINITION, driveLetter, syncRoot);
            }
            NotifyShellPath(Shell32Native.SHCNE_DRIVEREMOVED, $"{driveLetter}\\");
        }

        if (wroteDesktopIni)
        {
            try
            {
                string iniPath = Path.Combine(syncRoot, "desktop.ini");
                if (File.Exists(iniPath))
                {
                    File.SetAttributes(iniPath, FileAttributes.Normal);
                    File.Delete(iniPath);
                }
                if (Directory.Exists(syncRoot))
                {
                    FileAttributes dirAttrs = File.GetAttributes(syncRoot);
                    if ((dirAttrs & FileAttributes.ReadOnly) != 0)
                    {
                        File.SetAttributes(syncRoot, dirAttrs & ~FileAttributes.ReadOnly);
                    }
                    NotifyShellPath(Shell32Native.SHCNE_UPDATEDIR | Shell32Native.SHCNE_ATTRIBUTES, syncRoot);
                }
            }
            catch
            {
                // Best-effort cleanup during unmount.
            }
        }
    }
}
