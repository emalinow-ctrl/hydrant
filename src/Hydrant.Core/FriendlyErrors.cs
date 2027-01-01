namespace Hydrant.Core;

/// <summary>
/// Translates common Cloud Files API / Win32 HRESULTs into one plain-English explanation,
/// an actionable fix, and a link to the matching trap in docs/cldflt-field-guide.md.
/// </summary>
public static class FriendlyErrors
{
    public const string FieldGuideUrl = "https://github.com/emalinow-ctrl/hydrant/blob/main/docs/cldflt-field-guide.md";

    public static string? Explain(int hresult)
    {
        uint hr = unchecked((uint)hresult);
        return hr switch
        {
            0x80070147 => $"Win32 327 (ERROR_OFFSET_ALIGNMENT_VIOLATION): cldflt.sys rejected a non-4-byte-aligned read straddling a resident 4 KB boundary on an on-demand placeholder. Mount with --policy auto (the default) or --policy full, or load experimental drivers/hydrantflt to keep on-demand policies. See {FieldGuideUrl}#trap-7-cf_hydration_policy_partial-and-unaligned-reads-win32-327--379",
            0x8007017B => $"Win32 379 (ERROR_CLOUD_FILE_NOT_SUPPORTED): cldflt.sys rejected this operation on an on-demand placeholder (often an overlapped unaligned read). Mount with --policy auto (the default) or --policy full, or load experimental drivers/hydrantflt to keep on-demand policies. See {FieldGuideUrl}#trap-7-cf_hydration_policy_partial-and-unaligned-reads-win32-327--379",
            0x8007017C => $"Win32 380 (ERROR_CLOUD_FILE_INVALID_REQUEST): Invalid Cloud Files request or unaligned 4 KB / ParamSize transfer. Run 'hydrant --dump-abi' if developing against Hydrant.Interop. See {FieldGuideUrl}#trap-1-cf_operation_parametersparamsize-is-40-not-sizeofcf_operation_parameters-48",
            0x80070179 => $"Win32 377 (ERROR_CLOUD_FILE_NOT_IN_SYNC): The remote file changed (ETag mismatch) or the placeholder is out of sync. Remount or dehydrate and re-read.",
            0x80070184 => $"Win32 388 (ERROR_CLOUD_FILE_NETWORK_UNAVAILABLE): The remote HTTP/S3 server could not be reached or returned a 5xx/429 error. Check network connectivity and retry.",
            0x8007018B => $"Win32 395 (ERROR_CLOUD_FILE_ACCESS_DENIED): Either the remote server rejected credentials (HTTP 401/403), or the file was read from an SSH key logon or a background logon such as a scheduled task without a stored password. Check --token or S3 access keys, or read the file from a desktop session.",
            0x800701AA => $"Win32 426 (ERROR_CLOUD_FILE_REQUEST_TIMEOUT): A hydration request timed out after 60 seconds because the provider did not complete or fail CfExecute in time.",
            0x80070166 => $"Win32 358 (ERROR_CLOUD_FILE_SYNC_ROOT_METADATA_CORRUPT): Sync root metadata is corrupted. Run 'hydrant unmount <syncRootPath>' and mount again.",
            0x80070032 => "Win32 50 (ERROR_NOT_SUPPORTED): Cloud Files sync roots require a local NTFS volume. Choose a sync root folder on an NTFS drive (run 'hydrant doctor <path>' to verify).",
            0x80070005 => "Win32 5 (ERROR_ACCESS_DENIED): Access denied creating or registering the sync root. Choose a user-writable NTFS directory (for example under %USERPROFILE%).",
            _ => null,
        };
    }

    public static string FormatException(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        string? hint = Explain(ex.HResult);
        if (hint is null && ex.InnerException is not null)
        {
            hint = Explain(ex.InnerException.HResult);
        }
        return hint is not null
            ? $"{ex.Message}{Environment.NewLine}Hint: {hint}"
            : ex.Message;
    }
}
