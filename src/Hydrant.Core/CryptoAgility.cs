using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace Hydrant.Core;

public enum HydrantHashAlgorithm : byte
{
    Sha256 = 0,
    Sha3_256 = 1,
    Shake256 = 2,
    Sha512_256 = 3,
}

/// <summary>
/// Crypto-agile 256-bit hashing and 64 KB binary Merkle tree verification.
/// Uses OS hardware-accelerated SHA3_256 / Shake256 when available and includes a self-contained
/// FIPS 202 Keccak-f[1600] sponge fallback so SHA-3 and SHAKE256 work identically on every OS/OpenSSL build.
/// </summary>
public static class CryptoAgility
{
    public const int DigestBytes = 32;
    public const int DefaultMerkleChunkSize = 65_536;

    public static byte[] Hash256(HydrantHashAlgorithm algorithm, ReadOnlySpan<byte> data)
    {
        var dest = new byte[DigestBytes];
        Hash256(algorithm, data, dest);
        return dest;
    }

    public static void Hash256(HydrantHashAlgorithm algorithm, ReadOnlySpan<byte> data, Span<byte> destination)
    {
        if (destination.Length < DigestBytes)
        {
            throw new ArgumentException("Destination must be at least 32 bytes.", nameof(destination));
        }

        Span<byte> out32 = destination[..DigestBytes];
        switch (algorithm)
        {
            case HydrantHashAlgorithm.Sha256:
                SHA256.HashData(data, out32);
                break;

            case HydrantHashAlgorithm.Sha3_256:
                if (SHA3_256.IsSupported)
                {
                    SHA3_256.HashData(data, out32);
                }
                else
                {
                    KeccakSponge256(data, domainSuffix: 0x06, out32);
                }
                break;

            case HydrantHashAlgorithm.Shake256:
                if (Shake256.IsSupported)
                {
                    Shake256.HashData(data, out32);
                }
                else
                {
                    KeccakSponge256(data, domainSuffix: 0x1F, out32);
                }
                break;

            case HydrantHashAlgorithm.Sha512_256:
                Span<byte> full64 = stackalloc byte[64];
                SHA512.HashData(data, full64);
                full64[..DigestBytes].CopyTo(out32);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Unsupported hash algorithm.");
        }
    }

    public static void HashLeaf(HydrantHashAlgorithm algorithm, ReadOnlySpan<byte> chunk, Span<byte> destination)
    {
        // Domain separation prefix 0x00 prevents second-preimage collision with internal nodes (0x01)
        byte[] buf = System.Buffers.ArrayPool<byte>.Shared.Rent(chunk.Length + 1);
        try
        {
            buf[0] = 0x00;
            chunk.CopyTo(buf.AsSpan(1));
            Hash256(algorithm, buf.AsSpan(0, chunk.Length + 1), destination);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buf);
        }
    }

    public static void HashInternalNode(
        HydrantHashAlgorithm algorithm,
        ReadOnlySpan<byte> left32,
        ReadOnlySpan<byte> right32,
        Span<byte> destination)
    {
        Span<byte> combined = stackalloc byte[1 + DigestBytes * 2];
        combined[0] = 0x01;
        left32[..DigestBytes].CopyTo(combined.Slice(1, DigestBytes));
        right32[..DigestBytes].CopyTo(combined.Slice(1 + DigestBytes, DigestBytes));
        Hash256(algorithm, combined, destination);
    }

    /// <summary>
    /// Pure-managed FIPS 202 Keccak-f[1600] sponge with rate = 136 bytes (1088 bits, capacity 512 bits)
    /// producing a 32-byte digest for SHA3-256 (domain 0x06) or SHAKE256 (domain 0x1F).
    /// </summary>
    internal static void KeccakSponge256(ReadOnlySpan<byte> input, byte domainSuffix, Span<byte> out32)
    {
        const int RateBytes = 136; // (1600 - 512) / 8
        Span<ulong> state = stackalloc ulong[25];
        state.Clear();

        int offset = 0;
        while (input.Length - offset >= RateBytes)
        {
            XorBlock(state, input.Slice(offset, RateBytes));
            KeccakF1600(state);
            offset += RateBytes;
        }

        Span<byte> lastBlock = stackalloc byte[RateBytes];
        lastBlock.Clear();
        int rem = input.Length - offset;
        if (rem > 0)
        {
            input.Slice(offset, rem).CopyTo(lastBlock);
        }
        lastBlock[rem] ^= domainSuffix;
        lastBlock[RateBytes - 1] ^= 0x80;
        XorBlock(state, lastBlock);
        KeccakF1600(state);

        for (int i = 0; i < 4; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(out32.Slice(i * 8, 8), state[i]);
        }
    }

    private static void XorBlock(Span<ulong> state, ReadOnlySpan<byte> block136)
    {
        for (int i = 0; i < 17; i++)
        {
            state[i] ^= BinaryPrimitives.ReadUInt64LittleEndian(block136.Slice(i * 8, 8));
        }
    }

    private static ReadOnlySpan<ulong> RoundConstants =>
    [
        0x0000000000000001UL, 0x0000000000008082UL, 0x800000000000808aUL, 0x8000000080008000UL,
        0x000000000000808bUL, 0x0000000080000001UL, 0x8000000080008081UL, 0x8000000000008009UL,
        0x000000000000008aUL, 0x0000000000000088UL, 0x0000000080008009UL, 0x000000008000000aUL,
        0x000000008000808bUL, 0x800000000000008bUL, 0x8000000000008089UL, 0x8000000000008003UL,
        0x8000000000008002UL, 0x8000000000000080UL, 0x000000000000800aUL, 0x800000008000000aUL,
        0x8000000080008081UL, 0x8000000000008080UL, 0x0000000080000001UL, 0x8000000080008008UL,
    ];

    private static ReadOnlySpan<int> RhoOffsets =>
    [
        0, 1, 62, 28, 27,
        36, 44, 6, 55, 20,
        3, 10, 43, 25, 39,
        41, 45, 15, 21, 8,
        18, 2, 61, 56, 14,
    ];

    private static void KeccakF1600(Span<ulong> a)
    {
        Span<ulong> c = stackalloc ulong[5];
        Span<ulong> d = stackalloc ulong[5];
        Span<ulong> b = stackalloc ulong[25];
        var rc = RoundConstants;
        var rho = RhoOffsets;

        for (int round = 0; round < 24; round++)
        {
            for (int x = 0; x < 5; x++)
            {
                c[x] = a[x] ^ a[x + 5] ^ a[x + 10] ^ a[x + 15] ^ a[x + 20];
            }
            for (int x = 0; x < 5; x++)
            {
                d[x] = c[(x + 4) % 5] ^ BitOperations.RotateLeft(c[(x + 1) % 5], 1);
            }
            for (int y = 0; y < 25; y += 5)
            {
                for (int x = 0; x < 5; x++)
                {
                    a[y + x] ^= d[x];
                }
            }
            for (int y = 0; y < 5; y++)
            {
                for (int x = 0; x < 5; x++)
                {
                    int newX = y;
                    int newY = (2 * x + 3 * y) % 5;
                    b[newY * 5 + newX] = BitOperations.RotateLeft(a[y * 5 + x], rho[y * 5 + x]);
                }
            }
            for (int y = 0; y < 25; y += 5)
            {
                for (int x = 0; x < 5; x++)
                {
                    a[y + x] = b[y + x] ^ ((~b[y + ((x + 1) % 5)]) & b[y + ((x + 2) % 5)]);
                }
            }
            a[0] ^= rc[round];
        }
    }
}

/// <summary>
/// Binary Merkle tree over fixed-size (default 64 KB) chunks enabling O(log N) cryptographic
/// verification of individual byte-range reads inside multi-gigabyte placeholders.
/// </summary>
public sealed class MerkleTree
{
    public HydrantHashAlgorithm Algorithm { get; }
    public int ChunkSize { get; }
    public long TotalSize { get; }
    public int LeafCount { get; }
    public byte[] RootHash { get; }
    public string RootHex => Convert.ToHexStringLower(RootHash);

    private readonly List<byte[]> _levels; // _levels[0] = leaves, _levels[^1] = [root]

    private MerkleTree(
        HydrantHashAlgorithm algorithm,
        int chunkSize,
        long totalSize,
        int leafCount,
        List<byte[]> levels)
    {
        Algorithm = algorithm;
        ChunkSize = chunkSize;
        TotalSize = totalSize;
        LeafCount = leafCount;
        _levels = levels;
        RootHash = levels[^1][..CryptoAgility.DigestBytes];
    }

    public static MerkleTree Build(
        ReadOnlySpan<byte> data,
        HydrantHashAlgorithm algorithm = HydrantHashAlgorithm.Sha3_256,
        int chunkSize = CryptoAgility.DefaultMerkleChunkSize)
    {
        if (chunkSize <= 0 || chunkSize % 4096 != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize), "Merkle chunk size must be a positive multiple of 4096.");
        }

        if (data.IsEmpty)
        {
            byte[] emptyLeaf = new byte[CryptoAgility.DigestBytes];
            CryptoAgility.HashLeaf(algorithm, [], emptyLeaf);
            return new MerkleTree(algorithm, chunkSize, 0, 1, [emptyLeaf]);
        }

        int leafCount = (data.Length + chunkSize - 1) / chunkSize;
        byte[] level0 = new byte[leafCount * CryptoAgility.DigestBytes];
        for (int i = 0; i < leafCount; i++)
        {
            int start = i * chunkSize;
            int len = Math.Min(chunkSize, data.Length - start);
            CryptoAgility.HashLeaf(algorithm, data.Slice(start, len), level0.AsSpan(i * CryptoAgility.DigestBytes, CryptoAgility.DigestBytes));
        }

        return BuildFromLeaves(level0, leafCount, data.Length, algorithm, chunkSize);
    }

    public static MerkleTree BuildFromLeaves(
        byte[] concatenatedLeafHashes,
        int leafCount,
        long totalSize,
        HydrantHashAlgorithm algorithm = HydrantHashAlgorithm.Sha3_256,
        int chunkSize = CryptoAgility.DefaultMerkleChunkSize)
    {
        if (leafCount <= 0 || concatenatedLeafHashes.Length != leafCount * CryptoAgility.DigestBytes)
        {
            throw new ArgumentException("Invalid concatenated leaf hashes length.");
        }

        var levels = new List<byte[]> { concatenatedLeafHashes };
        byte[] current = concatenatedLeafHashes;
        int count = leafCount;

        while (count > 1)
        {
            int parentCount = (count + 1) / 2;
            byte[] next = new byte[parentCount * CryptoAgility.DigestBytes];
            for (int p = 0; p < parentCount; p++)
            {
                int leftIdx = p * 2;
                int rightIdx = Math.Min(count - 1, leftIdx + 1);
                var left = current.AsSpan(leftIdx * CryptoAgility.DigestBytes, CryptoAgility.DigestBytes);
                var right = current.AsSpan(rightIdx * CryptoAgility.DigestBytes, CryptoAgility.DigestBytes);
                CryptoAgility.HashInternalNode(algorithm, left, right, next.AsSpan(p * CryptoAgility.DigestBytes, CryptoAgility.DigestBytes));
            }
            levels.Add(next);
            current = next;
            count = parentCount;
        }

        return new MerkleTree(algorithm, chunkSize, totalSize, leafCount, levels);
    }

    public ReadOnlySpan<byte> GetLeafHash(int chunkIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(chunkIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(chunkIndex, LeafCount);
        return _levels[0].AsSpan(chunkIndex * CryptoAgility.DigestBytes, CryptoAgility.DigestBytes);
    }

    public byte[] GetConcatenatedLeaves() => _levels[0].ToArray();

    /// <summary>
    /// Produces the concatenated 32-byte sibling hashes along the Merkle path for <paramref name="chunkIndex"/>.
    /// </summary>
    public byte[] GetInclusionProof(int chunkIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(chunkIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(chunkIndex, LeafCount);

        int depth = _levels.Count - 1;
        if (depth == 0)
        {
            return [];
        }

        byte[] proof = new byte[depth * CryptoAgility.DigestBytes];
        int idx = chunkIndex;
        for (int lvl = 0; lvl < depth; lvl++)
        {
            byte[] layer = _levels[lvl];
            int layerCount = layer.Length / CryptoAgility.DigestBytes;
            int sibling = (idx % 2 == 0) ? Math.Min(layerCount - 1, idx + 1) : (idx - 1);
            layer.AsSpan(sibling * CryptoAgility.DigestBytes, CryptoAgility.DigestBytes)
                .CopyTo(proof.AsSpan(lvl * CryptoAgility.DigestBytes, CryptoAgility.DigestBytes));
            idx /= 2;
        }
        return proof;
    }

    public static bool VerifyChunkWithProof(
        ReadOnlySpan<byte> chunkBytes,
        int chunkIndex,
        int totalLeafCount,
        ReadOnlySpan<byte> proofSiblings,
        ReadOnlySpan<byte> expectedRoot32,
        HydrantHashAlgorithm algorithm = HydrantHashAlgorithm.Sha3_256)
    {
        if (expectedRoot32.Length != CryptoAgility.DigestBytes || chunkIndex < 0 || chunkIndex >= totalLeafCount)
        {
            return false;
        }
        if (proofSiblings.Length % CryptoAgility.DigestBytes != 0)
        {
            return false;
        }

        Span<byte> acc = stackalloc byte[CryptoAgility.DigestBytes];
        CryptoAgility.HashLeaf(algorithm, chunkBytes, acc);

        int idx = chunkIndex;
        int count = totalLeafCount;
        int depth = proofSiblings.Length / CryptoAgility.DigestBytes;
        for (int lvl = 0; lvl < depth; lvl++)
        {
            var sib = proofSiblings.Slice(lvl * CryptoAgility.DigestBytes, CryptoAgility.DigestBytes);
            if (idx % 2 == 0)
            {
                CryptoAgility.HashInternalNode(algorithm, acc, sib, acc);
            }
            else
            {
                CryptoAgility.HashInternalNode(algorithm, sib, acc, acc);
            }
            idx /= 2;
            count = (count + 1) / 2;
        }

        return count == 1 && CryptographicOperations.FixedTimeEquals(acc, expectedRoot32);
    }
}
