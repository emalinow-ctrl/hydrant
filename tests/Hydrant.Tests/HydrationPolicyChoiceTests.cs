using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class HydrationPolicyChoiceTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("auto")]
    [InlineData(" AUTO ")]
    public void AutoWithoutFilterIsFullAndSafe(string? option)
    {
        var d = HydrationPolicyChoice.Resolve(option, alignmentFilterRunning: false);
        Assert.Equal(HydrationPolicyKind.Full, d.Policy);
        Assert.True(d.Automatic);
        Assert.True(d.OddOffsetReadsSafe);
        Assert.Null(d.Warning);
    }

    [Fact]
    public void AutoWithFilterIsPartial()
    {
        var d = HydrationPolicyChoice.Resolve("auto", alignmentFilterRunning: true);
        Assert.Equal(HydrationPolicyKind.Partial, d.Policy);
        Assert.True(d.OddOffsetReadsSafe);
        Assert.Null(d.Warning);
    }

    [Theory]
    [InlineData("partial", HydrationPolicyKind.Partial)]
    [InlineData("progressive", HydrationPolicyKind.Progressive)]
    public void OnDemandWithoutFilterIsHonouredWithWarning(string option, HydrationPolicyKind expected)
    {
        var d = HydrationPolicyChoice.Resolve(option, alignmentFilterRunning: false);
        Assert.Equal(expected, d.Policy);
        Assert.False(d.Automatic);
        Assert.False(d.OddOffsetReadsSafe);
        Assert.NotNull(d.Warning);
        Assert.Contains("327", d.Warning);
        Assert.Contains("--policy full", d.Warning);
    }

    [Theory]
    [InlineData("partial", HydrationPolicyKind.Partial)]
    [InlineData("progressive", HydrationPolicyKind.Progressive)]
    public void OnDemandWithFilterIsSafe(string option, HydrationPolicyKind expected)
    {
        var d = HydrationPolicyChoice.Resolve(option, alignmentFilterRunning: true);
        Assert.Equal(expected, d.Policy);
        Assert.True(d.OddOffsetReadsSafe);
        Assert.Null(d.Warning);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FullIsAlwaysSafe(bool filter)
    {
        var d = HydrationPolicyChoice.Resolve("full", filter);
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
