namespace Hydrant.Core;

/// <summary>The Cloud Files hydration policy a mount registers with.</summary>
public enum HydrationPolicyKind
{
    Partial,
    Progressive,
    Full,
}

/// <summary>
/// The policy a mount will use, why, and whether ordinary reads at any byte offset are safe under it.
/// </summary>
public readonly record struct HydrationPolicyDecision(
    HydrationPolicyKind Policy,
    bool Automatic,
    bool OddOffsetReadsSafe,
    string Reason,
    string? Warning);

/// <summary>
/// Picks the hydration policy for a mount.
/// <para>
/// Stock <c>cldflt.sys</c> fails ordinary cached and overlapped reads at non-4-byte-aligned offsets
/// with Win32 327 (<c>ERROR_OFFSET_ALIGNMENT_VIOLATION</c>) or 379 (<c>ERROR_CLOUD_FILE_NOT_SUPPORTED</c>)
/// under the on-demand policies (<c>partial</c>, <c>progressive</c>) once part of the file is resident,
/// and can return wrong bytes for such reads. <c>full</c> does not have the problem, and neither do
/// on-demand policies with <c>hydrantflt.sys</c> attached above <c>cldflt.sys</c>.
/// </para>
/// <para>
/// So <c>--policy auto</c>, the default, uses <c>partial</c> only while <c>hydrantflt.sys</c> is running,
/// and <c>full</c> otherwise. An explicit on-demand policy is honoured, with a warning when the
/// filter is not running.
/// </para>
/// </summary>
public static class HydrationPolicyChoice
{
    public const string AutoOptionValue = "auto";
    public const string AlignmentFilterServiceName = "hydrantflt";

    public static HydrationPolicyDecision Resolve(string? option, bool alignmentFilterRunning)
    {
        string value = string.IsNullOrWhiteSpace(option) ? AutoOptionValue : option.Trim().ToLowerInvariant();
        switch (value)
        {
            case AutoOptionValue:
                return alignmentFilterRunning
                    ? new HydrationPolicyDecision(
                        HydrationPolicyKind.Partial,
                        Automatic: true,
                        OddOffsetReadsSafe: true,
                        Reason: "hydrantflt.sys is running, so on-demand partial hydration is safe at any read offset",
                        Warning: null)
                    : new HydrationPolicyDecision(
                        HydrationPolicyKind.Full,
                        Automatic: true,
                        OddOffsetReadsSafe: true,
                        Reason: "hydrantflt.sys is not running, so full hydration keeps odd-offset reads from failing with Win32 327 or 379. " +
                                "Pass --policy partial for on-demand ranges if every reader uses 4-byte-aligned offsets",
                        Warning: null);

            case "full":
                return new HydrationPolicyDecision(HydrationPolicyKind.Full, false, true, "--policy full", null);

            case "partial":
            case "progressive":
                var kind = value == "partial" ? HydrationPolicyKind.Partial : HydrationPolicyKind.Progressive;
                return alignmentFilterRunning
                    ? new HydrationPolicyDecision(kind, false, true, $"--policy {value} with hydrantflt.sys running", null)
                    : new HydrationPolicyDecision(
                        kind,
                        Automatic: false,
                        OddOffsetReadsSafe: false,
                        Reason: $"--policy {value}",
                        Warning: $"--policy {value} without hydrantflt.sys: reads at offsets that are not a multiple of 4 can fail with " +
                                 "Win32 327 or 379, or return wrong bytes, once part of a file is on disk. " +
                                 "Use --policy auto (the default) or --policy full, or load drivers/hydrantflt.");

            default:
                throw new ArgumentException($"Unknown policy: {option}. Use auto, full, partial or progressive.");
        }
    }
}
