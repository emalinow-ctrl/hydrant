using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Hydrant.Core;

/// <summary>Content plane: splits bytes into content-defined chunks.</summary>
public interface IChunker
{
    int MinSize { get; }

    int MaxSize { get; }

    /// <summary>Length of the next chunk at the start of <paramref name="data"/>. Returns data.Length when the rest fits in one chunk.</summary>
    int FindCutPoint(ReadOnlySpan<byte> data);
}

/// <summary><see cref="IChunker"/> over the Gear-hash <see cref="FastCdcChunker"/>.</summary>
public sealed class FastCdcGearChunker : IChunker
{
    public static FastCdcGearChunker Default { get; } = new();

    private readonly int _avgSize;

    public FastCdcGearChunker(
        int minSize = FastCdcChunker.DefaultMinSize,
        int avgSize = FastCdcChunker.DefaultAvgSize,
        int maxSize = FastCdcChunker.DefaultMaxSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(minSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(avgSize, minSize);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSize, avgSize);
        MinSize = minSize;
        _avgSize = avgSize;
        MaxSize = maxSize;
    }

    public int MinSize { get; }

    public int MaxSize { get; }

    public int FindCutPoint(ReadOnlySpan<byte> data) => FastCdcChunker.FindCutPoint(data, MinSize, _avgSize, MaxSize);
}

/// <summary>
/// Content plane: chunks stored by their SHA-256 digest. Shared by the local NVMe cache today and,
/// later, by delta uploads and the LAN peer cache.
/// </summary>
public interface IChunkStore
{
    bool Contains(ChunkDigest digest);

    /// <summary>Stores a chunk and returns its digest. <paramref name="alreadyStored"/> is true when the store had it.</summary>
    ChunkDigest Put(ReadOnlySpan<byte> chunk, out bool alreadyStored);

    /// <summary>Reads a chunk and checks it against its digest. Returns false when it is missing or corrupt.</summary>
    bool TryRead(ChunkDigest digest, Span<byte> destination, out int bytesRead);
}

/// <summary>One chunk of a file: where it sits and what it hashes to.</summary>
public readonly record struct ChunkRef(long Offset, int Length, ChunkDigest Digest);

/// <summary>
/// A file described as an ordered list of content-defined chunks with a Merkle root over their digests.
/// Two manifests with the same root describe the same bytes. Delta uploads compare manifests chunk by chunk.
/// </summary>
public sealed class ChunkManifest
{
    private const uint Magic = 0x3243_4D48; // "HMC2", little-endian
    private const int HeaderBytes = 4 + 8 + 4 + 32;
    private const int EntryBytes = 4 + 32;

    public ChunkManifest(long fileSize, IReadOnlyList<ChunkRef> chunks)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        long expected = 0;
        foreach (ChunkRef c in chunks)
        {
            if (c.Offset != expected || c.Length <= 0)
            {
                throw new ArgumentException("Chunks must be contiguous, non-empty and start at 0.", nameof(chunks));
            }
            expected += c.Length;
        }
        if (expected != fileSize)
        {
            throw new ArgumentException($"Chunks cover {expected} bytes but the file has {fileSize}.", nameof(fileSize));
        }
        FileSize = fileSize;
        Chunks = chunks;
        MerkleRoot = ComputeMerkleRoot(chunks);
    }

    public long FileSize { get; }

    public IReadOnlyList<ChunkRef> Chunks { get; }

    public ChunkDigest MerkleRoot { get; }

    /// <summary>Chunks <paramref name="data"/> with <paramref name="chunker"/> and hashes each chunk.</summary>
    public static ChunkManifest Build(ReadOnlySpan<byte> data, IChunker chunker)
    {
        ArgumentNullException.ThrowIfNull(chunker);
        var chunks = new List<ChunkRef>();
        Span<byte> hash = stackalloc byte[32];
        int offset = 0;
        while (offset < data.Length)
        {
            int len = chunker.FindCutPoint(data[offset..]);
            SHA256.HashData(data.Slice(offset, len), hash);
            chunks.Add(new ChunkRef(offset, len, ChunkDigest.FromSpan(hash)));
            offset += len;
        }
        return new ChunkManifest(data.Length, chunks);
    }

    /// <summary>Indexes of chunks in this manifest whose digest is not anywhere in <paramref name="baseManifest"/>.</summary>
    public List<int> ChangedSince(ChunkManifest? baseManifest)
    {
        var known = new HashSet<ChunkDigest>();
        if (baseManifest is not null)
        {
            foreach (ChunkRef c in baseManifest.Chunks)
            {
                known.Add(c.Digest);
            }
        }
        var changed = new List<int>();
        for (int i = 0; i < Chunks.Count; i++)
        {
            if (!known.Contains(Chunks[i].Digest))
            {
                changed.Add(i);
            }
        }
        return changed;
    }

    public byte[] Serialize()
    {
        byte[] buffer = new byte[HeaderBytes + Chunks.Count * EntryBytes];
        Span<byte> span = buffer;
        BinaryPrimitives.WriteUInt32LittleEndian(span, Magic);
        BinaryPrimitives.WriteInt64LittleEndian(span[4..], FileSize);
        BinaryPrimitives.WriteInt32LittleEndian(span[12..], Chunks.Count);
        MerkleRoot.WriteTo(span[16..48]);
        int pos = HeaderBytes;
        foreach (ChunkRef c in Chunks)
        {
            BinaryPrimitives.WriteInt32LittleEndian(span[pos..], c.Length);
            c.Digest.WriteTo(span.Slice(pos + 4, 32));
            pos += EntryBytes;
        }
        return buffer;
    }

    /// <summary>Reads a manifest written by <see cref="Serialize"/> and rejects it if its Merkle root does not match.</summary>
    public static ChunkManifest Deserialize(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderBytes || BinaryPrimitives.ReadUInt32LittleEndian(data) != Magic)
        {
            throw new InvalidDataException("Not a chunk manifest.");
        }
        long fileSize = BinaryPrimitives.ReadInt64LittleEndian(data[4..]);
        int count = BinaryPrimitives.ReadInt32LittleEndian(data[12..]);
        if (fileSize < 0 || count < 0 || (long)count * EntryBytes != data.Length - HeaderBytes)
        {
            throw new InvalidDataException("Chunk manifest length does not match its chunk count.");
        }
        ChunkDigest storedRoot = ChunkDigest.FromSpan(data[16..48]);
        var chunks = new List<ChunkRef>(count);
        long offset = 0;
        int pos = HeaderBytes;
        for (int i = 0; i < count; i++)
        {
            int len = BinaryPrimitives.ReadInt32LittleEndian(data[pos..]);
            if (len <= 0)
            {
                throw new InvalidDataException("Chunk manifest has an empty or negative chunk.");
            }
            chunks.Add(new ChunkRef(offset, len, ChunkDigest.FromSpan(data.Slice(pos + 4, 32))));
            offset += len;
            pos += EntryBytes;
        }
        ChunkManifest manifest;
        try
        {
            manifest = new ChunkManifest(fileSize, chunks);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException("Chunk manifest is inconsistent.", ex);
        }
        if (manifest.MerkleRoot != storedRoot)
        {
            throw new InvalidDataException("Chunk manifest Merkle root does not match its chunks.");
        }
        return manifest;
    }

    /// <summary>
    /// Binary SHA-256 Merkle tree over chunk digests. Leaves are prefixed 0x00 and inner nodes 0x01
    /// so a leaf can never be passed off as an inner node. An odd node is carried up unchanged.
    /// </summary>
    internal static ChunkDigest ComputeMerkleRoot(IReadOnlyList<ChunkRef> chunks)
    {
        Span<byte> buf = stackalloc byte[65];
        Span<byte> hash = stackalloc byte[32];
        if (chunks.Count == 0)
        {
            SHA256.HashData(ReadOnlySpan<byte>.Empty, hash);
            return ChunkDigest.FromSpan(hash);
        }

        var level = new ChunkDigest[chunks.Count];
        for (int i = 0; i < chunks.Count; i++)
        {
            buf[0] = 0x00;
            chunks[i].Digest.WriteTo(buf.Slice(1, 32));
            SHA256.HashData(buf[..33], hash);
            level[i] = ChunkDigest.FromSpan(hash);
        }

        int n = level.Length;
        while (n > 1)
        {
            int next = 0;
            for (int i = 0; i < n; i += 2)
            {
                if (i + 1 == n)
                {
                    level[next++] = level[i];
                    continue;
                }
                buf[0] = 0x01;
                level[i].WriteTo(buf.Slice(1, 32));
                level[i + 1].WriteTo(buf.Slice(33, 32));
                SHA256.HashData(buf, hash);
                level[next++] = ChunkDigest.FromSpan(hash);
            }
            n = next;
        }
        return level[0];
    }
}
