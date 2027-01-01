using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class FriendlyErrorsTests
{
    [Theory]
    [InlineData(unchecked((int)0x80070147), "327", "--policy full")]
    [InlineData(unchecked((int)0x8007017B), "379", "--policy full")]
    [InlineData(unchecked((int)0x8007017C), "380", "--dump-abi")]
    [InlineData(unchecked((int)0x80070179), "377", "ETag")]
    [InlineData(unchecked((int)0x80070184), "388", "network")]
    [InlineData(unchecked((int)0x8007018B), "395", "--token")]
    [InlineData(unchecked((int)0x8007018B), "SSH", "scheduled task")]
    [InlineData(unchecked((int)0x80070166), "358", "hydrant unmount")]
    [InlineData(unchecked((int)0x800701AA), "426", "60 seconds")]
    [InlineData(unchecked((int)0x80070032), "NTFS", "hydrant doctor")]
    [InlineData(unchecked((int)0x80070005), "Access denied", "USERPROFILE")]
    public void Explain_KnownCloudFilesHResults_ReturnsActionableHint(int hr, string expectedToken1, string expectedToken2)
    {
        string? explanation = FriendlyErrors.Explain(hr);
        Assert.NotNull(explanation);
        Assert.Contains(expectedToken1, explanation, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(expectedToken2, explanation, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(unchecked((int)0x80070174))] // 372: unknown file system virtualization provider
    [InlineData(unchecked((int)0x80070178))] // 376: not a cloud file
    [InlineData(unchecked((int)0x80070181))] // 385: virtualization operation not allowed
    [InlineData(unchecked((int)0x80070188))] // 392: pinned cloud file
    public void Explain_NeighboringCodes_DoNotGetAnotherErrorsHint(int hr)
    {
        Assert.Null(FriendlyErrors.Explain(hr));
    }

    [Fact]
    public void Explain_UnknownHResult_ReturnsNull()
    {
        Assert.Null(FriendlyErrors.Explain(unchecked((int)0x8000FFFF)));
    }

    [Fact]
    public void FormatException_AppendsHintWhenHResultMatches()
    {
        var ex = new IOException("raw win32 error") { HResult = unchecked((int)0x80070147) };
        string formatted = FriendlyErrors.FormatException(ex);
        Assert.Contains("raw win32 error", formatted);
        Assert.Contains("Hint:", formatted);
        Assert.Contains("--policy full", formatted);
    }
}
