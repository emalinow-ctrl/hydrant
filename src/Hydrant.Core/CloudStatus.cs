namespace Hydrant.Core;

/// <summary>
/// Verified Windows Cloud Files NTSTATUS constants from ntstatus.h / Windows 11 SDK 10.0.28000.
/// </summary>
public static class CloudStatus
{
    public const int STATUS_SUCCESS = 0x00000000;
    public const int STATUS_CLOUD_FILE_SYNC_ROOT_METADATA_CORRUPT = unchecked((int)0xC000CF00);
    public const int STATUS_CLOUD_FILE_PROVIDER_NOT_RUNNING = unchecked((int)0xC000CF01);
    public const int STATUS_CLOUD_FILE_METADATA_CORRUPT = unchecked((int)0xC000CF02);
    public const int STATUS_CLOUD_FILE_NOT_IN_SYNC = unchecked((int)0xC000CF08);
    public const int STATUS_CLOUD_FILE_ALREADY_CONNECTED = unchecked((int)0xC000CF09);
    public const int STATUS_CLOUD_FILE_NOT_SUPPORTED = unchecked((int)0xC000CF0A);
    public const int STATUS_CLOUD_FILE_INVALID_REQUEST = unchecked((int)0xC000CF0B);
    public const int STATUS_CLOUD_FILE_READ_ONLY_VOLUME = unchecked((int)0xC000CF0C);
    public const int STATUS_CLOUD_FILE_VALIDATION_FAILED = unchecked((int)0xC000CF0E);
    public const int STATUS_CLOUD_FILE_AUTHENTICATION_FAILED = unchecked((int)0xC000CF0F);
    public const int STATUS_CLOUD_FILE_INSUFFICIENT_RESOURCES = unchecked((int)0xC000CF10);
    public const int STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE = unchecked((int)0xC000CF11);
    public const int STATUS_CLOUD_FILE_UNSUCCESSFUL = unchecked((int)0xC000CF12);
    public const int STATUS_CLOUD_FILE_NOT_UNDER_SYNC_ROOT = unchecked((int)0xC000CF13);
    public const int STATUS_CLOUD_FILE_IN_USE = unchecked((int)0xC000CF14);
    public const int STATUS_CLOUD_FILE_PINNED = unchecked((int)0xC000CF15);
    public const int STATUS_CLOUD_FILE_REQUEST_ABORTED = unchecked((int)0xC000CF16);
    public const int STATUS_CLOUD_FILE_ACCESS_DENIED = unchecked((int)0xC000CF18);
    public const int STATUS_CLOUD_FILE_REQUEST_CANCELED = unchecked((int)0xC000CF1B);
    public const int STATUS_CLOUD_FILE_REQUEST_TIMEOUT = unchecked((int)0xC000CF1F);
    public const int STATUS_CLOUD_FILE_DEHYDRATION_DISALLOWED = unchecked((int)0xC000CF20);
    public const int STATUS_CLOUD_FILE_HYDRATION_NOT_AVAILABLE = unchecked((int)0xC000CF22);

    /// <summary>
    /// Returns true if <paramref name="status"/> is in the STATUS_CLOUD_FILE_* NTSTATUS error range (0xC000CF00..0xC000CFFF).
    /// Non-STATUS_CLOUD_FILE_* failure codes passed to CfExecute are flattened to STATUS_CLOUD_FILE_UNSUCCESSFUL by cldflt.sys.
    /// </summary>
    public static bool IsCloudFileStatus(int status)
    {
        uint u = unchecked((uint)status);
        return u >= 0xC000CF00u && u <= 0xC000CFFFu;
    }

    public static int NormalizeFailureStatus(int status)
        => IsCloudFileStatus(status) ? status : STATUS_CLOUD_FILE_UNSUCCESSFUL;

    public static string Format(int status) => status switch
    {
        STATUS_SUCCESS => "STATUS_SUCCESS",
        STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE => "STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE",
        STATUS_CLOUD_FILE_UNSUCCESSFUL => "STATUS_CLOUD_FILE_UNSUCCESSFUL",
        STATUS_CLOUD_FILE_INVALID_REQUEST => "STATUS_CLOUD_FILE_INVALID_REQUEST",
        STATUS_CLOUD_FILE_REQUEST_CANCELED => "STATUS_CLOUD_FILE_REQUEST_CANCELED",
        STATUS_CLOUD_FILE_REQUEST_ABORTED => "STATUS_CLOUD_FILE_REQUEST_ABORTED",
        STATUS_CLOUD_FILE_VALIDATION_FAILED => "STATUS_CLOUD_FILE_VALIDATION_FAILED",
        STATUS_CLOUD_FILE_ACCESS_DENIED => "STATUS_CLOUD_FILE_ACCESS_DENIED",
        STATUS_CLOUD_FILE_DEHYDRATION_DISALLOWED => "STATUS_CLOUD_FILE_DEHYDRATION_DISALLOWED",
        STATUS_CLOUD_FILE_REQUEST_TIMEOUT => "STATUS_CLOUD_FILE_REQUEST_TIMEOUT",
        _ => $"0x{unchecked((uint)status):X8}",
    };
}
