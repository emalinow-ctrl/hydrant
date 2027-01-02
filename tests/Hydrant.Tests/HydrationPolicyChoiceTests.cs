using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class HydrationPolicyChoiceTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("auto", false)]
    [InlineData(" AUTO ", false)]
    [InlineData("auto", true)]
    public void AutoIsAlwaysFull(string? option, bool filter)
    {
        var d = HydrationPolicyChoice.Resolve(option, filter);
        Assert.Equal(HydrationPolicyKind.Full, d.Policy);
        Assert.True(d.Automatic);
        Assert.True(d.OddOffsetReadsSafe);
        Assert.Null(d.Warning);
    }

    [Theory]
    [InlineData("partial", false)]
    [InlineData("partial", true)]
    [InlineData("progressive", false)]
    [InlineData("progressive", true)]
    public void OnDemandWithoutUnsafeFlagIsRefused(string option, bool filter)
    {
        var ex = Assert.Throws<ArgumentException>(() => HydrationPolicyChoice.Resolve(option, filter));
        Assert.Contains(HydrationPolicyChoice.UnsafeOnDemandFlag, ex.Message);
        Assert.Contains("--policy full", ex.Message);
    }

    [Theory]
    [InlineData("partial", HydrationPolicyKind.Partial, false)]
    [InlineData("partial", HydrationPolicyKind.Partial, true)]
    [InlineData("progressive", HydrationPolicyKind.Progressive, false)]
    [InlineData("progressive", HydrationPolicyKind.Progressive, true)]
    public void OnDemandWithUnsafeFlagWarnsAndIsNeverSafe(string option, HydrationPolicyKind expected, bool filter)
    {
        var d = HydrationPolicyChoice.Resolve(option, filter, unsafeOnDemandAllowed: true);
        Assert.Equal(expected, d.Policy);
        Assert.False(d.Automatic);
        Assert.False(d.OddOffsetReadsSafe);
        Assert.NotNull(d.Warning);
        Assert.Contains("zeros", d.Warning);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void FullIsAlwaysSafe(bool filter, bool unsafeFlag)
    {
        var d = HydrationPolicyChoice.Resolve("full", filter, unsafeFlag);
        Assert.Equal(HydrationPolicyKind.Full, d.Policy);
        Assert.True(d.OddOffsetReadsSafe);
        Assert.Null(d.Warning);
    }

    [Fact]
    public void UnknownPolicyThrows()
    {
        Assert.Throws<ArgumentException>(() => HydrationPolicyChoice.Resolve("lazy", false));
    }
}
