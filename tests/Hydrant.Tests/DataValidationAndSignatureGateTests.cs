using System.Security.Cryptography;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class DataValidationAndSignatureGateTests
{
    [Fact]
    public async Task VerifyHydratedRange_AcceptsValidMerkleSlicesAndRejectsSingleBitFlip()
    {
        byte[] payload = new byte[65_536 * 3 + 1234];
        Random.Shared.NextBytes(payload);

        var tree = MerkleTree.Build(payload, HydrantHashAlgorithm.Sha3_256);
        var identity = new FileIdentity(
            payload.Length,
            tree.RootHash,
            0,
            HydrantHashAlgorithm.Sha3_256,
            FileIdentityFlags.MerkleRoot);

        var verifier = new DataValidationVerifier(new ThrowingBlobStore());
        verifier.RegisterMerkleTree(identity.Sha256Hex, tree);

        // Verify middle 64 KB chunk with ZERO calls to the underlying blob store!
        byte[] cleanMid = payload.AsSpan(65_536, 65_536).ToArray();
        int okStatus = await verifier.VerifyHydratedRangeAsync(identity, 65_536, cleanMid);
        Assert.Equal(CloudStatus.STATUS_SUCCESS, okStatus);
        Assert.Equal(1, verifier.VerifiedChunks);

        // Verify tail EOF chunk
        byte[] cleanTail = payload.AsSpan(65_536 * 3, 1234).ToArray();
        Assert.Equal(CloudStatus.STATUS_SUCCESS, await verifier.VerifyHydratedRangeAsync(identity, 65_536 * 3, cleanTail));

        // Flip 1 bit in middle chunk -> must reject with STATUS_CLOUD_FILE_VALIDATION_FAILED
        cleanMid[19_999] ^= 0x01;
        int badStatus = await verifier.VerifyHydratedRangeAsync(identity, 65_536, cleanMid);
        Assert.Equal(CloudStatus.STATUS_CLOUD_FILE_VALIDATION_FAILED, badStatus);
        Assert.Equal(1, verifier.FailedValidations);
    }

    [Fact]
    public async Task VerifyHydratedRange_FallsBackToAuthoritativeStoreComparison()
    {
        string dir = Path.Combine(Path.GetTempPath(), "hydrant-val-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ContentAddressedStore(dir);
            var manifest = store.InitializeSyntheticStore(new InitStoreOptions(SmallFileCount: 1, LargeFileMb: 1, TortureFileCount: 0, Seed: 7));
            var entry = manifest.Files.First(f => f.Size >= 131_072);
            byte[] sha = Convert.FromHexString(entry.Sha256Hex);
            var identity = new FileIdentity(entry.Size, sha);

            var verifier = new DataValidationVerifier(store);
            byte[] slice = await store.ReadRangeAsync(entry.Sha256Hex, 65_536, 65_536, CancellationToken.None);
            Assert.Equal(CloudStatus.STATUS_SUCCESS, await verifier.VerifyHydratedRangeAsync(identity, 65_536, slice));

            slice[42] ^= 0x80;
            Assert.Equal(CloudStatus.STATUS_CLOUD_FILE_VALIDATION_FAILED, await verifier.VerifyHydratedRangeAsync(identity, 65_536, slice));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void HybridDetachedFileSignature_VerifiesAndRejectsTamperedManifest()
    {
        string dir = Path.Combine(Path.GetTempPath(), "hydrant-siggate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string manifestPath = Path.Combine(dir, "manifest.json");
            File.WriteAllText(manifestPath, "{\"files\":[{\"relativePath\":\"weights.safetensors\",\"size\":1048576}]}");

            var signer = HybridSigningKey.Generate();
            string pubPath = Path.Combine(dir, "signer.sigpub");
            File.WriteAllBytes(pubPath, signer.PublicOnly().Serialize());

            byte[] sig = signer.Sign(File.ReadAllBytes(manifestPath));
            File.WriteAllBytes(manifestPath + ".sig", sig);

            Assert.True(HybridSigningKey.VerifyDetachedFiles(manifestPath, pubPath));

            // Tamper manifest by 1 character -> verification fails
            File.WriteAllText(manifestPath, "{\"files\":[{\"relativePath\":\"weights.safetensors\",\"size\":1048577}]}");
            Assert.False(HybridSigningKey.VerifyDetachedFiles(manifestPath, pubPath));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class ThrowingBlobStore : IBlobStore
    {
        public ValueTask<byte[]> ReadRangeAsync(string sha256Hex, long offset, int length, CancellationToken cancellationToken)
            => throw new InvalidOperationException("Merkle proof fast path should not touch the store.");
    }
}
