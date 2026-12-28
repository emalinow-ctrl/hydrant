using System.Buffers.Binary;

namespace Hydrant.Core;

[Flags]
public enum FileIdentityFlags : byte
{
    None = 0x00,
    MerkleRoot = 0x01,
    PostQuantumEncrypted = 0x02,
}

public readonly record struct FileIdentity(
    long FileSize,
    byte[] Sha256,
    ushort Flags = 0,
    HydrantHashAlgorithm HashAlgorithm = HydrantHashAlgorithm.Sha256,
    FileIdentityFlags IdentityFlags = FileIdentityFlags.None)
{
    public string Sha256Hex => Convert.ToHexStringLower(Sha256);
    public ReadOnlySpan<byte> RootDigest => Sha256;
}

/// <summary>
/// Encodes placeholder identity as a fixed 48-byte binary blob:
/// v1: [0..4) "HYDR", [4..6) Version=1, [6..8) Flags, [8..16) Int64 FileSize (LE), [16..48) 32B SHA-256.
/// v2: [0..4) "HYDR", [4..6) Version=2, [6] HashAlgorithm, [7] FileIdentityFlags, [8..16) Int64 FileSize, [16..48) 32B RootDigest.
/// Fits in 48 bytes (far below CF_PLACEHOLDER_MAX_FILE_IDENTITY_LENGTH = 4096) with zero text parsing on callback hot paths.
/// </summary>
public static class FileIdentityCodec
{
    public const int EncodedLength = 48;
    public const ushort VersionV1 = 1;
    public const ushort CurrentVersion = 2;
    private static ReadOnlySpan<byte> Magic => "HYDR"u8;

    public static byte[] Encode(long fileSize, ReadOnlySpan<byte> sha256, ushort flags = 0)
    {
        var buffer = new byte[EncodedLength];
        Encode(fileSize, sha256, buffer, flags);
        return buffer;
    }

    public static void Encode(long fileSize, ReadOnlySpan<byte> sha256, Span<byte> destination, ushort flags = 0)
    {
        ValidateInputs(fileSize, sha256, destination);
        Magic.CopyTo(destination);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[4..], VersionV1);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[6..], flags);
        BinaryPrimitives.WriteInt64LittleEndian(destination[8..], fileSize);
        sha256.CopyTo(destination[16..]);
    }

    public static byte[] EncodeV2(
        long fileSize,
        ReadOnlySpan<byte> rootDigest32,
        HydrantHashAlgorithm hashAlgorithm = HydrantHashAlgorithm.Sha3_256,
        FileIdentityFlags identityFlags = FileIdentityFlags.MerkleRoot)
    {
        var buffer = new byte[EncodedLength];
        EncodeV2(fileSize, rootDigest32, buffer, hashAlgorithm, identityFlags);
        return buffer;
    }

    public static void EncodeV2(
        long fileSize,
        ReadOnlySpan<byte> rootDigest32,
        Span<byte> destination,
        HydrantHashAlgorithm hashAlgorithm = HydrantHashAlgorithm.Sha3_256,
        FileIdentityFlags identityFlags = FileIdentityFlags.MerkleRoot)
    {
        ValidateInputs(fileSize, rootDigest32, destination);
        Magic.CopyTo(destination);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[4..], CurrentVersion);
        destination[6] = (byte)hashAlgorithm;
        destination[7] = (byte)identityFlags;
        BinaryPrimitives.WriteInt64LittleEndian(destination[8..], fileSize);
        rootDigest32.CopyTo(destination[16..]);
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out FileIdentity identity)
    {
        identity = default;
        if (source.Length < EncodedLength || !source[..4].SequenceEqual(Magic))
        {
            return false;
        }

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(source[4..]);
        long fileSize = BinaryPrimitives.ReadInt64LittleEndian(source[8..]);
        if (fileSize < 0)
        {
            return false;
        }

        if (version == VersionV1)
        {
            ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(source[6..]);
            var sha = source.Slice(16, 32).ToArray();
            identity = new FileIdentity(fileSize, sha, flags, HydrantHashAlgorithm.Sha256, FileIdentityFlags.None);
            return true;
        }

        if (version == CurrentVersion)
        {
            byte algRaw = source[6];
            if (algRaw > (byte)HydrantHashAlgorithm.Sha512_256)
            {
                return false;
            }
            var alg = (HydrantHashAlgorithm)algRaw;
            var idFlags = (FileIdentityFlags)source[7];
            ushort rawFlags = BinaryPrimitives.ReadUInt16LittleEndian(source[6..]);
            var digest = source.Slice(16, 32).ToArray();
            identity = new FileIdentity(fileSize, digest, rawFlags, alg, idFlags);
            return true;
        }

        return false;
    }

    private static void ValidateInputs(long fileSize, ReadOnlySpan<byte> digest, Span<byte> destination)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(fileSize);
        if (digest.Length != 32)
        {
            throw new ArgumentException("Root digest must be exactly 32 bytes.", nameof(digest));
        }
        if (destination.Length < EncodedLength)
        {
            throw new ArgumentException($"Destination buffer must be at least {EncodedLength} bytes.", nameof(destination));
        }
    }
}
