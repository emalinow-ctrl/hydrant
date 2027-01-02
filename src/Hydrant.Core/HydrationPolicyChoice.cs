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
/// Under the on-demand policies (<c>partial</c>, <c>progressive</c>) stock <c>cldflt.sys</c> fails ordinary
/// cached and overlapped reads at non-4-byte-aligned offsets with Win32 327 (<c>ERROR_OFFSET_ALIGNMENT_VIOLATION</c>)
/// or 379 (<c>ERROR_CLOUD_FILE_NOT_SUPPORTED</c>) once part of a file is resident, and can return zero-filled
/// pages in place of real data with no error at all. <c>full</c> has neither problem.
/// </para>
/// <para>
/// So <c>--policy auto</c>, the default, always uses <c>full</c>. <c>partial</c> and <c>progressive</c> are refused
/// unless the caller also passes <see cref="UnsafeOnDemandFlag"/>, and then they print a warning.
/// </para>
/// </summary>
public static class HydrationPolicyChoice
{
    public const string AutoOptionValue = "auto";
    public const string AlignmentFilterServiceName = "hydrantflt";
    public const string UnsafeOnDemandFlag = "--unsafe-on-demand";

    public static HydrationPolicyDecision Resolve(string? option, bool alignmentFilterRunning, bool unsafeOnDemandAllowed = false)
    {
        string value = string.IsNullOrWhiteSpace(option) ? AutoOptionValue : option.Trim().ToLowerInvariant();
        switch (value)
        {
            case AutoOptionValue:
                return new HydrationPolicyDecision(
                    HydrationPolicyKind.Full,
                    Automatic: true,
                    OddOffsetReadsSafe: true,
                    Reason: "the only policy that never returns wrong bytes or Win32 327 or 379",
                    Warning: null);

            case "full":
                return new HydrationPolicyDecision(HydrationPolicyKind.Full, false, true, "--policy full", null);

            case "partial":
            case "progressive":
                var kind = value == "partial" ? HydrationPolicyKind.Partial : HydrationPolicyKind.Progressive;
                if (!unsafeOnDemandAllowed)
                {
                    throw new ArgumentException(
                        $"--policy {value} can return zero-filled data in place of real bytes, or fail reads with Win32 327 or 379. " +
                        $"Use --policy full (the default), or add {UnsafeOnDemandFlag} to accept that risk.");
                }

                string filterNote = alignmentFilterRunning
                    ? " hydrantflt.sys is running, which removes the odd-offset errors, but it is experimental and does not make these policies safe."
                    : string.Empty;
                return new HydrationPolicyDecision(
                    kind,
                    Automatic: false,
                    OddOffsetReadsSafe: false,
                    Reason: $"--policy {value} {UnsafeOnDemandFlag}",
                    Warning: $"--policy {value} is unsafe: reads can come back as zeros in place of real bytes, or fail with Win32 327 or 379, " +
                             "once part of a file is on disk." + filterNote);

            default:
                throw new ArgumentException($"Unknown policy: {option}. Use auto, full, partial or progressive.");
        }
    }
}
