using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Hydrant.Core;

/// <summary>Hybrid post-quantum recipient key: NIST FIPS 203 ML-KEM-768 + classical ECDH P-384.</summary>
public sealed class PqKeyMaterial
{
    public byte[] MlKemEncapsulationKey { get; init; } = [];
    public byte[] MlKemDecapsulationKey { get; init; } = [];
    public byte[] EcdhSpki { get; init; } = [];
    public byte[] EcdhPkcs8 { get; init; } = [];

    public bool HasPrivate => MlKemDecapsulationKey.Length > 0 && EcdhPkcs8.Length > 0;

    public static PqKeyMaterial Generate()
    {
        using var kem = MLKem.GenerateKey(MLKemAlgorithm.MLKem768);
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP384);
        return new PqKeyMaterial
        {
            MlKemEncapsulationKey = kem.ExportEncapsulationKey(),
            MlKemDecapsulationKey = kem.ExportDecapsulationKey(),
            EcdhSpki = ecdh.ExportSubjectPublicKeyInfo(),
            EcdhPkcs8 = ecdh.ExportPkcs8PrivateKey(),
        };
    }

    public PqKeyMaterial PublicOnly() => new()
    {
        MlKemEncapsulationKey = MlKemEncapsulationKey,
        EcdhSpki = EcdhSpki,
    };

    public byte[] Serialize() => PqKeyFile.Write("HPQK", HasPrivate ? (byte)1 : (byte)0,
        MlKemEncapsulationKey, HasPrivate ? MlKemDecapsulationKey : [], EcdhSpki, HasPrivate ? EcdhPkcs8 : []);

    public static PqKeyMaterial Deserialize(ReadOnlySpan<byte> data)
    {
        var f = PqKeyFile.Read(data, expectedMagic: "HPQK"u8, fieldCount: 4);
        return new PqKeyMaterial
        {
            MlKemEncapsulationKey = f[0],
            MlKemDecapsulationKey = f[1],
            EcdhSpki = f[2],
            EcdhPkcs8 = f[3],
        };
    }
}

internal static class PqKeyFile
{
    public static byte[] Write(string magic, byte kind, params byte[][] fields)
    {
        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes(magic));
        ms.WriteByte(kind);
        Span<byte> len = stackalloc byte[4];
        foreach (byte[] field in fields)
        {
            BinaryPrimitives.WriteInt32LittleEndian(len, field.Length);
            ms.Write(len);
            ms.Write(field);
        }
        return ms.ToArray();
    }

    public static byte[][] Read(ReadOnlySpan<byte> data, ReadOnlySpan<byte> expectedMagic, int fieldCount)
    {
        if (data.Length < 5 || !data[..4].SequenceEqual(expectedMagic))
        {
            throw new InvalidDataException("Not a Hydrant key file.");
        }
        int pos = 5;
        var result = new byte[fieldCount][];
        for (int i = 0; i < fieldCount; i++)
        {
            if (pos + 4 > data.Length)
            {
                throw new InvalidDataException("Truncated key file.");
            }
            int len = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4));
            pos += 4;
            if (len < 0 || pos + len > data.Length)
            {
                throw new InvalidDataException("Corrupt key file field length.");
            }
            result[i] = data.Slice(pos, len).ToArray();
            pos += len;
        }
        return result;
    }
}

/// <summary>
/// Post-quantum random-access encrypted container (.hpq).
/// Layout: "HPQ1" | chunkSize u32 | plainSize i64 | ctLen u16 | ecdhLen u16 | nameLen u16 | rsv u16 |
/// salt[16] | mlkemCiphertext | ephemeralEcdhSpki | utf8Name | chunks[(cipher || 16B GCM tag)...].
/// The content key is HKDF-SHA384(mlkemSecret || ecdhSecret, salt); every chunk is AES-256-GCM with a
/// nonce from its index and AAD = salt || index || plainLen || isFinal, so reordering, truncation,
/// or splicing between files is rejected per chunk.
/// </summary>
public static class PqContainer
{
    public const int FixedHeaderBytes = 24;
    public const int TagBytes = 16;
    public const int SaltBytes = 16;
    public const int DefaultChunkSize = 65_536;
    private static ReadOnlySpan<byte> Magic => "HPQ1"u8;
    private static ReadOnlySpan<byte> HkdfInfo => "hydrant-pq-v1"u8;

    public static long Pack(Stream plaintext, Stream output, PqKeyMaterial recipient, string fileName, int chunkSize = DefaultChunkSize)
    {
        if (chunkSize <= 0 || chunkSize % 4096 != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize));
        }
        long plainSize = plaintext.Length - plaintext.Position;
        byte[] salt = RandomNumberGenerator.GetBytes(SaltBytes);

        using var kemPub = MLKem.ImportEncapsulationKey(MLKemAlgorithm.MLKem768, recipient.MlKemEncapsulationKey);
        kemPub.Encapsulate(out byte[] kemCt, out byte[] kemSecret);

        using var eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP384);
        using var recipientEcdh = ECDiffieHellman.Create();
        recipientEcdh.ImportSubjectPublicKeyInfo(recipient.EcdhSpki, out _);
        byte[] ecdhSecret = eph.DeriveRawSecretAgreement(recipientEcdh.PublicKey);
        byte[] ephSpki = eph.ExportSubjectPublicKeyInfo();
        byte[] key = DeriveKey(kemSecret, ecdhSecret, salt);
        byte[] nameBytes = Encoding.UTF8.GetBytes(fileName);

        Span<byte> header = stackalloc byte[FixedHeaderBytes];
        header.Clear();
        Magic.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], (uint)chunkSize);
        BinaryPrimitives.WriteInt64LittleEndian(header[8..], plainSize);
        BinaryPrimitives.WriteUInt16LittleEndian(header[16..], (ushort)kemCt.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(header[18..], (ushort)ephSpki.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(header[20..], (ushort)nameBytes.Length);
        output.Write(header);
        output.Write(salt);
        output.Write(kemCt);
        output.Write(ephSpki);
        output.Write(nameBytes);

        using var aes = new AesGcm(key, TagBytes);
        byte[] buf = new byte[chunkSize];
        byte[] ct = new byte[chunkSize];
        byte[] tag = new byte[TagBytes];
        long total = 0;
        long chunkCount = plainSize == 0 ? 0 : (plainSize + chunkSize - 1) / chunkSize;
        for (long i = 0; i < chunkCount; i++)
        {
            int want = (int)Math.Min(chunkSize, plainSize - i * chunkSize);
            plaintext.ReadExactly(buf, 0, want);
            bool isFinal = i == chunkCount - 1;
            aes.Encrypt(Nonce(i), buf.AsSpan(0, want), ct.AsSpan(0, want), tag, Aad(salt, i, want, isFinal));
            output.Write(ct, 0, want);
            output.Write(tag);
            total += want + TagBytes;
        }
        CryptographicOperations.ZeroMemory(key);
        return plainSize;
    }

    internal static byte[] DeriveKey(byte[] kemSecret, byte[] ecdhSecret, byte[] salt)
    {
        byte[] ikm = new byte[kemSecret.Length + ecdhSecret.Length];
        kemSecret.CopyTo(ikm, 0);
        ecdhSecret.CopyTo(ikm, kemSecret.Length);
        byte[] key = HKDF.DeriveKey(HashAlgorithmName.SHA384, ikm, 32, salt, HkdfInfo.ToArray());
        CryptographicOperations.ZeroMemory(ikm);
        return key;
    }

    internal static byte[] Nonce(long chunkIndex)
    {
        byte[] n = new byte[12];
        BinaryPrimitives.WriteInt64LittleEndian(n, chunkIndex);
        return n;
    }

    internal static byte[] Aad(byte[] salt, long chunkIndex, int plainLen, bool isFinal)
    {
        byte[] aad = new byte[SaltBytes + 8 + 4 + 1];
        salt.CopyTo(aad, 0);
        BinaryPrimitives.WriteInt64LittleEndian(aad.AsSpan(SaltBytes), chunkIndex);
        BinaryPrimitives.WriteInt32LittleEndian(aad.AsSpan(SaltBytes + 8), plainLen);
        aad[^1] = isFinal ? (byte)1 : (byte)0;
        return aad;
    }

    public static long CipherLength(long plainSize, int chunkSize)
    {
        long chunks = plainSize == 0 ? 0 : (plainSize + chunkSize - 1) / chunkSize;
        return plainSize + chunks * TagBytes;
    }
}

public interface IRangeSource : IDisposable
{
    long Length { get; }
    ValueTask<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken);
}

public sealed class FileRangeSource : IRangeSource
{
    private readonly Microsoft.Win32.SafeHandles.SafeFileHandle _handle;
    public long Length { get; }

    public FileRangeSource(string path)
    {
        _handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.RandomAccess);
        Length = RandomAccess.GetLength(_handle);
    }

    public ValueTask<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        int total = 0;
        while (total < destination.Length)
        {
            int n = RandomAccess.Read(_handle, destination.Span[total..], offset + total);
            if (n == 0)
            {
                break;
            }
            total += n;
        }
        return ValueTask.FromResult(total);
    }

    public void Dispose() => _handle.Dispose();
}

public sealed class HttpRangeSource : IRangeSource
{
    private readonly HttpClient _http;
    private readonly Uri _url;
    private readonly string? _etag;
    private readonly bool _ownsClient;
    public long Length { get; }

    private HttpRangeSource(HttpClient http, bool owns, Uri url, long length, string? etag)
    {
        _http = http;
        _ownsClient = owns;
        _url = url;
        Length = length;
        _etag = etag;
    }

    public static async Task<HttpRangeSource> OpenAsync(Uri url, HttpClient? client = null, string? bearerToken = null, CancellationToken cancellationToken = default)
    {
        bool owns = client is null;
        HttpClient http = client ?? HttpRangeBlobStore.CreateDefaultHttpClient(bearerToken);
        (long size, string? etag) = await HttpRangeBlobStore.ProbeRemoteLengthAndETagAsync(http, url, cancellationToken).ConfigureAwait(false);
        return new HttpRangeSource(http, owns, url, size, HttpRangeBlobStore.NormalizeStrongETag(etag));
    }

    public ValueTask<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        => new(HttpRangeBlobStore.FetchHttpRangeWithRetriesAsync(_http, _url, offset, destination, _etag, 3, cancellationToken));

    public void Dispose()
    {
        if (_ownsClient)
        {
            _http.Dispose();
        }
    }
}

/// <summary>Random-access decrypting <see cref="IBlobStore"/> over a .hpq container on disk or HTTP 206.</summary>
public sealed class PqContainerBlobStore : IBlobStore, IDisposable
{
    private readonly IRangeSource _source;
    private readonly byte[] _key;
    private readonly byte[] _salt;
    private readonly int _chunkSize;
    private readonly long _plainSize;
    private readonly long _dataStart;

    public string FileName { get; }
    public StoreManifest Manifest { get; }
    public long PlainSize => _plainSize;

    private PqContainerBlobStore(IRangeSource source, byte[] key, byte[] salt, int chunkSize, long plainSize, long dataStart, string name)
    {
        _source = source;
        _key = key;
        _salt = salt;
        _chunkSize = chunkSize;
        _plainSize = plainSize;
        _dataStart = dataStart;
        FileName = name;
        string id = HttpRangeBlobStore.ComputeSyntheticId($"hpq:{Convert.ToHexStringLower(salt)}:{plainSize}");
        Manifest = new StoreManifest
        {
            Files = [new StoreManifestEntry { RelativePath = name, Size = plainSize, Sha256Hex = id, LastWriteUtcTicks = DateTime.UtcNow.Ticks }],
        };
        BlobId = id;
    }

    public string BlobId { get; }

    public static async Task<PqContainerBlobStore> OpenAsync(IRangeSource source, PqKeyMaterial privateKey, CancellationToken cancellationToken = default)
    {
        if (!privateKey.HasPrivate)
        {
            throw new CryptographicException("A private hybrid key is required to open a post-quantum container.");
        }

        byte[] fixedHdr = new byte[PqContainer.FixedHeaderBytes];
        if (await source.ReadAsync(0, fixedHdr, cancellationToken).ConfigureAwait(false) != fixedHdr.Length ||
            !fixedHdr.AsSpan(0, 4).SequenceEqual("HPQ1"u8))
        {
            throw new InvalidDataException("Not a Hydrant post-quantum container (.hpq).");
        }

        int chunkSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(fixedHdr.AsSpan(4));
        long plainSize = BinaryPrimitives.ReadInt64LittleEndian(fixedHdr.AsSpan(8));
        int ctLen = BinaryPrimitives.ReadUInt16LittleEndian(fixedHdr.AsSpan(16));
        int ecdhLen = BinaryPrimitives.ReadUInt16LittleEndian(fixedHdr.AsSpan(18));
        int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(fixedHdr.AsSpan(20));
        if (chunkSize <= 0 || chunkSize % 4096 != 0 || plainSize < 0)
        {
            throw new InvalidDataException("Corrupt container header.");
        }

        int varLen = PqContainer.SaltBytes + ctLen + ecdhLen + nameLen;
        byte[] varHdr = new byte[varLen];
        if (await source.ReadAsync(PqContainer.FixedHeaderBytes, varHdr, cancellationToken).ConfigureAwait(false) != varLen)
        {
            throw new InvalidDataException("Truncated container header.");
        }

        byte[] salt = varHdr[..PqContainer.SaltBytes];
        byte[] kemCt = varHdr[PqContainer.SaltBytes..(PqContainer.SaltBytes + ctLen)];
        byte[] ephSpki = varHdr[(PqContainer.SaltBytes + ctLen)..(PqContainer.SaltBytes + ctLen + ecdhLen)];
        string name = Encoding.UTF8.GetString(varHdr.AsSpan(PqContainer.SaltBytes + ctLen + ecdhLen, nameLen));

        byte[] kemSecret;
        byte[] ecdhSecret;
        try
        {
            using var kem = MLKem.ImportDecapsulationKey(MLKemAlgorithm.MLKem768, privateKey.MlKemDecapsulationKey);
            kemSecret = kem.Decapsulate(kemCt);
            using var mine = ECDiffieHellman.Create();
            mine.ImportPkcs8PrivateKey(privateKey.EcdhPkcs8, out _);
            using var theirs = ECDiffieHellman.Create();
            theirs.ImportSubjectPublicKeyInfo(ephSpki, out _);
            ecdhSecret = mine.DeriveRawSecretAgreement(theirs.PublicKey);
        }
        catch (CryptographicException ex)
        {
            throw new CloudStoreException(CloudStatus.STATUS_CLOUD_FILE_AUTHENTICATION_FAILED, "Key does not match this container.", ex);
        }

        byte[] key = PqContainer.DeriveKey(kemSecret, ecdhSecret, salt);
        long dataStart = PqContainer.FixedHeaderBytes + varLen;
        long expected = dataStart + PqContainer.CipherLength(plainSize, chunkSize);
        if (source.Length != expected)
        {
            CryptographicOperations.ZeroMemory(key);
            throw new InvalidDataException($"Container length {source.Length} does not match expected {expected} (truncated or extended).");
        }
        return new PqContainerBlobStore(source, key, salt, chunkSize, plainSize, dataStart, name);
    }

    public async ValueTask<byte[]> ReadRangeAsync(string sha256Hex, long offset, int length, CancellationToken cancellationToken)
    {
        if (length <= 0)
        {
            return [];
        }
        byte[] buf = new byte[length];
        int n = await ReadRangeAsync(sha256Hex, offset, buf.AsMemory(), cancellationToken).ConfigureAwait(false);
        if (n != buf.Length)
        {
            Array.Resize(ref buf, n);
        }
        return buf;
    }

    public async ValueTask<int> ReadRangeAsync(string sha256Hex, long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (destination.IsEmpty || offset >= _plainSize)
        {
            return 0;
        }

        int toRead = (int)Math.Min(destination.Length, _plainSize - offset);
        long firstChunk = offset / _chunkSize;
        long lastChunk = (offset + toRead - 1) / _chunkSize;
        long chunkCount = (_plainSize + _chunkSize - 1) / _chunkSize;

        using var aes = new AesGcm(_key, PqContainer.TagBytes);
        byte[] cipher = System.Buffers.ArrayPool<byte>.Shared.Rent(_chunkSize + PqContainer.TagBytes);
        byte[] plain = System.Buffers.ArrayPool<byte>.Shared.Rent(_chunkSize);
        try
        {
            int written = 0;
            for (long ci = firstChunk; ci <= lastChunk; ci++)
            {
                int plainLen = (int)Math.Min(_chunkSize, _plainSize - ci * _chunkSize);
                long cipherOffset = _dataStart + ci * (_chunkSize + PqContainer.TagBytes);
                int cipherLen = plainLen + PqContainer.TagBytes;
                int got = await _source.ReadAsync(cipherOffset, cipher.AsMemory(0, cipherLen), cancellationToken).ConfigureAwait(false);
                if (got != cipherLen)
                {
                    throw new CloudStoreException(CloudStatus.STATUS_CLOUD_FILE_VALIDATION_FAILED, $"Truncated ciphertext for chunk {ci}.");
                }

                try
                {
                    aes.Decrypt(
                        PqContainer.Nonce(ci),
                        cipher.AsSpan(0, plainLen),
                        cipher.AsSpan(plainLen, PqContainer.TagBytes),
                        plain.AsSpan(0, plainLen),
                        PqContainer.Aad(_salt, ci, plainLen, ci == chunkCount - 1));
                    HydrantMetrics.Shared.RecordVerifiedBlock();
                }
                catch (CryptographicException ex)
                {
                    throw new CloudStoreException(CloudStatus.STATUS_CLOUD_FILE_VALIDATION_FAILED, $"Chunk {ci} failed post-quantum container authentication (tampered or reordered).", ex);
                }

                long chunkStart = ci * _chunkSize;
                int from = (int)Math.Max(0, offset - chunkStart);
                int to = (int)Math.Min(plainLen, offset + toRead - chunkStart);
                plain.AsSpan(from, to - from).CopyTo(destination.Span[written..]);
                written += to - from;
            }
            return written;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain.AsSpan(0, _chunkSize));
            System.Buffers.ArrayPool<byte>.Shared.Return(cipher);
            System.Buffers.ArrayPool<byte>.Shared.Return(plain);
        }
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_key);
        _source.Dispose();
    }
}

/// <summary>Hybrid signature: NIST FIPS 204 ML-DSA-65 AND ECDSA P-384 must both verify.</summary>
public sealed class HybridSigningKey
{
    public byte[] MlDsaPublicKey { get; init; } = [];
    public byte[] MlDsaPrivateKey { get; init; } = [];
    public byte[] EcdsaSpki { get; init; } = [];
    public byte[] EcdsaPkcs8 { get; init; } = [];
    public bool HasPrivate => MlDsaPrivateKey.Length > 0 && EcdsaPkcs8.Length > 0;

    public static HybridSigningKey Generate()
    {
        using var dsa = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65);
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        return new HybridSigningKey
        {
            MlDsaPublicKey = dsa.ExportMLDsaPublicKey(),
            MlDsaPrivateKey = dsa.ExportMLDsaPrivateKey(),
            EcdsaSpki = ec.ExportSubjectPublicKeyInfo(),
            EcdsaPkcs8 = ec.ExportPkcs8PrivateKey(),
        };
    }

    public HybridSigningKey PublicOnly() => new() { MlDsaPublicKey = MlDsaPublicKey, EcdsaSpki = EcdsaSpki };

    public byte[] Serialize() => PqKeyFile.Write("HSGK", HasPrivate ? (byte)1 : (byte)0, MlDsaPublicKey, HasPrivate ? MlDsaPrivateKey : [], EcdsaSpki, HasPrivate ? EcdsaPkcs8 : []);

    public static HybridSigningKey Deserialize(ReadOnlySpan<byte> data)
    {
        var f = PqKeyFile.Read(data, "HSGK"u8, 4);
        return new HybridSigningKey { MlDsaPublicKey = f[0], MlDsaPrivateKey = f[1], EcdsaSpki = f[2], EcdsaPkcs8 = f[3] };
    }

    public byte[] Sign(ReadOnlySpan<byte> message)
    {
        if (!HasPrivate)
        {
            throw new CryptographicException("Private signing key required.");
        }
        using var dsa = MLDsa.ImportMLDsaPrivateKey(MLDsaAlgorithm.MLDsa65, MlDsaPrivateKey);
        using var ec = ECDsa.Create();
        ec.ImportPkcs8PrivateKey(EcdsaPkcs8, out _);
        byte[] pq = dsa.SignData(message.ToArray());
        byte[] classical = ec.SignData(message, HashAlgorithmName.SHA384);

        byte[] blob = new byte[4 + 4 + pq.Length + classical.Length];
        "HSIG"u8.CopyTo(blob);
        BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(4), pq.Length);
        pq.CopyTo(blob, 8);
        classical.CopyTo(blob, 8 + pq.Length);
        return blob;
    }

    public bool Verify(ReadOnlySpan<byte> message, ReadOnlySpan<byte> signatureBlob)
    {
        if (signatureBlob.Length < 8 || !signatureBlob[..4].SequenceEqual("HSIG"u8))
        {
            return false;
        }
        int pqLen = BinaryPrimitives.ReadInt32LittleEndian(signatureBlob[4..]);
        if (pqLen <= 0 || 8 + pqLen >= signatureBlob.Length)
        {
            return false;
        }
        try
        {
            using var dsa = MLDsa.ImportMLDsaPublicKey(MLDsaAlgorithm.MLDsa65, MlDsaPublicKey);
            using var ec = ECDsa.Create();
            ec.ImportSubjectPublicKeyInfo(EcdsaSpki, out _);
            bool pqOk = dsa.VerifyData(message, signatureBlob.Slice(8, pqLen));
            bool ecOk = ec.VerifyData(message, signatureBlob[(8 + pqLen)..], HashAlgorithmName.SHA384);
            return pqOk & ecOk;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public static bool VerifyDetachedFiles(string artifactPath, string signerPublicKeyPath, string? signaturePath = null)
    {
        string sigFile = string.IsNullOrWhiteSpace(signaturePath) ? artifactPath + ".sig" : signaturePath;
        if (!File.Exists(artifactPath) || !File.Exists(signerPublicKeyPath) || !File.Exists(sigFile))
        {
            return false;
        }
        HybridSigningKey pub = Deserialize(File.ReadAllBytes(signerPublicKeyPath));
        return pub.Verify(File.ReadAllBytes(artifactPath), File.ReadAllBytes(sigFile));
    }
}
