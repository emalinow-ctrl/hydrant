using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class HostPlaneTests
{
    [Fact]
    public void ChangeFeed_PublishesToSubscribersOnly()
    {
        var feed = new ChangeFeed();
        Assert.False(feed.HasSubscribers);
        feed.Publish(new HostChange(HostChangeKind.Closed, "ignored.bin", null, 0));

        var seen = new List<HostChange>();
        IChangeFeed contract = feed;
        contract.Changed += seen.Add;
        Assert.True(feed.HasSubscribers);

        feed.Publish(new HostChange(HostChangeKind.Closed, "a/b.bin", null, 1));
        feed.Publish(new HostChange(HostChangeKind.Deleted, "c.bin", null, 2));

        Assert.Equal(2, seen.Count);
        Assert.Equal(HostChangeKind.Closed, seen[0].Kind);
        Assert.Equal("a/b.bin", seen[0].RelativePath);
        Assert.Equal(HostChangeKind.Deleted, seen[1].Kind);

        contract.Changed -= seen.Add;
        Assert.False(feed.HasSubscribers);
    }

    [Theory]
    [InlineData("dir\\file.bin", "dir/file.bin")]
    [InlineData("\\dir\\file.bin", "dir/file.bin")]
    [InlineData("/dir/file.bin", "dir/file.bin")]
    [InlineData("", "")]
    public void NormalizeRelativePath_UsesForwardSlashes(string input, string expected)
        => Assert.Equal(expected, IVfsHost.NormalizeRelativePath(input));
}
