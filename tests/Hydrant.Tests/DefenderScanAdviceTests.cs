using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class DefenderScanAdviceTests
{
    private const string Folder = @"C:\Users\me\Models\llama";
    private static readonly HydrationPolicyDecision Full = HydrationPolicyChoice.Resolve("full", false);
    private static readonly HydrationPolicyDecision Partial = HydrationPolicyChoice.Resolve("partial", false);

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
        Assert.Null(DefenderScanAdvice.MountWarning(state, streaming: true, Partial));
        Assert.Null(DefenderScanAdvice.DoctorWarning(state));
    }

    [Fact]
    public void StreamingWarnsAboutTheHangAndOthersAboutTheDownload()
    {
        string streaming = DefenderScanAdvice.MountWarning(DefenderScanState.Scanned, true, Partial)!;
        string plain = DefenderScanAdvice.MountWarning(DefenderScanState.Scanned, false, Full)!;
        Assert.Contains("60 seconds", streaming);
        Assert.DoesNotContain("60 seconds", plain);
        Assert.Contains("download all of it", plain);
    }

    [Fact]
    public void OddOffsetRiskIsMentionedOnlyWhenTheMountHasIt()
    {
        Assert.Contains("wrong bytes", DefenderScanAdvice.MountWarning(DefenderScanState.Scanned, false, Partial));
        Assert.DoesNotContain("wrong bytes", DefenderScanAdvice.MountWarning(DefenderScanState.Scanned, false, Full));
        Assert.Contains("wrong bytes", DefenderScanAdvice.DoctorWarning(DefenderScanState.Scanned));
    }

    [Fact]
    public void SaysWhenExclusionsCouldNotBeChecked() =>
        Assert.Contains("unless this folder is excluded", DefenderScanAdvice.MountWarning(DefenderScanState.ScannedUnlessExcluded, false, Full));
}
