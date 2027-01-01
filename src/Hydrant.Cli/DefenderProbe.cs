using Hydrant.Core;
using Microsoft.Win32;

namespace Hydrant.Cli;

/// <summary>
/// Reads Microsoft Defender's state from the service manager and registry. It changes nothing, needs
/// no administrator rights, and starts no process, so it adds no noticeable time to a mount.
/// </summary>
internal static class DefenderProbe
{
    private const string DefenderKey = @"SOFTWARE\Microsoft\Windows Defender";
    private const string PolicyKey = @"SOFTWARE\Policies\Microsoft\Windows Defender";

    public static DefenderScanState Check(string folder)
    {
        bool on = AlignmentFilterProbe.IsServiceRunning("WinDefend") &&
                  !IsSet(DefenderKey, "PassiveMode") &&
                  !IsSet(DefenderKey + @"\Real-Time Protection", "DisableRealtimeMonitoring") &&
                  !IsSet(PolicyKey + @"\Real-Time Protection", "DisableRealtimeMonitoring");
        return DefenderScanAdvice.Classify(on, on ? ReadExclusions() : null, Path.GetFullPath(folder));
    }

    private static bool IsSet(string subKey, string valueName)
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(subKey);
            return key?.GetValue(valueName) is int value && value != 0;
        }
        catch (Exception ex) when (IsAccessProblem(ex))
        {
            return false;
        }
    }

    /// <summary>Path exclusions set locally or by policy, or null when Windows won't let us read them.</summary>
    private static List<string>? ReadExclusions()
    {
        try
        {
            var paths = new List<string>();
            foreach (string root in new[] { DefenderKey, PolicyKey })
            {
                using RegistryKey? key = Registry.LocalMachine.OpenSubKey(root + @"\Exclusions\Paths");
                if (key is not null)
                {
                    paths.AddRange(key.GetValueNames());
                }
            }
            return paths;
        }
        catch (Exception ex) when (IsAccessProblem(ex))
        {
            return null;
        }
    }

    private static bool IsAccessProblem(Exception ex) =>
        ex is System.Security.SecurityException or UnauthorizedAccessException or IOException;
}
