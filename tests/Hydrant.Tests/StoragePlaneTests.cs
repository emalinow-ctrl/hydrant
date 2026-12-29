using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class StoragePlaneTests
{
    private static StoreManifest Sample() => new()
    {
        Files =
        [
            new StoreManifestEntry { RelativePath = "models\\a.bin", Size = 10, Sha256Hex = "aa" },
            new StoreManifestEntry { RelativePath = "models/b.bin", Size = 20, Sha256Hex = "bb" },
            new StoreManifestEntry { RelativePath = "readme.md", Size = 5, Sha256Hex = "cc" },
        ],
    };

    [Fact]
    public async Task ManifestNamespace_ListsByPrefixAndStatsCaseInsensitively()
    {
        IRemoteNamespace ns = new ManifestRemoteNamespace(Sample());

        var models = new List<string>();
        await foreach (RemoteEntry e in ns.ListAsync("models/", default))
        {
            models.Add(e.RelativePath);
        }
        Assert.Equal(new[] { "models/a.bin", "models/b.bin" }, models.ToArray());

        RemoteEntry? readme = await ns.StatAsync("README.md", default);
        Assert.NotNull(readme);
        Assert.Equal(5, readme.Size);
        Assert.Equal("cc", readme.ContentId);
        Assert.Null(await ns.StatAsync("missing.bin", default));
    }

    [Fact]
    public async Task ManifestNamespace_IsASnapshot()
    {
        IRemoteNamespace ns = new ManifestRemoteNamespace(Sample());
        ChangePage first = await ns.ChangesSinceAsync(null, default);
        Assert.Equal(3, first.Changed.Count);
        ChangePage next = await ns.ChangesSinceAsync(first.NextCursor, default);
        Assert.Empty(next.Changed);
        Assert.Empty(next.Deleted);
    }
}
