using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class RangeMathTests
{
    [Fact]
    public void ZeroByteFileReturnsEmptyAndValidatesZeroTransfer()
    {
        Assert.Equal(ByteRange.Empty, RangeMath.AlignRequiredRange(0, -1, 0));
        Assert.Equal(ByteRange.Empty, RangeMath.AlignRequiredRange(0, 4096, 0));
        Assert.True(RangeMath.IsValidTransferRange(0, 0, 0));
        Assert.False(RangeMath.IsValidTransferRange(0, 1, 0));
        Assert.Empty(RangeMath.PlanChunks(ByteRange.Empty, 0));
    }

    [Theory]
    [InlineData(0, 1, 1, 0, 1)]
    [InlineData(0, 1, 4095, 0, 4095)]
    [InlineData(13, 500, 4095, 0, 4095)]
    [InlineData(13, 500, 4096, 0, 4096)]
    [InlineData(13, 500, 4097, 0, 4096)]
    [InlineData(4095, 2, 4097, 0, 4097)]
    [InlineData(4096, 1, 4097, 4096, 4097)]
    [InlineData(5000, 100, 100_000, 4096, 8192)]
    [InlineData(4096, -1, 10_000, 4096, 10_000)]
    [InlineData(10_000, -1, 10_000, 0, 0)]
    [InlineData(10_000, 100, 10_000, 0, 0)]
    public void AlignRequiredRangeHandlesEdgeCases(
        long offset, long length, long fileSize, long expectedStart, long expectedEnd)
    {
        ByteRange aligned = RangeMath.AlignRequiredRange(offset, length, fileSize);
        Assert.Equal(expectedStart, aligned.Start);
        Assert.Equal(expectedEnd, aligned.End);
        if (!aligned.IsEmpty)
        {
            Assert.True(RangeMath.IsValidTransferRange(aligned.Start, aligned.Length, fileSize));
        }
    }

    [Fact]
    public void Handles64BitOffsetsBeyond4GiB()
    {
        long fileSize = 6L * 1024 * 1024 * 1024 + 777; // 6 GiB + 777 B
        long offset = 5L * 1024 * 1024 * 1024 + 13;
        ByteRange aligned = RangeMath.AlignRequiredRange(offset, 10_000, fileSize);

        Assert.Equal(0, aligned.Start % RangeMath.PageSize);
        Assert.Equal(0, aligned.Length % RangeMath.PageSize);
        Assert.True(aligned.Start <= offset);
        Assert.True(aligned.End >= offset + 10_000);
        Assert.True(RangeMath.IsValidTransferRange(aligned.Start, aligned.Length, fileSize));

        ByteRange eofAligned = RangeMath.AlignRequiredRange(fileSize - 500, -1, fileSize);
        Assert.Equal(fileSize, eofAligned.End);
        Assert.True(RangeMath.IsValidTransferRange(eofAligned.Start, eofAligned.Length, fileSize));
    }

    [Fact]
    public void RejectsUnalignedMidFileTransferAndAcceptsUnalignedEof()
    {
        Assert.False(RangeMath.IsValidTransferRange(1, 4096, 100_000));
        Assert.False(RangeMath.IsValidTransferRange(4096, 4095, 100_000));
        Assert.False(RangeMath.IsValidTransferRange(4096, 1000, 100_000));
        Assert.True(RangeMath.IsValidTransferRange(4096, 4096, 100_000));
        Assert.True(RangeMath.IsValidTransferRange(98_304, 1696, 100_000)); // 98304 + 1696 == 100000 (EOF)
        Assert.True(RangeMath.IsValidTransferRange(98_304, 4096, 100_000)); // extends past EOF, offset aligned
        Assert.Throws<ArgumentException>(() => RangeMath.ValidateTransferRange(4096, 4095, 100_000));
    }

    [Fact]
    public void SnapCancelInwardPreserves4KbBoundariesOnUncancelledSiblings()
    {
        long fileSize = 100_000;
        // Cancel [1000..15000) -> inward snap [4096..12288) so [0..4096) and [12288..100000) stay 4KB aligned.
        ByteRange snapped = RangeMath.SnapCancelInward(1000, 14_000, fileSize);
        Assert.Equal(new ByteRange(4096, 12_288), snapped);

        // Cancel reaching EOF preserves EOF end.
        ByteRange eofCancel = RangeMath.SnapCancelInward(90_000, 20_000, fileSize);
        Assert.Equal(new ByteRange(90_112, 100_000), eofCancel);

        // Sub-page cancel snaps to empty (never causes unaligned split).
        Assert.Equal(ByteRange.Empty, RangeMath.SnapCancelInward(100, 500, fileSize));
    }

    [Fact]
    public void RandomizedPropertyTestsGuaranteeValidChunksAndFullCoverage()
    {
        var rng = new Random(2026);
        for (int i = 0; i < 1000; i++)
        {
            long fileSize = i % 10 == 0 ? 1 + rng.Next(8192) : 4096 + rng.Next(2_000_000);
            long offset = rng.NextInt64(0, fileSize);
            long length = i % 7 == 0 ? RangeMath.CfEof : 1 + rng.NextInt64(0, fileSize);

            ByteRange aligned = RangeMath.AlignRequiredRange(offset, length, fileSize);
            Assert.False(aligned.IsEmpty);
            Assert.True(RangeMath.IsValidTransferRange(aligned.Start, aligned.Length, fileSize));

            long expectedEnd = length == RangeMath.CfEof ? fileSize : Math.Min(fileSize, offset + length);
            Assert.True(aligned.Start <= offset);
            Assert.True(aligned.End >= expectedEnd);

            var chunks = RangeMath.PlanChunks(aligned, fileSize).ToList();
            Assert.NotEmpty(chunks);
            long cursor = aligned.Start;
            foreach (var chunk in chunks)
            {
                Assert.Equal(cursor, chunk.Start);
                Assert.True(RangeMath.IsValidTransferRange(chunk.Start, chunk.Length, fileSize));
                cursor = chunk.End;
            }
            Assert.Equal(aligned.End, cursor);
        }
    }
}
