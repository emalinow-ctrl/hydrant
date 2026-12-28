using System.Diagnostics;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class LazyTreeTests
{
    [Fact]
    public void Build_IndexesNestedHierarchyAndDecodesDirectoryIdentities()
    {
        var manifest = new StoreManifest
        {
            Files =
            [
                new StoreManifestEntry { RelativePath = "README.md", Size = 128, Sha256Hex = new string('a', 64) },
                new StoreManifestEntry { RelativePath = "models/llama/layer0.safetensors", Size = 4096, Sha256Hex = new string('b', 64) },
                new StoreManifestEntry { RelativePath = "models/llama/layer1.safetensors", Size = 8192, Sha256Hex = new string('c', 64) },
                new StoreManifestEntry { RelativePath = "models/config.json", Size = 64, Sha256Hex = new string('d', 64) },
            ],
        };

        var index = LazyTreeIndex.Build(manifest);
        Assert.Equal(4, index.TotalFiles);
        Assert.Equal(2, index.TotalDirectories);

        Assert.True(index.TryGetDirectory("", out var root));
        Assert.Single(root.Directories);
        Assert.Equal("models", root.Directories[0].Name);
        Assert.Single(root.Files);
        Assert.Equal("README.md", root.Files[0].RelativePath);

        Assert.True(index.TryGetDirectory("models", out var models));
        Assert.Single(models.Directories);
        Assert.Equal("models/llama", models.Directories[0].RelativePath);
        Assert.Single(models.Files);

        Assert.True(index.TryGetDirectory("models/llama", out var llama));
        Assert.Empty(llama.Directories);
        Assert.Equal(2, llama.Files.Count);

        byte[] idBlob = LazyTreeIndex.EncodeDirectoryIdentity("models\\llama\\");
        Assert.True(LazyTreeIndex.TryDecodeDirectoryIdentity(idBlob, out string decoded));
        Assert.Equal("models/llama", decoded);

        byte[] rootBlob = LazyTreeIndex.EncodeDirectoryIdentity("");
        Assert.True(LazyTreeIndex.TryDecodeDirectoryIdentity(rootBlob, out string rootDecoded));
        Assert.Equal(string.Empty, rootDecoded);
    }

    [Fact]
    public void TryResolveRelativeDirectory_HandlesDosAndDriveStrippedKernelPaths()
    {
        Assert.True(LazyTreeIndex.TryResolveRelativeDirectory(
            @"C:\Temp\HydrantRoot",
            "C:",
            @"\Temp\HydrantRoot\models\llama",
            out string rel1));
        Assert.Equal("models/llama", rel1);

        Assert.True(LazyTreeIndex.TryResolveRelativeDirectory(
            @"C:\Temp\HydrantRoot",
            null,
            @"\Temp\HydrantRoot",
            out string rel2));
        Assert.Equal(string.Empty, rel2);
    }

    [Fact]
    public void Build_ScalesTo100kEntriesQuickly()
    {
        var files = new List<StoreManifestEntry>(100_000);
        string sha = new('e', 64);
        for (int i = 0; i < 100_000; i++)
        {
            files.Add(new StoreManifestEntry
            {
                RelativePath = $"shard-{i / 1000:D3}/bucket-{(i / 50) % 20:D2}/file-{i:D6}.bin",
                Size = 65_536,
                Sha256Hex = sha,
            });
        }

        var sw = Stopwatch.StartNew();
        var index = LazyTreeIndex.Build(new StoreManifest { Files = files });
        sw.Stop();

        Assert.Equal(100_000, index.TotalFiles);
        Assert.Equal(100 + 2_000, index.TotalDirectories);
        Assert.True(index.TryGetDirectory("shard-042/bucket-07", out var leaf));
        Assert.Equal(50, leaf.Files.Count);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Expected fast index build, took {sw.Elapsed.TotalMilliseconds:F1} ms");
    }
}
