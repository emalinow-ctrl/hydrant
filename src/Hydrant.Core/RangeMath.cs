namespace Hydrant.Core;

/// <summary>
/// Enforces the Windows Cloud Files CF_OPERATION_PARAMETERS.TransferData alignment contract:
/// Offset must be 4 KB aligned; Length must be 4 KB aligned except when Offset + Length >= FileSize (EOF).
/// </summary>
public static class RangeMath
{
    public const long PageSize = 4096L;
    public const long DefaultChunkSize = 65536L; // 64 KB (16 pages)
    public const long CfEof = -1L;

    public static long AlignDown(long value)
        => value <= 0 ? 0 : (value / PageSize) * PageSize;

    public static long AlignUp(long value)
    {
        if (value <= 0)
        {
            return 0;
        }
        long remainder = value % PageSize;
        return remainder == 0 ? value : checked(value + (PageSize - remainder));
    }

    /// <summary>
    /// Clamps and expands a requested byte range [offset, offset + length) outward to a legal
    /// Cloud Files transfer range (4 KB aligned start; 4 KB aligned length or ending at fileSize).
    /// </summary>
    public static ByteRange AlignRequiredRange(long offset, long length, long fileSize)
    {
        if (fileSize <= 0)
        {
            return ByteRange.Empty;
        }

        if (offset >= fileSize)
        {
            return ByteRange.Empty;
        }

        long start = Math.Max(0, offset);
        long end;
        if (length == CfEof || length >= fileSize - start)
        {
            end = fileSize;
        }
        else if (length <= 0)
        {
            return ByteRange.Empty;
        }
        else
        {
            end = start + length;
        }

        long alignedStart = AlignDown(start);
        long alignedEnd = Math.Min(fileSize, AlignUp(end));
        return alignedEnd > alignedStart ? new ByteRange(alignedStart, alignedEnd) : ByteRange.Empty;
    }

    /// <summary>
    /// Snaps a CANCEL_FETCH_DATA range inward so subtracting it from an already-aligned demand set
    /// never creates unaligned mid-file slice boundaries.
    /// If the cancel reaches EOF (end >= fileSize), the tail end is preserved at fileSize.
    /// </summary>
    public static ByteRange SnapCancelInward(long offset, long length, long fileSize)
    {
        if (fileSize <= 0 || offset >= fileSize)
        {
            return ByteRange.Empty;
        }

        long start = Math.Max(0, offset);
        long end = (length == CfEof || length >= fileSize - start)
            ? fileSize
            : (length <= 0 ? start : start + length);

        if (end <= start)
        {
            return ByteRange.Empty;
        }

        long snappedStart = AlignUp(start);
        long snappedEnd = end >= fileSize ? fileSize : AlignDown(end);
        return snappedEnd > snappedStart ? new ByteRange(snappedStart, snappedEnd) : ByteRange.Empty;
    }

    /// <summary>
    /// Returns true iff [offset, offset + length) satisfies cldflt.sys CF_OPERATION_PARAMETERS rules
    /// for both successful and failed TRANSFER_DATA calls.
    /// </summary>
    public static bool IsValidTransferRange(long offset, long length, long fileSize)
    {
        if (fileSize < 0 || offset < 0 || length < 0)
        {
            return false;
        }
        if (offset % PageSize != 0)
        {
            return false;
        }
        if (fileSize == 0)
        {
            return offset == 0 && length == 0;
        }
        if (length == 0 || offset >= fileSize)
        {
            return false;
        }

        bool endsAtOrPastEof = length >= fileSize - offset;
        if (endsAtOrPastEof)
        {
            return true;
        }

        return length % PageSize == 0;
    }

    public static void ValidateTransferRange(long offset, long length, long fileSize)
    {
        if (!IsValidTransferRange(offset, length, fileSize))
        {
            throw new ArgumentException(
                $"Invalid TRANSFER_DATA range [{offset}..+{length}) for fileSize={fileSize}. " +
                $"Offset must be {PageSize}-byte aligned and Length must be {PageSize}-byte aligned unless ending at or beyond EOF.");
        }
    }

    /// <summary>
    /// Splits an aligned byte range into sequential chunks of at most <paramref name="maxChunkSize"/> bytes,
    /// guaranteeing every chunk satisfies <see cref="IsValidTransferRange"/>.
    /// </summary>
    public static IEnumerable<ByteRange> PlanChunks(
        ByteRange alignedRange,
        long fileSize,
        long maxChunkSize = DefaultChunkSize)
    {
        if (alignedRange.IsEmpty || fileSize <= 0)
        {
            yield break;
        }

        if (maxChunkSize <= 0 || maxChunkSize % PageSize != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxChunkSize),
                $"maxChunkSize must be a positive multiple of {PageSize}.");
        }

        ValidateTransferRange(alignedRange.Start, alignedRange.Length, fileSize);

        long cursor = alignedRange.Start;
        long targetEnd = Math.Min(alignedRange.End, fileSize);
        while (cursor < targetEnd)
        {
            long chunkLen = Math.Min(maxChunkSize, targetEnd - cursor);
            var chunk = new ByteRange(cursor, cursor + chunkLen);
            ValidateTransferRange(chunk.Start, chunk.Length, fileSize);
            yield return chunk;
            cursor += chunkLen;
        }
    }
}
