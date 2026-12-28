using System.Net;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class ErrorExplainerTests
{
    [Theory]
    [InlineData(unchecked((int)0x80070005), "denied access")]
    [InlineData(unchecked((int)0x80070032), "NTFS")]
    [InlineData(unchecked((int)0x800700B7), "hydrant unmount")]
    [InlineData(unchecked((int)0x80070147), "--policy full")]
    [InlineData(unchecked((int)0x8007017C), "open an issue")]
    [InlineData(unchecked((int)0x800701AA), "too long")]
    public void KnownHResultsGetAPlainSentence(int hr, string expected)
    {
        string? text = ErrorExplainer.ExplainHResult(hr);
        Assert.NotNull(text);
        Assert.Contains(expected, text);
    }

    [Fact]
    public void UnknownHResultReturnsNull() => Assert.Null(ErrorExplainer.ExplainHResult(unchecked((int)0x80004005)));

    [Fact]
    public void HResultPrintedInHydrantsOwnMessageIsRecognised()
    {
        var ex = new InvalidOperationException("CfRegisterSyncRoot failed (initial=0x80070032, update=0x80070032). Ensure target is on NTFS.");
        Assert.Contains("NTFS drive", ErrorExplainer.Explain(ex));
    }

    [Fact]
    public void InnerExceptionIsSearched()
    {
        var ex = new IOException("outer", new InvalidOperationException("CfConnectSyncRoot failed: 0x800700B7"));
        Assert.Contains("hydrant unmount", ErrorExplainer.Explain(ex));
    }

    [Fact]
    public void HttpStatusIsExplained()
    {
        var ex = new HttpRequestException("Forbidden", null, HttpStatusCode.Forbidden);
        Assert.Contains("403", ErrorExplainer.Explain(ex));
    }

    [Fact]
    public void UnrecognisedExceptionReturnsNull() => Assert.Null(ErrorExplainer.Explain(new InvalidOperationException("something else")));
}
