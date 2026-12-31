using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class ContentPlaneTests
{
    [Fact]
    public void GearChunker_MatchesFastCdcChunker()
    {
        byte[] data = new byte[2 * 1024 * 1024];
        new Random(11).NextBytes(data);

        var expected = new List<(int Offset, int Length)>();
        FastCdcChunker.Chunk(data, expected);

        ChunkManifest manifest = ChunkManifest.Build(data, FastCdcGearChunker.Default);
        Assert.Equal(expected.Count, manifest.Chunks.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].Offset, manifest.Chunks[i].Offset);
            Assert.Equal(expected[i].Length, manifest.Chunks[i].Length);
        }
        Assert.Equal(data.Length, manifest.FileSize);
    }

    [Fact]
    public void Manifest_RoundTripsAndRejectsTampering()
    {
        byte[] data = new byte[700_000];
        new Random(12).NextBytes(data);
        ChunkManifest manifest = ChunkManifest.Build(data, FastCdcGearChunker.Default);

        byte[] bytes = manifest.Serialize();
        ChunkManifest back = ChunkManifest.Deserialize(bytes);
        Assert.Equal(manifest.MerkleRoot, back.MerkleRoot);
        Assert.Equal(manifest.Chunks, back.Chunks);

        byte[] flipped = (byte[])bytes.Clone();
        flipped[^1] ^= 0x01; // last chunk digest
        Assert.Throws<InvalidDataException>(() => ChunkManifest.Deserialize(flipped));

        byte[] truncated = bytes[..^1];
        Assert.Throws<InvalidDataException>(() => ChunkManifest.Deserialize(truncated));
    }

    [Fact]
    public void Manifest_ChangedSinceFindsOnlyEditedChunks()
    {
        byte[] v1 = new byte[3 * 1024 * 1024];
        new Random(13).NextBytes(v1);
        byte[] v2 = (byte[])v1.Clone();
        for (int i = 1_500_000; i < 1_500_100; i++)
        {
            v2[i] ^= 0xFF;
        }

        ChunkManifest m1 = ChunkManifest.Build(v1, FastCdcGearChunker.Default);
        ChunkManifest m2 = ChunkManifest.Build(v2, FastCdcGearChunker.Default);

        List<int> changed = m2.ChangedSince(m1);
        Assert.InRange(changed.Count, 1, 3);
        Assert.NotEqual(m1.MerkleRoot, m2.MerkleRoot);
        Assert.Equal(m2.Chunks.Count, m2.ChangedSince(null).Count);
        Assert.Empty(m1.ChangedSince(m1));
    }

    [Fact]
    public void MerkleRoot_DependsOnChunkOrder()
    {
        var a = new ChunkDigest(1, 2, 3, 4);
        var b = new ChunkDigest(5, 6, 7, 8);
        var ab = new ChunkManifest(20, [new ChunkRef(0, 10, a), new ChunkRef(10, 10, b)]);
        var ba = new ChunkManifest(20, [new ChunkRef(0, 10, b), new ChunkRef(10, 10, a)]);
        Assert.NotEqual(ab.MerkleRoot, ba.MerkleRoot);
        Assert.Throws<ArgumentException>(() => new ChunkManifest(25, [new ChunkRef(0, 10, a), new ChunkRef(10, 10, b)]));
    }

    [Fact]
    public void DedupPool_WorksAsChunkStore()
    {
        string dir = Path.Combine(Path.GetTempPath(), "hydrant-chunkstore-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var pool = new FastCdcDedupPool(dir);
            IChunkStore store = pool;
            byte[] chunk = new byte[40_000];
            new Random(14).NextBytes(chunk);

            ChunkDigest d = store.Put(chunk, out bool first);
            Assert.False(first);
            Assert.True(store.Contains(d));
            Assert.Equal(d, store.Put(chunk, out bool second));
            Assert.True(second);

            byte[] back = new byte[chunk.Length];
            Assert.True(store.TryRead(d, back, out int n));
            Assert.Equal(chunk.Length, n);
            Assert.Equal(chunk, back);
            Assert.False(store.Contains(new ChunkDigest(9, 9, 9, 9)));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
