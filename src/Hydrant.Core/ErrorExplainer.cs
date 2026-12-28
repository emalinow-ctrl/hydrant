using System.Globalization;
using System.Text.RegularExpressions;

namespace Hydrant.Core;

/// <summary>
/// Turns the errors people actually hit into one plain sentence and, where it helps, what to do
/// next. Unknown errors return null so the caller can fall back to the raw message.
/// </summary>
public static partial class ErrorExplainer
{
    public const string FieldGuideUrl = "https://github.com/emalinow-ctrl/hydrant/blob/main/docs/cldflt-field-guide.md";

    // HRESULT_FROM_WIN32(code) for the Win32 errors below.
    public const int HrAccessDenied = unchecked((int)0x80070005);          // ERROR_ACCESS_DENIED (5)
    public const int HrNotSupported = unchecked((int)0x80070032);          // ERROR_NOT_SUPPORTED (50)
    public const int HrAlreadyExists = unchecked((int)0x800700B7);         // ERROR_ALREADY_EXISTS (183)
    public const int HrOffsetAlignment = unchecked((int)0x80070147);       // ERROR_OFFSET_ALIGNMENT_VIOLATION (327)
    public const int HrCloudInvalidRequest = unchecked((int)0x8007017C);   // ERROR_CLOUD_FILE_INVALID_REQUEST (380)
    public const int HrCloudRequestTimeout = unchecked((int)0x800701AA);   // ERROR_CLOUD_FILE_REQUEST_TIMEOUT (426)

    /// <summary>A plain explanation for an HRESULT, or null when there isn't one.</summary>
    public static string? ExplainHResult(int hr) => hr switch
    {
        HrAccessDenied =>
            "Windows denied access. Use a folder you own, outside system folders like Program Files, and don't run as a different user than the one who mounted it.",
        HrNotSupported =>
            "This drive can't hold cloud placeholders. Use a folder on an NTFS drive (most internal drives are NTFS; USB sticks and network shares often aren't).",
        HrAlreadyExists =>
            "Something is already registered there. If it's an old Hydrant mount, run `hydrant unmount <folder>` and try again.",
        HrOffsetAlignment =>
            "Windows refused a read at an odd offset while part of the file was still in the cloud. Mount with `--policy full` for programs that read at arbitrary offsets.",
        HrCloudInvalidRequest =>
            "Windows rejected a transfer as invalid. That's a Hydrant bug, not something you did; please open an issue with the command you ran.",
        HrCloudRequestTimeout =>
            "A read waited too long for data and Windows gave up. Check your connection, or try again with `--cache-dir` so repeated reads come from disk.",
        _ => null,
    };

    /// <summary>
    /// A plain explanation for an exception: from its HResult, from an HRESULT printed in its
    /// message (Hydrant's own errors print them as 0x8007xxxx), or from its type.
    /// </summary>
    public static string? Explain(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);

        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (ExplainHResult(e.HResult) is { } byHr)
            {
                return byHr;
            }

            foreach (Match m in HResultPattern().Matches(e.Message))
            {
                if (int.TryParse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int parsed) &&
                    ExplainHResult(parsed) is { } byMessage)
                {
                    return byMessage;
                }
            }
        }

        return ex switch
        {
            HttpRequestException http when http.StatusCode is { } code =>
                $"The server answered {(int)code} ({code}). Check the URL, and for private files your token or keys.",
            HttpRequestException =>
                "Couldn't reach the server. Check the URL and your internet connection.",
            TaskCanceledException or TimeoutException =>
                "The server took too long to answer. Try again, or check your connection.",
            UnauthorizedAccessException =>
                "Windows denied access to a file or folder. Use a folder you own.",
            FileNotFoundException fnf =>
                $"Couldn't find {(fnf.FileName is null ? "a file it needs" : $"'{fnf.FileName}'")}. Check the path.",
            DirectoryNotFoundException =>
                "Couldn't find that folder. Check the path.",
            _ => null,
        };
    }

    [GeneratedRegex(@"0x([0-9A-Fa-f]{8})")]
    private static partial Regex HResultPattern();
}
