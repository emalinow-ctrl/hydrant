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
/// The current scan state of a mounted folder, checked again at most once a second. Defender can turn
/// itself back on, and an exclusion can be added or removed, while the folder is mounted.
/// </summary>
public sealed class DefenderScanWatch(Func<DefenderScanState> check, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _sync = new();
    private DefenderScanState _state;
    private long _checkedAt;
    private bool _checked;

    public DefenderScanState State
    {
        get
        {
            lock (_sync)
            {
                if (!_checked || _time.GetElapsedTime(_checkedAt) >= TimeSpan.FromSeconds(1))
                {
                    _state = check();
                    _checkedAt = _time.GetTimestamp();
                    _checked = true;
                }
                return _state;
            }
        }
    }

    /// <summary>True when Defender scans the folder, or when that can't be ruled out.</summary>
    public bool MayScan => State is DefenderScanState.Scanned or DefenderScanState.ScannedUnlessExcluded;
}

/// <summary>
/// Explains what Defender's on-open scan does to a mount. The scan reads the whole placeholder, so
/// opening a file downloads all of it and keeps it on disk, even with <c>--streaming</c>. See
/// "With Microsoft Defender on" in BENCHMARKS.md for the measurements.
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
    public static string? MountWarning(DefenderScanState state, bool streaming, bool forceStreaming, HydrationPolicyDecision policy)
    {
        if (state is DefenderScanState.Off or DefenderScanState.Excluded)
        {
            return null;
        }

        string effect = forceStreaming
            ? "With --force-streaming, opening a file can then hang for 60 seconds or more. Use --streaming to avoid that."
            : streaming
            ? "While it does, --streaming has no effect: opening a file downloads all of it and keeps it on disk." +
              (state == DefenderScanState.ScannedUnlessExcluded ? " If the folder is excluded, pass --force-streaming to stream anyway." : "")
            : "Opening a file will download all of it, even if the program reads only a small part.";
        return $"{Subject(state)} {effect} {ExclusionRisk(policy.OddOffsetReadsSafe)}";
    }

    /// <summary>The warning for <c>hydrant doctor</c>, which doesn't know the mount options, or null.</summary>
    public static string? DoctorWarning(DefenderScanState state) =>
        state is DefenderScanState.Off or DefenderScanState.Excluded
            ? null
            : $"{Subject(state)} Opening a file on a mount here will download all of it and keep it on disk, even with --streaming. {ExclusionRisk(false)}";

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
