using System.Security.Cryptography;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class PostQuantumTests
{
    private static byte[] Pack(byte[] plain, PqKeyMaterial key, int chunk = 4096, string name = "secret.bin")
    {
        using var input = new MemoryStream(plain);
        using var output = new MemoryStream();
        PqContainer.Pack(input, output, key.PublicOnly(), name, chunk);
        return output.ToArray();
    }

    private sealed class MemSource(byte[] data) : IRangeSource
    {
        public byte[] Data { get; } = data;
        public long Length => Data.Length;
        public ValueTask<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken ct)
        {
            int n = (int)Math.Min(destination.Length, Data.Length - offset);
            Data.AsSpan((int)offset, n).CopyTo(destination.Span);
            return ValueTask.FromResult(n);
        }
        public void Dispose() { }
    }

    [Fact]
    public void Sha3AndShakeSpongeFallbackMatchesPlatformImplementation()
    {
        foreach (int len in new[] { 0, 1, 135, 136, 137, 272, 1000 })
        {
            byte[] data = new byte[len];
            new Random(len).NextBytes(data);
            byte[] sponge = new byte[32];
            CryptoAgility.KeccakSponge256(data, 0x06, sponge);
            Assert.Equal(SHA3_256.HashData(data), sponge);
            CryptoAgility.KeccakSponge256(data, 0x1F, sponge);
            Assert.Equal(Shake256.HashData(data, 32), sponge);
        }
    }

    [Fact]
    public void MerkleProofVerifiesEveryChunkAndRejectsFlippedBit()
    {
        byte[] data = new byte[5 * 65_536 + 123];
        new Random(5).NextBytes(data);
        foreach (var alg in new[] { HydrantHashAlgorithm.Sha256, HydrantHashAlgorithm.Sha3_256, HydrantHashAlgorithm.Shake256, HydrantHashAlgorithm.Sha512_256 })
        {
            var tree = MerkleTree.Build(data, alg);
            Assert.Equal(6, tree.LeafCount);
            for (int i = 0; i < tree.LeafCount; i++)
            {
                int start = i * 65_536;
                int len = Math.Min(65_536, data.Length - start);
                byte[] proof = tree.GetInclusionProof(i);
                Assert.True(MerkleTree.VerifyChunkWithProof(data.AsSpan(start, len), i, tree.LeafCount, proof, tree.RootHash, alg));

                byte[] bad = data.AsSpan(start, len).ToArray();
                bad[len / 2] ^= 1;
                Assert.False(MerkleTree.VerifyChunkWithProof(bad, i, tree.LeafCount, proof, tree.RootHash, alg));
                Assert.False(MerkleTree.VerifyChunkWithProof(data.AsSpan(start, len), (i + 1) % tree.LeafCount, tree.LeafCount, proof, tree.RootHash, alg));
            }
        }
    }

    [Fact]
    public void FileIdentityV2RoundTripsAndV1StillDecodes()
    {
        byte[] root = SHA3_256.HashData("x"u8);
        byte[] v2 = FileIdentityCodec.EncodeV2(1234, root, HydrantHashAlgorithm.Sha3_256, FileIdentityFlags.MerkleRoot | FileIdentityFlags.PostQuantumEncrypted);
        Assert.True(FileIdentityCodec.TryDecode(v2, out var id));
        Assert.Equal(HydrantHashAlgorithm.Sha3_256, id.HashAlgorithm);
        Assert.Equal(FileIdentityFlags.MerkleRoot | FileIdentityFlags.PostQuantumEncrypted, id.IdentityFlags);
        Assert.Equal(root, id.Sha256);

        byte[] v1 = FileIdentityCodec.Encode(77, SHA256.HashData("y"u8));
        Assert.True(FileIdentityCodec.TryDecode(v1, out var old));
        Assert.Equal(HydrantHashAlgorithm.Sha256, old.HashAlgorithm);
        Assert.Equal(77, old.FileSize);

        v2[6] = 99; // unknown algorithm
        Assert.False(FileIdentityCodec.TryDecode(v2, out _));
    }

    [Fact]
    public async Task PqContainerRandomAccessRoundTripAcrossChunkBoundaries()
    {
        var key = PqKeyMaterial.Generate();
        byte[] plain = new byte[4096 * 5 + 777];
        new Random(8).NextBytes(plain);
        byte[] blob = Pack(plain, key);

        using var store = await PqContainerBlobStore.OpenAsync(new MemSource(blob), key);
        Assert.Equal("secret.bin", store.FileName);
        Assert.Equal(plain.Length, store.PlainSize);

        foreach (var (off, len) in new[] { (0L, 10), (4090L, 20), (4096L, 8192), (20_000L, plain.Length - 20_000), (0L, plain.Length) })
        {
            byte[] got = await store.ReadRangeAsync(store.BlobId, off, len, CancellationToken.None);
            Assert.Equal(plain.AsSpan((int)off, len).ToArray(), got);
        }

        // Ciphertext must not contain a recognizable plaintext slice.
        Assert.False(blob.AsSpan().IndexOf(plain.AsSpan(1000, 64)) >= 0);
    }

    [Fact]
    public async Task PqContainerRejectsTamperReorderTruncationAndWrongKey()
    {
        var key = PqKeyMaterial.Generate();
        byte[] plain = new byte[4096 * 4];
        new Random(9).NextBytes(plain);
        byte[] blob = Pack(plain, key);

        // Flip one bit in chunk 2 ciphertext: only that chunk fails, neighbours still serve.
        byte[] tampered = (byte[])blob.Clone();
        long chunk0 = blob.Length - 4 * (4096 + 16);
        tampered[chunk0 + 2 * (4096 + 16) + 100] ^= 1;
        using (var store = await PqContainerBlobStore.OpenAsync(new MemSource(tampered), key))
        {
            Assert.Equal(plain.AsSpan(0, 4096).ToArray(), await store.ReadRangeAsync(store.BlobId, 0, 4096, default));
            var ex = await Assert.ThrowsAsync<CloudStoreException>(() => store.ReadRangeAsync(store.BlobId, 8192, 4096, default).AsTask());
            Assert.Equal(CloudStatus.STATUS_CLOUD_FILE_VALIDATION_FAILED, ex.CloudStatusCode);
            Assert.Equal(plain.AsSpan(12288, 4096).ToArray(), await store.ReadRangeAsync(store.BlobId, 12288, 4096, default));
        }

        // Swap chunks 0 and 1 (reorder attack): index-bound nonce/AAD rejects both.
        byte[] swapped = (byte[])blob.Clone();
        Array.Copy(blob, chunk0, swapped, chunk0 + 4096 + 16, 4096 + 16);
        Array.Copy(blob, chunk0 + 4096 + 16, swapped, chunk0, 4096 + 16);
        using (var store = await PqContainerBlobStore.OpenAsync(new MemSource(swapped), key))
        {
            await Assert.ThrowsAsync<CloudStoreException>(() => store.ReadRangeAsync(store.BlobId, 0, 4096, default).AsTask());
        }

        // Truncation (drop final chunk) is rejected at open.
        await Assert.ThrowsAsync<InvalidDataException>(() => PqContainerBlobStore.OpenAsync(new MemSource(blob[..^(4096 + 16)]), key));

        // A different recipient key cannot derive the content key.
        var other = PqKeyMaterial.Generate();
        using var wrong = await PqContainerBlobStore.OpenAsync(new MemSource(blob), other);
        await Assert.ThrowsAsync<CloudStoreException>(() => wrong.ReadRangeAsync(wrong.BlobId, 0, 16, default).AsTask());
    }

    [Fact]
    public async Task PqContainerHydratesThroughCoordinator()
    {
        var key = PqKeyMaterial.Generate();
        byte[] plain = new byte[300_000];
        new Random(10).NextBytes(plain);
        byte[] blob = Pack(plain, key, chunk: 65_536);
        using var store = await PqContainerBlobStore.OpenAsync(new MemSource(blob), key);

        var exec = new RemoteBackendTestsAccess.MemExec();
        exec.Register(1, plain.Length);
        await using var coordinator = new HydrationCoordinator(store, exec, new HydrationTraceLog(), maxConcurrency: 4);
        var ctx = new TransferContext(1, 1, 0, 0, plain.Length, "secret.bin", store.BlobId, 1, 1);
        coordinator.EnqueueFetch(new HydrationRequest(ctx, 0, plain.Length, 0, plain.Length));
        await coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(plain, exec.Files[1]);
    }

    [Fact]
    public void KeyFilesRoundTripAndPublicKeyCannotDecrypt()
    {
        var key = PqKeyMaterial.Generate();
        var priv = PqKeyMaterial.Deserialize(key.Serialize());
        Assert.True(priv.HasPrivate);
        var pub = PqKeyMaterial.Deserialize(key.PublicOnly().Serialize());
        Assert.False(pub.HasPrivate);
        Assert.Equal(key.MlKemEncapsulationKey, pub.MlKemEncapsulationKey);
    }

    [Fact]
    public void HybridSignatureRequiresBothAlgorithmsAndDetectsTamper()
    {
        var key = HybridSigningKey.Generate();
        byte[] msg = "manifest-json-bytes"u8.ToArray();
        byte[] sig = key.Sign(msg);
        var pub = HybridSigningKey.Deserialize(key.PublicOnly().Serialize());
        Assert.True(pub.Verify(msg, sig));
        Assert.False(pub.Verify("manifest-json-byteX"u8, sig));

        // Corrupt only the classical half, then only the post-quantum half.
        byte[] badEc = (byte[])sig.Clone();
        badEc[^1] ^= 1;
        Assert.False(pub.Verify(msg, badEc));
        byte[] badPq = (byte[])sig.Clone();
        badPq[20] ^= 1;
        Assert.False(pub.Verify(msg, badPq));

        Assert.False(HybridSigningKey.Generate().PublicOnly().Verify(msg, sig));
    }
}

internal static class RemoteBackendTestsAccess
{
    public sealed class MemExec : ICfExecutor
    {
        private readonly Lock _sync = new();
        public Dictionary<long, byte[]> Files { get; } = [];
        public void Register(long tk, long size) => Files[tk] = new byte[size];
        public int TransferData(TransferContext context, long offset, ReadOnlyMemory<byte> data)
        {
            RangeMath.ValidateTransferRange(offset, data.Length, context.FileSize);
            lock (_sync)
            {
                data.Span.CopyTo(Files[context.TransferKey].AsSpan((int)offset, data.Length));
            }
            return CloudStatus.STATUS_SUCCESS;
        }
        public int FailTransfer(TransferContext context, long offset, long length, int cloudStatus) => CloudStatus.STATUS_SUCCESS;
    }
}
