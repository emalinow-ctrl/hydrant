namespace Hydrant.Core;

public sealed class CloudStoreException(int cloudStatus, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public int CloudStatusCode { get; } = CloudStatus.NormalizeFailureStatus(cloudStatus);
}

public sealed record TransferContext(
    long ConnectionKey,
    long TransferKey,
    long RequestKey,
    nint CorrelationVectorPtr,
    long FileSize,
    string RelativePath,
    string Sha256Hex,
    uint ProcessId,
    byte PriorityHint,
    long FileId = 0);

public sealed record HydrationRequest(
    TransferContext Context,
    long RequiredOffset,
    long RequiredLength,
    long OptionalOffset,
    long OptionalLength,
    bool IsRecovery = false,
    bool IsExplicitHydration = false,
    long CallbackEnteredTicks = 0);

public sealed record CancelRequest(
    long TransferKey,
    long FileOffset,
    long Length,
    bool IsTimeout = false,
    bool IsAborted = false,
    long RequestKey = 0,
    string? Sha256Hex = null);

public enum HydrationEventKind
{
    FetchRequested,
    Transferred,
    TransferFailed,
    CancelRequested,
    CancelledSkip,
    PartialCancelTrim,
    WholeFileFallback,
}

public sealed record HydrationEvent(
    DateTimeOffset TimestampUtc,
    HydrationEventKind Kind,
    string Path,
    long TransferKey,
    ByteRange Requested,
    ByteRange Transferred,
    uint ProcessId,
    double ElapsedMs,
    int Status,
    string? Note = null);

public interface ICfExecutor
{
    /// <summary>
    /// Executes CF_OPERATION_TYPE_TRANSFER_DATA with STATUS_SUCCESS.
    /// Caller guarantees offset/length satisfy the 4 KB / EOF alignment rule.
    /// </summary>
    int TransferData(TransferContext context, long offset, ReadOnlyMemory<byte> data);

    /// <summary>
    /// Executes CF_OPERATION_TYPE_TRANSFER_DATA with a STATUS_CLOUD_FILE_* error status.
    /// Caller guarantees offset/length still satisfy the 4 KB / EOF alignment rule.
    /// </summary>
    int FailTransfer(TransferContext context, long offset, long length, int cloudStatus);

    /// <summary>
    /// Opens the request's file so its TransferKey resolves again, and returns the handle to dispose.
    /// cldflt.sys rejects every answer to a request once the file's last handle is closed, yet still
    /// counts that request as pending. Returns null when the file can't be opened.
    /// </summary>
    IDisposable? HoldFileOpen(TransferContext context) => null;
}

public interface IBlobStore
{
    ValueTask<byte[]> ReadRangeAsync(
        string sha256Hex,
        long offset,
        int length,
        CancellationToken cancellationToken);

    /// <summary>
    /// Zero-allocation range read filling caller-owned <paramref name="destination"/> (commonly rented from ArrayPool)
    /// and returning the number of bytes read.
    /// </summary>
    async ValueTask<int> ReadRangeAsync(
        string sha256Hex,
        long offset,
        Memory<byte> destination,
        CancellationToken cancellationToken)
    {
        if (destination.IsEmpty)
        {
            return 0;
        }
        byte[] bytes = await ReadRangeAsync(sha256Hex, offset, destination.Length, cancellationToken).ConfigureAwait(false);
        int count = Math.Min(bytes.Length, destination.Length);
        bytes.AsSpan(0, count).CopyTo(destination.Span);
        return count;
    }
}
