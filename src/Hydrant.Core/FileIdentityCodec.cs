using System.Buffers.Binary;

namespace Hydrant.Core;

public readonly record struct FileIdentity(long FileSize, byte[] Sha256, ushort Flags = 0)
{
    public string Sha256Hex => Convert.ToHexStringLower(Sha256);
}

/// <summary>
/// Encodes placeholder identity as a fixed 48-byte binary blob:
/// [0..4) Magic "HYDR", [4..6) Version (1), [6..8) Flags, [8..16) Int64 FileSize (LE), [16..48) SHA-256 (32B).
/// Fits far below CF_PLACEHOLDER_MAX_FILE_IDENTITY_LENGTH (4096 bytes) with zero text parsing on callback hot paths.
/// </summary>
public static class FileIdentityCodec
{
    public const int EncodedLength = 48;
    public const ushort CurrentVersion = 1;
    private static ReadOnlySpan<byte> Magic => "HYDR"u8;

    public static byte[] Encode(long fileSize, ReadOnlySpan<byte> sha256, ushort flags = 0)
    {
        var buffer = new byte[EncodedLength];
        Encode(fileSize, sha256, buffer, flags);
        return buffer;
    }

    public static void Encode(long fileSize, ReadOnlySpan<byte> sha256, Span<byte> destination, ushort flags = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(fileSize);
        if (sha256.Length != 32)
        {
            throw new ArgumentException("SHA-256 digest must be exactly 32 bytes.", nameof(sha256));
        }
        if (destination.Length < EncodedLength)
        {
            throw new ArgumentException($"Destination buffer must be at least {EncodedLength} bytes.", nameof(destination));
        }

        Magic.CopyTo(destination);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[4..], CurrentVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[6..], flags);
        BinaryPrimitives.WriteInt64LittleEndian(destination[8..], fileSize);
        sha256.CopyTo(destination[16..]);
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out FileIdentity identity)
    {
        identity = default;
        if (source.Length < EncodedLength)
        {
            return false;
        }
        if (!source[..4].SequenceEqual(Magic))
        {
            return false;
        }

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(source[4..]);
        if (version != CurrentVersion)
        {
            return false;
        }

        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(source[6..]);
        long fileSize = BinaryPrimitives.ReadInt64LittleEndian(source[8..]);
        if (fileSize < 0)
        {
            return false;
        }

        var sha = source.Slice(16, 32).ToArray();
        identity = new FileIdentity(fileSize, sha, flags);
        return true;
    }
}
