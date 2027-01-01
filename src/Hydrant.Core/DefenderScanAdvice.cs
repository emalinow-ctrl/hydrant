using System.IO.Enumeration;

namespace Hydrant.Core;

/// <summary>Whether Microsoft Defender scans files in a folder as they are opened.</summary>
public enum DefenderScanState
{
    /// <summary>Defender is stopped, passive, or has real-time protection off.</summary>
    Off,

    /// <summary>Real-time protection is on, and the folder is excluded from it.</summary>
    Excluded,

    /// <summary>Real-time protection is on, and the folder is not excluded.</summary>
    Scanned,

    /// <summary>Real-time protection is on, but only an administrator can read the exclusions.</summary>
    ScannedUnlessExcluded,
}

/// <summary>
/// Explains what Defender's on-open scan does to a mount. The scan reads the whole placeholder, so
/// opening a file downloads all of it, and with <c>--streaming</c> the open stalls for 60 seconds or
/// more. See "With Microsoft Defender on" in BENCHMARKS.md for the measurements.
/// </summary>
public static class DefenderScanAdvice
{
    /// <param name="excludedPaths">Defender's path exclusions, or null when they could not be read.</param>
    public static DefenderScanState Classify(bool realTimeProtectionOn, IEnumerable<string>? excludedPaths, string folder)
    {
        if (!realTimeProtectionOn)
        {
            return DefenderScanState.Off;
        }
        if (excludedPaths is null)
        {
            return DefenderScanState.ScannedUnlessExcluded;
        }
        return excludedPaths.Any(e => Covers(e, folder)) ? DefenderScanState.Excluded : DefenderScanState.Scanned;
    }

    /// <summary>The warning for a mount, or null when Defender won't scan it.</summary>
    public static string? MountWarning(DefenderScanState state, bool streaming, HydrationPolicyDecision policy)
    {
        if (state is DefenderScanState.Off or DefenderScanState.Excluded)
        {
            return null;
        }

        string effect = streaming
            ? "With --streaming, opening a file can hang for 60 seconds or more. Mount without --streaming to avoid that; opening a file will then download all of it."
            : "Opening a file will download all of it, even if the program reads only a small part.";
        return $"{Subject(state)} {effect} {ExclusionRisk(policy.OddOffsetReadsSafe)}";
    }

    /// <summary>The warning for <c>hydrant doctor</c>, which doesn't know the mount options, or null.</summary>
    public static string? DoctorWarning(DefenderScanState state) =>
        state is DefenderScanState.Off or DefenderScanState.Excluded
            ? null
            : $"{Subject(state)} Opening a file on a mount here will download all of it, and with --streaming the open can hang for 60 seconds or more. {ExclusionRisk(false)}";

    private static string Subject(DefenderScanState state) =>
        state == DefenderScanState.Scanned
            ? "Microsoft Defender scans files in this folder when they are opened."
            : "Microsoft Defender scans files when they are opened, unless this folder is excluded (only an administrator can check that).";

    private static string ExclusionRisk(bool oddOffsetReadsSafe) =>
        "A Defender exclusion for the folder avoids this, but its files are then not scanned" +
        (oddOffsetReadsSafe
            ? "."
            : ", and --policy partial or progressive without hydrantflt.sys can then return wrong bytes for reads at odd offsets.");

    /// <summary>
    /// True when a Defender exclusion covers the folder: the same folder or a parent, where <c>*</c>
    /// and <c>?</c> match within one folder name. Entries with environment variables never match,
    /// because Defender expands them as the system account and this process can't.
    /// </summary>
    internal static bool Covers(string exclusion, string folder)
    {
        if (string.IsNullOrWhiteSpace(exclusion) || exclusion.Contains('%'))
        {
            return false;
        }
        string[] want = Split(exclusion);
        string[] have = Split(folder);
        if (want.Length == 0 || want.Length > have.Length)
        {
            return false;
        }
        for (int i = 0; i < want.Length; i++)
        {
            if (!FileSystemName.MatchesSimpleExpression(want[i], have[i], ignoreCase: true))
            {
                return false;
            }
        }
        return true;
    }

    private static string[] Split(string path) =>
        path.Trim().Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
}
