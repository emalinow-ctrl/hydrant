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
    byte PriorityHint);

public sealed record HydrationRequest(
    TransferContext Context,
    long RequiredOffset,
    long RequiredLength,
    long OptionalOffset,
    long OptionalLength,
    bool IsRecovery = false,
    bool IsExplicitHydration = false);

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
}

public interface IBlobStore
{
    ValueTask<byte[]> ReadRangeAsync(
        string sha256Hex,
        long offset,
        int length,
        CancellationToken cancellationToken);
}
