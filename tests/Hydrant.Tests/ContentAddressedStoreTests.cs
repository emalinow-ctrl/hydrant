using System.Security.Cryptography;
using System.Text;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class ContentAddressedStoreTests : IDisposable
{
    private readonly string _tempDir;

    public ContentAddressedStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"hydrant-cas-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void FileIdentityCodecRoundTripsExact48Bytes()
    {
        byte[] payload = Encoding.UTF8.GetBytes("hydrant-placeholder-identity");
        byte[] hash = SHA256.HashData(payload);
        long size = 5L * 1024 * 1024 * 1024 + 13; // > 4 GB 64-bit size

        byte[] encoded = FileIdentityCodec.Encode(size, hash, flags: 0x0003);
        Assert.Equal(FileIdentityCodec.EncodedLength, encoded.Length);
        Assert.Equal(48, encoded.Length);

        bool ok = FileIdentityCodec.TryDecode(encoded, out FileIdentity decoded);
        Assert.True(ok);
        Assert.Equal(size, decoded.FileSize);
        Assert.Equal((ushort)0x0003, decoded.Flags);
        Assert.Equal(hash, decoded.Sha256);
    }

    [Fact]
    public void FileIdentityCodecRejectsCorruptOrTruncatedData()
    {
        Assert.False(FileIdentityCodec.TryDecode([], out _));
        Assert.False(FileIdentityCodec.TryDecode(new byte[47], out _));

        byte[] badMagic = new byte[48];
        badMagic[0] = (byte)'X';
        Assert.False(FileIdentityCodec.TryDecode(badMagic, out _));
    }

    [Fact]
    public async Task StorePutReadRangeAndManifestRoundTrip()
    {
        var store = new ContentAddressedStore(_tempDir);
        byte[] data = new byte[10_000];
        Random.Shared.NextBytes(data);
        string sha = store.PutBytes(data);

        byte[] slice = await store.ReadRangeAsync(sha, offset: 4096, length: 4096, CancellationToken.None);
        Assert.Equal(data.AsSpan(4096, 4096).ToArray(), slice);

        byte[] tail = await store.ReadRangeAsync(sha, offset: 8192, length: 4096, CancellationToken.None);
        Assert.Equal(data.AsSpan(8192, 1808).ToArray(), tail);

        var manifest = new StoreManifest
        {
            Files =
            [
                new StoreManifestEntry
                {
                    RelativePath = "docs/hello.bin",
                    Size = data.Length,
                    Sha256Hex = sha,
                    LastWriteUtcTicks = 639000000000000000L,
                },
            ],
        };
        store.SaveManifest(manifest);

        StoreManifest loaded = store.LoadManifest();
        Assert.Single(loaded.Files);
        Assert.Equal("docs/hello.bin", loaded.Files[0].RelativePath);
        Assert.Equal(sha, loaded.Files[0].Sha256Hex);
        Assert.Equal(data.Length, loaded.Files[0].Size);
    }

    [Fact]
    public async Task InitStoreCreatesDeterministicFixtureSet()
    {
        var store = new ContentAddressedStore(_tempDir);
        StoreManifest manifest = store.InitializeSyntheticStore(new InitStoreOptions(
            SmallFileCount: 25,
            SmallUniqueBlobCount: 5,
            LargeFileMb: 1,
            TortureFileCount: 6,
            Seed: 12345));

        Assert.Equal(25 + 6 + 1, manifest.Files.Count);
        Assert.Contains(manifest.Files, f => f.Size == 0);
        Assert.Contains(manifest.Files, f => f.Size == 4095);
        Assert.Contains(manifest.Files, f => f.Size == 4097);
        Assert.Contains(manifest.Files, f => f.Size == 1024 * 1024);

        // Missing blob throws CloudStoreException with valid STATUS_CLOUD_FILE_* code
        var ex = await Assert.ThrowsAsync<CloudStoreException>(() =>
            store.ReadRangeAsync(new string('0', 64), 0, 4096, CancellationToken.None).AsTask());
        Assert.True(CloudStatus.IsCloudFileStatus(ex.CloudStatusCode));
    }
}
