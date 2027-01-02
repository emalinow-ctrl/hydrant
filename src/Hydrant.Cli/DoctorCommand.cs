using System.Diagnostics;
using System.Runtime.Versioning;
using Hydrant.Core;
using Microsoft.Win32;

namespace Hydrant.Cli;

/// <summary>
/// Environment diagnostics (<c>hydrant doctor [path]</c>) verifying Windows version,
/// NTFS filesystem, cldapi.dll / cldflt.sys, LongPathsEnabled, experimental hydrantflt.sys, Defender scanning,
/// and optional benchmark tooling.
/// </summary>
[SupportedOSPlatform("windows10.0.16299")]
internal static class DoctorCommand
{
    public static int Run(string[] args)
    {
        string targetPath = args.Length > 0 ? Path.GetFullPath(args[0]) : Environment.CurrentDirectory;
        int failures = 0;

        Console.WriteLine($"Hydrant {Program.VersionString} — Environment Doctor");
        Console.WriteLine($"Target path: {targetPath}");
        Console.WriteLine();

        // 1. OS version
        Version osVer = Environment.OSVersion.Version;
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299))
        {
            Pass($"Windows {osVer} (Cloud Files API supported; requires 10.0.16299+)");
        }
        else
        {
            Fail($"Windows {osVer} is too old. Cloud Files API requires Windows 10 1709 (10.0.16299) or Windows 11.");
            failures++;
        }

        // 2. Target drive filesystem (NTFS required) + free space
        try
        {
            string? root = Path.GetPathRoot(targetPath);
            if (!string.IsNullOrEmpty(root))
            {
                var drive = new DriveInfo(root);
                if (string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                {
                    double freeGb = drive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                    Pass($"Drive {drive.Name} is NTFS ({freeGb:F1} GB free)");
                }
                else
                {
                    Fail($"Drive {drive.Name} is {drive.DriveFormat}. Cloud Files sync roots require NTFS.");
                    failures++;
                }
            }
        }
        catch (Exception ex)
        {
            Warn($"Could not inspect drive for '{targetPath}': {ex.Message}");
        }

        // 3. cldapi.dll presence
        string cldApiPath = Path.Combine(Environment.SystemDirectory, "cldapi.dll");
        if (File.Exists(cldApiPath))
        {
            Pass($"cldapi.dll found ({cldApiPath})");
        }
        else
        {
            Fail($"cldapi.dll not found in {Environment.SystemDirectory}.");
            failures++;
        }

        // 4. CldFlt service registration + driver version
        int? cldFltStart = ReadRegDword(@"SYSTEM\CurrentControlSet\Services\CldFlt", "Start");
        string cldFltPath = Path.Combine(Environment.SystemDirectory, "drivers", "cldflt.sys");
        string cldFltVer = File.Exists(cldFltPath)
            ? (FileVersionInfo.GetVersionInfo(cldFltPath).FileVersion ?? "unknown")
            : "missing";
        if (cldFltStart is not null && cldFltStart != 4)
        {
            Pass($"cldflt.sys kernel filter registered (Start={cldFltStart}, version={cldFltVer})");
        }
        else if (cldFltStart == 4)
        {
            Fail("cldflt.sys service is disabled (Start=4). Re-enable it to mount Cloud Files sync roots.");
            failures++;
        }
        else
        {
            Warn("Could not read HKLM\\SYSTEM\\CurrentControlSet\\Services\\CldFlt.");
        }

        // 5. LongPathsEnabled (recommended for deep remote trees)
        int? longPaths = ReadRegDword(@"SYSTEM\CurrentControlSet\Control\FileSystem", "LongPathsEnabled");
        if (longPaths == 1)
        {
            Pass("Win32 LongPathsEnabled = 1");
        }
        else
        {
            Warn("Win32 LongPathsEnabled is not enabled (deep HuggingFace/archive trees may hit MAX_PATH).");
        }

        // 6. Optional experimental hydrantflt.sys minifilter
        int? hydrantFltStart = ReadRegDword(@"SYSTEM\CurrentControlSet\Services\hydrantflt", "Start");
        if (AlignmentFilterProbe.IsRunning())
        {
            Pass("Experimental hydrantflt.sys minifilter is running (it removes Win32 327 and 379 under --policy partial --unsafe-on-demand, but --policy auto still uses full hydration)");
        }
        else if (hydrantFltStart is not null && hydrantFltStart != 4)
        {
            Info("Experimental hydrantflt.sys is installed but not running (start it with 'fltmc load hydrantflt'). --policy auto uses full hydration either way.");
        }
        else
        {
            Info("Experimental hydrantflt.sys not installed (not required). --policy auto uses full hydration, so reads never fail with Win32 327 or return wrong bytes.");
        }

        // 7. Microsoft Defender scanning the target folder
        DefenderScanState defender = DefenderProbe.Check(targetPath);
        string? defenderWarning = DefenderScanAdvice.DoctorWarning(defender);
        if (defenderWarning is not null)
        {
            Warn(defenderWarning);
        }
        else
        {
            Pass(defender == DefenderScanState.Excluded
                ? "Microsoft Defender excludes this folder, so opening a file won't download all of it"
                : "Microsoft Defender real-time protection is off, so it won't download whole files on open");
        }

        // 8. Optional rclone (for benchmarks)
        string? rcloneOnPath = FindOnPath("rclone.exe");
        if (rcloneOnPath is not null)
        {
            Pass($"rclone found on PATH ({rcloneOnPath}) — ready for scripts/bench/compare.ps1");
        }
        else
        {
            Info("rclone not on PATH (optional — only needed to run scripts/bench/compare.ps1).");
        }

        Console.WriteLine();
        if (failures == 0)
        {
            Console.WriteLine(defenderWarning is null
                ? "Result: READY — all required Cloud Files checks passed."
                : "Result: READY — all required Cloud Files checks passed, but see the Microsoft Defender warning above.");
            return 0;
        }

        Console.Error.WriteLine($"Result: {failures} required check(s) failed.");
        return 1;
    }

    private static int? ReadRegDword(string subKey, string valueName)
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(subKey);
            object? val = key?.GetValue(valueName);
            return val is int i ? i : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? FindOnPath(string exeName)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
        {
            return null;
        }
        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim(), exeName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
            }
        }
        return null;
    }

    private static void Pass(string msg) => Console.WriteLine($"  [PASS] {msg}");
    private static void Warn(string msg) => Console.WriteLine($"  [WARN] {msg}");
    private static void Info(string msg) => Console.WriteLine($"  [INFO] {msg}");
    private static void Fail(string msg) => Console.Error.WriteLine($"  [FAIL] {msg}");
}
