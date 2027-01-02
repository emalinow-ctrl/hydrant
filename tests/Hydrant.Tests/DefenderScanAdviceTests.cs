using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class DefenderScanAdviceTests
{
    private const string Folder = @"C:\Users\me\Models\llama";
    private static readonly HydrationPolicyDecision Full = HydrationPolicyChoice.Resolve("full", false);
    private static readonly HydrationPolicyDecision Partial = HydrationPolicyChoice.Resolve("partial", false, unsafeOnDemandAllowed: true);

    [Fact]
    public void ClassifiesEachState()
    {
        Assert.Equal(DefenderScanState.Off, DefenderScanAdvice.Classify(false, null, Folder));
        Assert.Equal(DefenderScanState.Scanned, DefenderScanAdvice.Classify(true, [], Folder));
        Assert.Equal(DefenderScanState.Excluded, DefenderScanAdvice.Classify(true, [@"D:\x", Folder], Folder));
        Assert.Equal(DefenderScanState.ScannedUnlessExcluded, DefenderScanAdvice.Classify(true, null, Folder));
    }

    [Theory]
    [InlineData(@"C:\Users\me\Models\llama", true)]
    [InlineData(@"c:\users\ME\models\", true)]
    [InlineData(@"C:\", true)]
    [InlineData(@"C:\Users\*\Models", true)]
    [InlineData(@"C:\*\Models", false)]                  // * stands for one folder, not several
    [InlineData(@"C:\Users\me\Mod", false)]              // part of a folder name
    [InlineData(@"C:\Users\me\Models\llama\sub", false)] // a child doesn't cover its parent
    [InlineData(@"%USERPROFILE%\Models", false)]
    [InlineData("", false)]
    public void ExclusionCoversFolder(string exclusion, bool covered) =>
        Assert.Equal(
            covered ? DefenderScanState.Excluded : DefenderScanState.Scanned,
            DefenderScanAdvice.Classify(true, [exclusion], Folder));

    [Theory]
    [InlineData(DefenderScanState.Off)]
    [InlineData(DefenderScanState.Excluded)]
    public void NoWarningWhenNotScanned(DefenderScanState state)
    {
        Assert.Null(DefenderScanAdvice.MountWarning(state, streaming: true, forceStreaming: true, Partial));
        Assert.Null(DefenderScanAdvice.DoctorWarning(state));
    }

    [Fact]
    public void OnlyForcedStreamingWarnsAboutTheHang()
    {
        string forced = DefenderScanAdvice.MountWarning(DefenderScanState.Scanned, true, true, Partial)!;
        string streaming = DefenderScanAdvice.MountWarning(DefenderScanState.Scanned, true, false, Partial)!;
        string plain = DefenderScanAdvice.MountWarning(DefenderScanState.Scanned, false, false, Full)!;
        Assert.Contains("60 seconds", forced);
        Assert.DoesNotContain("60 seconds", streaming + plain + DefenderScanAdvice.DoctorWarning(DefenderScanState.Scanned));
        Assert.Contains("--streaming has no effect", streaming);
        Assert.Contains("download all of it", plain);
    }

    [Fact]
    public void ForceStreamingIsSuggestedOnlyWhenTheFolderMayBeExcluded()
    {
        Assert.Contains("--force-streaming", DefenderScanAdvice.MountWarning(DefenderScanState.ScannedUnlessExcluded, true, false, Partial));
        Assert.DoesNotContain("--force-streaming", DefenderScanAdvice.MountWarning(DefenderScanState.Scanned, true, false, Partial));
    }

    [Theory]
    [InlineData(DefenderScanState.Off, false)]
    [InlineData(DefenderScanState.Excluded, false)]
    [InlineData(DefenderScanState.Scanned, true)]
    [InlineData(DefenderScanState.ScannedUnlessExcluded, true)] // unknown: choose the side that can't hang
    public void MayScanUnlessRuledOut(DefenderScanState state, bool mayScan) =>
        Assert.Equal(mayScan, new DefenderScanWatch(() => state).MayScan);

    private sealed class Clock : TimeProvider
    {
        public long Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }

    [Fact]
    public void WatchNoticesDefenderTurningBackOn()
    {
        var clock = new Clock();
        var state = DefenderScanState.Off;
        int checks = 0;
        var watch = new DefenderScanWatch(() => { checks++; return state; }, clock);
        Assert.False(watch.MayScan);

        state = DefenderScanState.Scanned;
        clock.Ticks += TimeSpan.TicksPerMillisecond * 900;
        Assert.False(watch.MayScan);
        Assert.Equal(1, checks);

        clock.Ticks += TimeSpan.TicksPerMillisecond * 100;
        Assert.True(watch.MayScan);
        Assert.Equal(2, checks);
    }

    [Fact]
    public void OddOffsetRiskIsMentionedOnlyWhenTheMountHasIt()
    {
        Assert.Contains("wrong bytes", DefenderScanAdvice.MountWarning(DefenderScanState.Scanned, false, false, Partial));
        Assert.DoesNotContain("wrong bytes", DefenderScanAdvice.MountWarning(DefenderScanState.Scanned, false, false, Full));
        Assert.Contains("wrong bytes", DefenderScanAdvice.DoctorWarning(DefenderScanState.Scanned));
    }

    [Fact]
    public void SaysWhenExclusionsCouldNotBeChecked() =>
        Assert.Contains("unless this folder is excluded", DefenderScanAdvice.MountWarning(DefenderScanState.ScannedUnlessExcluded, false, false, Full));
}
