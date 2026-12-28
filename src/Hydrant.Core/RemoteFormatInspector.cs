using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Hydrant.Core;

public sealed record SafeTensorEntry(string Name, string DType, long[] Shape, long DataStart, long DataEnd)
{
    public long ByteLength => Math.Max(0, DataEnd - DataStart);
}

public sealed record SafeTensorsInspection(long TotalFileBytes, long HeaderBytes, IReadOnlyList<SafeTensorEntry> Tensors);

public sealed record ParquetInspection(long TotalFileBytes, uint FooterLength, bool ValidMagic);

public sealed record TarEntryInfo(string IdHex, string RelativePath, long Size, long DataOffset, long LastWriteUtcTicks);

/// <summary>
/// Pure NativeAOT zero-dependency format inspector over <see cref="IRangeSource"/> (local files or HTTP 206).
/// Inspects SafeTensors headers, Parquet footers, and TAR entries without downloading full payloads.
/// </summary>
public static class RemoteFormatInspector
{
    private const long MaxSafeTensorsHeaderBytes = 64L * 1024 * 1024;
    private static ReadOnlySpan<byte> ParquetMagic => "PAR1"u8;

    public static async Task<SafeTensorsInspection> InspectSafeTensorsAsync(
        IRangeSource source,
        CancellationToken cancellationToken = default)
    {
        if (source.Length < 8)
        {
            throw new InvalidDataException($"File too small to be SafeTensors ({source.Length} bytes).");
        }

        byte[] lenBuf = new byte[8];
        int got = await source.ReadAsync(0, lenBuf, cancellationToken).ConfigureAwait(false);
        if (got != 8)
        {
            throw new InvalidDataException("Truncated SafeTensors header length prefix.");
        }

        ulong headerLen = BinaryPrimitives.ReadUInt64LittleEndian(lenBuf);
        if (headerLen == 0 || headerLen > (ulong)MaxSafeTensorsHeaderBytes || (ulong)source.Length < 8 + headerLen)
        {
            throw new InvalidDataException($"Invalid SafeTensors header length: {headerLen}.");
        }

        byte[] jsonBytes = new byte[(int)headerLen];
        int readJson = await source.ReadAsync(8, jsonBytes, cancellationToken).ConfigureAwait(false);
        if (readJson != jsonBytes.Length)
        {
            throw new InvalidDataException($"Truncated SafeTensors header JSON ({readJson}/{jsonBytes.Length} bytes).");
        }

        long dataBase = 8L + (long)headerLen;
        var tensors = new List<SafeTensorEntry>();
        using (JsonDocument doc = JsonDocument.Parse(jsonBytes))
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("SafeTensors header must be a JSON object.");
            }

            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name == "__metadata__" || prop.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string dtype = prop.Value.TryGetProperty("dtype", out var dt) ? dt.GetString() ?? "unknown" : "unknown";
                long[] shape = [];
                if (prop.Value.TryGetProperty("shape", out var sh) && sh.ValueKind == JsonValueKind.Array)
                {
                    shape = sh.EnumerateArray().Select(x => x.GetInt64()).ToArray();
                }

                long start = 0;
                long end = 0;
                if (prop.Value.TryGetProperty("data_offsets", out var off) &&
                    off.ValueKind == JsonValueKind.Array &&
                    off.GetArrayLength() >= 2)
                {
                    start = dataBase + off[0].GetInt64();
                    end = dataBase + off[1].GetInt64();
                }

                tensors.Add(new SafeTensorEntry(prop.Name, dtype, shape, start, end));
            }
        }

        return new SafeTensorsInspection(source.Length, (long)headerLen, tensors);
    }

    public static async Task<ParquetInspection> InspectParquetAsync(
        IRangeSource source,
        CancellationToken cancellationToken = default)
    {
        if (source.Length < 12)
        {
            throw new InvalidDataException($"File too small to be Parquet ({source.Length} bytes).");
        }

        byte[] head = new byte[4];
        byte[] tail = new byte[8];
        if (await source.ReadAsync(0, head, cancellationToken).ConfigureAwait(false) != 4 ||
            await source.ReadAsync(source.Length - 8, tail, cancellationToken).ConfigureAwait(false) != 8)
        {
            throw new InvalidDataException("Truncated Parquet magic/footer read.");
        }

        bool validMagic = head.AsSpan().SequenceEqual(ParquetMagic) && tail.AsSpan(4, 4).SequenceEqual(ParquetMagic);
        uint footerLen = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(0, 4));
        if (!validMagic)
        {
            throw new InvalidDataException("Invalid Parquet PAR1 head/tail magic bytes.");
        }
        if ((long)footerLen + 12 > source.Length)
        {
            throw new InvalidDataException($"Invalid Parquet footer length {footerLen} for file size {source.Length}.");
        }

        return new ParquetInspection(source.Length, footerLen, ValidMagic: true);
    }

    public static async Task<List<TarEntryInfo>> ScanTarAsync(
        IRangeSource source,
        string sourceKey,
        CancellationToken cancellationToken = default)
    {
        var entries = new List<TarEntryInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        byte[] header = new byte[512];
        long offset = 0;

        while (offset + 512 <= source.Length)
        {
            int n = await source.ReadAsync(offset, header, cancellationToken).ConfigureAwait(false);
            if (n < 512)
            {
                break;
            }

            if (!header.AsSpan().ContainsAnyExcept((byte)0))
            {
                break; // End-of-archive zero block
            }

            string rawName = ReadNullTerminatedAscii(header.AsSpan(0, 100));
            string prefix = ReadNullTerminatedAscii(header.AsSpan(345, 155));
            if (!string.IsNullOrEmpty(prefix))
            {
                rawName = $"{prefix}/{rawName}";
            }

            byte typeFlag = header[156];
            long size = ParseOctal(header.AsSpan(124, 12));
            long mtimeUnix = ParseOctal(header.AsSpan(136, 12));
            long dataOffset = offset + 512;

            if ((typeFlag == (byte)'0' || typeFlag == 0) &&
                !string.IsNullOrWhiteSpace(rawName) &&
                !rawName.EndsWith('/'))
            {
                try
                {
                    string rel = HttpRangeBlobStore.NormalizeRelativePath(rawName);
                    if (seen.Add(rel) && dataOffset + size <= source.Length)
                    {
                        long ticks = mtimeUnix > 0
                            ? DateTimeOffset.FromUnixTimeSeconds(mtimeUnix).UtcTicks
                            : DateTime.UtcNow.Ticks;
                        string id = HttpRangeBlobStore.ComputeSyntheticId($"tar:{sourceKey}:{rel}:{dataOffset}:{size}");
                        entries.Add(new TarEntryInfo(id, rel, size, dataOffset, ticks));
                    }
                }
                catch (InvalidDataException)
                {
                    // Skip unsafe path traversal entries
                }
            }

            long paddedSize = (size + 511) & ~511L;
            if (paddedSize < 0 || dataOffset + paddedSize <= offset)
            {
                break;
            }
            offset = dataOffset + paddedSize;
        }

        return entries;
    }

    private static string ReadNullTerminatedAscii(ReadOnlySpan<byte> span)
    {
        int end = span.IndexOf((byte)0);
        return Encoding.ASCII.GetString(end >= 0 ? span[..end] : span).Trim();
    }

    private static long ParseOctal(ReadOnlySpan<byte> span)
    {
        long value = 0;
        foreach (byte b in span)
        {
            if (b == 0 || b == (byte)' ')
            {
                if (value > 0) break;
                continue;
            }
            if (b < '0' || b > '7')
            {
                break;
            }
            value = checked((value << 3) + (b - '0'));
        }
        return value;
    }
}

/// <summary>
/// Read-only O(1) random-access <see cref="IBlobStore"/> over a local or HTTP 206 uncompressed .tar archive.
/// </summary>
public sealed class RemoteTarBlobStore : IBlobStore, IDisposable
{
    private readonly IRangeSource _source;
    private readonly FrozenDictionary<string, TarEntryInfo> _entries;

    public StoreManifest Manifest { get; }

    private RemoteTarBlobStore(IRangeSource source, IReadOnlyList<TarEntryInfo> entries)
    {
        _source = source;
        _entries = entries.ToFrozenDictionary(e => e.IdHex, StringComparer.OrdinalIgnoreCase);
        Manifest = new StoreManifest
        {
            CreatedUtc = DateTimeOffset.UtcNow,
            Files = entries.Select(e => new StoreManifestEntry
            {
                RelativePath = e.RelativePath,
                Size = e.Size,
                Sha256Hex = e.IdHex,
                LastWriteUtcTicks = e.LastWriteUtcTicks,
            }).ToList(),
        };
    }

    public static async Task<RemoteTarBlobStore> OpenAsync(
        IRangeSource source,
        string sourceKey,
        CancellationToken cancellationToken = default)
    {
        List<TarEntryInfo> entries = await RemoteFormatInspector.ScanTarAsync(source, sourceKey, cancellationToken)
            .ConfigureAwait(false);
        if (entries.Count == 0)
        {
            throw new InvalidDataException($"TAR archive '{sourceKey}' contains zero mountable file entries.");
        }
        return new RemoteTarBlobStore(source, entries);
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

    public ValueTask<int> ReadRangeAsync(string sha256Hex, long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (destination.IsEmpty)
        {
            return ValueTask.FromResult(0);
        }
        if (!_entries.TryGetValue(sha256Hex, out TarEntryInfo? entry))
        {
            throw new CloudStoreException(CloudStatus.STATUS_CLOUD_FILE_NOT_IN_SYNC, $"Unknown TAR entry '{sha256Hex}'.");
        }
        if (offset >= entry.Size || entry.Size == 0)
        {
            return ValueTask.FromResult(0);
        }
        int toRead = (int)Math.Min(destination.Length, entry.Size - offset);
        return _source.ReadAsync(entry.DataOffset + offset, destination[..toRead], cancellationToken);
    }

    public void Dispose() => _source.Dispose();
}
