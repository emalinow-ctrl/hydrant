using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.IO.Compression;
using System.Text;

namespace Hydrant.Core;

public sealed class RemoteZipEntryInfo
{
    public required string IdHex { get; init; }
    public required string RelativePath { get; init; }
    public required ushort CompressionMethod { get; init; }
    public required long CompressedSize { get; init; }
    public required long UncompressedSize { get; init; }
    public required long LocalHeaderOffset { get; init; }
    public required long LastWriteUtcTicks { get; init; }

    // Lazily resolved once by inspecting the 30-byte Local File Header (0x04034b50)
    public long ResolvedDataOffset = -1;
}

/// <summary>
/// Mounts a remote HTTP (or local) .zip / ZIP64 archive instantaneously by fetching only the
/// Central Directory via HTTP 206 Range, without downloading the archive upfront.
/// Stored (uncompressed) entries hydrate exact byte ranges in O(1); Deflate entries stream-inflate
/// on demand with a bounded in-memory LRU cache for sequential chunk reads.
/// </summary>
public sealed class RemoteZipBlobStore : IBlobStore, IDisposable
{
    public const ushort MethodStored = 0;
    public const ushort MethodDeflate = 8;

    private const uint SigLocalFileHeader = 0x04034B50;
    private const uint SigCentralDirFileHeader = 0x02014B50;
    private const uint SigEndOfCentralDir = 0x06054B50;
    private const uint SigZip64Eocd = 0x06064B50;
    private const uint SigZip64EocdLocator = 0x07064B50;
    private const ushort ExtraIdZip64 = 0x0001;

    private const long MaxInflatableEntryBytes = 256L * 1024 * 1024; // 256 MiB safety cap for in-memory Deflate
    private const long MaxCentralDirectoryBytes = 64L * 1024 * 1024; // 64 MiB cap on ZIP Central Directory metadata
    private const int MaxZipEntries = 500_000;
    private const double MaxDeflateExpansionRatio = 100.0; // Reject >100:1 ZIP bombs above 1 MiB
    private const int MaxCachedDeflateEntries = 8;

    private readonly Uri _url;
    private readonly HttpClient _http;
    private readonly bool _ownsClient;
    private readonly string? _strongETag;
    private readonly FrozenDictionary<string, RemoteZipEntryInfo> _entries;
    private readonly ConcurrentDictionary<string, byte[]> _deflateCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<string> _deflateCacheOrder = new();
    private readonly int _maxRetries;

    public StoreManifest Manifest { get; }
    public long ArchiveTotalBytes { get; }
    public long MetadataBytesFetched { get; }

    private RemoteZipBlobStore(
        Uri url,
        HttpClient http,
        bool ownsClient,
        long archiveTotalBytes,
        long metadataBytesFetched,
        string? strongETag,
        IReadOnlyList<RemoteZipEntryInfo> entries,
        int maxRetries = 3)
    {
        _url = url;
        _http = http;
        _ownsClient = ownsClient;
        ArchiveTotalBytes = archiveTotalBytes;
        MetadataBytesFetched = metadataBytesFetched;
        _strongETag = strongETag;
        _maxRetries = maxRetries;
        _entries = entries.ToFrozenDictionary(e => e.IdHex, StringComparer.OrdinalIgnoreCase);

        Manifest = new StoreManifest
        {
            CreatedUtc = DateTimeOffset.UtcNow,
            Files = entries.Select(e => new StoreManifestEntry
            {
                RelativePath = e.RelativePath,
                Size = e.UncompressedSize,
                Sha256Hex = e.IdHex,
                LastWriteUtcTicks = e.LastWriteUtcTicks,
            }).ToList(),
        };
    }

    public static async Task<RemoteZipBlobStore> OpenAsync(
        Uri zipUrl,
        HttpClient? httpClient = null,
        string? bearerToken = null,
        CancellationToken cancellationToken = default)
    {
        bool owns = httpClient is null;
        HttpClient client = httpClient ?? HttpRangeBlobStore.CreateDefaultHttpClient(bearerToken);
        try
        {
            (long totalSize, string? rawETag) = await HttpRangeBlobStore
                .ProbeRemoteLengthAndETagAsync(client, zipUrl, cancellationToken)
                .ConfigureAwait(false);

            if (totalSize < 22)
            {
                throw new InvalidDataException($"Remote archive '{zipUrl}' is too small to be a valid ZIP ({totalSize} bytes).");
            }

            string? strongETag = HttpRangeBlobStore.NormalizeStrongETag(rawETag);
            long metadataFetched = 0;

            // 1. Fetch up to the last ~65 KB to locate EOCD (and optional ZIP64 EOCD Locator)
            int tailLen = (int)Math.Min(totalSize, 65_536 + 128);
            long tailStart = totalSize - tailLen;
            byte[] tail = new byte[tailLen];
            int tailRead = await HttpRangeBlobStore.FetchHttpRangeWithRetriesAsync(
                client,
                zipUrl,
                tailStart,
                tail,
                strongETag,
                maxRetries: 3,
                cancellationToken).ConfigureAwait(false);
            metadataFetched += tailRead;

            int eocdPos = FindEocdOffset(tail.AsSpan(0, tailRead));
            if (eocdPos < 0)
            {
                throw new InvalidDataException($"End of Central Directory (0x06054b50) not found in '{zipUrl}'.");
            }

            long cdSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocdPos + 12, 4));
            long cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocdPos + 16, 4));

            // Check for ZIP64 End of Central Directory Locator (20 bytes right before EOCD)
            if (eocdPos >= 20 &&
                BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocdPos - 20, 4)) == SigZip64EocdLocator)
            {
                long zip64EocdOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(tail.AsSpan(eocdPos - 12, 8));
                byte[] z64Buf = new byte[56];
                if (zip64EocdOffset >= tailStart && zip64EocdOffset + 56 <= tailStart + tailRead)
                {
                    tail.AsSpan((int)(zip64EocdOffset - tailStart), 56).CopyTo(z64Buf);
                }
                else
                {
                    int zRead = await HttpRangeBlobStore.FetchHttpRangeWithRetriesAsync(
                        client,
                        zipUrl,
                        zip64EocdOffset,
                        z64Buf,
                        strongETag,
                        maxRetries: 3,
                        cancellationToken).ConfigureAwait(false);
                    metadataFetched += zRead;
                }

                if (BinaryPrimitives.ReadUInt32LittleEndian(z64Buf) != SigZip64Eocd)
                {
                    throw new InvalidDataException("Invalid ZIP64 End of Central Directory signature.");
                }
                cdSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(z64Buf.AsSpan(40, 8));
                cdOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(z64Buf.AsSpan(48, 8));
            }

            if (cdOffset < 0 || cdSize < 0 || cdOffset + cdSize > totalSize || cdSize > MaxCentralDirectoryBytes)
            {
                throw new InvalidDataException($"Invalid Central Directory bounds offset={cdOffset}, size={cdSize}.");
            }

            // 2. Reuse tail slice if Central Directory is already inside tail; otherwise fetch exact CD range
            byte[] cdBytes;
            if (cdOffset >= tailStart && cdOffset + cdSize <= tailStart + tailRead)
            {
                cdBytes = tail.AsSpan((int)(cdOffset - tailStart), (int)cdSize).ToArray();
            }
            else
            {
                cdBytes = new byte[(int)cdSize];
                int cdRead = await HttpRangeBlobStore.FetchHttpRangeWithRetriesAsync(
                    client,
                    zipUrl,
                    cdOffset,
                    cdBytes,
                    strongETag,
                    maxRetries: 3,
                    cancellationToken).ConfigureAwait(false);
                if (cdRead != cdBytes.Length)
                {
                    throw new InvalidDataException($"Truncated Central Directory read ({cdRead}/{cdBytes.Length} bytes).");
                }
                metadataFetched += cdRead;
            }

            List<RemoteZipEntryInfo> entries = ParseCentralDirectory(zipUrl, cdBytes);
            return new RemoteZipBlobStore(zipUrl, client, owns, totalSize, metadataFetched, strongETag, entries);
        }
        catch
        {
            if (owns) client.Dispose();
            throw;
        }
    }

    public async ValueTask<byte[]> ReadRangeAsync(
        string sha256Hex,
        long offset,
        int length,
        CancellationToken cancellationToken)
    {
        if (length <= 0)
        {
            return [];
        }
        byte[] buffer = new byte[length];
        int read = await ReadRangeAsync(sha256Hex, offset, buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
        if (read == 0)
        {
            return [];
        }
        if (read != buffer.Length)
        {
            Array.Resize(ref buffer, read);
        }
        return buffer;
    }

    public async ValueTask<int> ReadRangeAsync(
        string sha256Hex,
        long offset,
        Memory<byte> destination,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (destination.IsEmpty)
        {
            return 0;
        }

        if (!_entries.TryGetValue(sha256Hex, out RemoteZipEntryInfo? entry))
        {
            throw new CloudStoreException(
                CloudStatus.STATUS_CLOUD_FILE_NOT_IN_SYNC,
                $"Unknown ZIP entry identity '{sha256Hex}'.");
        }

        if (offset >= entry.UncompressedSize || entry.UncompressedSize == 0)
        {
            return 0;
        }

        long dataStart = await EnsureDataOffsetResolvedAsync(entry, cancellationToken).ConfigureAwait(false);
        int toRead = (int)Math.Min(destination.Length, entry.UncompressedSize - offset);

        if (entry.CompressionMethod == MethodStored)
        {
            // True O(1) random-access byte-range hydration straight from inside the remote .zip!
            return await HttpRangeBlobStore.FetchHttpRangeWithRetriesAsync(
                _http,
                _url,
                dataStart + offset,
                destination[..toRead],
                _strongETag,
                _maxRetries,
                cancellationToken).ConfigureAwait(false);
        }

        if (entry.CompressionMethod == MethodDeflate)
        {
            if (entry.UncompressedSize > MaxInflatableEntryBytes)
            {
                throw new CloudStoreException(
                    CloudStatus.STATUS_CLOUD_FILE_NOT_SUPPORTED,
                    $"Deflate-compressed ZIP entry '{entry.RelativePath}' ({entry.UncompressedSize} B) exceeds {MaxInflatableEntryBytes} B streaming limit; use STORED entries for multi-GB random access.");
            }

            byte[] inflated = await GetOrInflateDeflateEntryAsync(entry, dataStart, cancellationToken).ConfigureAwait(false);
            int avail = (int)Math.Min(toRead, Math.Max(0, inflated.Length - offset));
            if (avail <= 0)
            {
                return 0;
            }
            inflated.AsSpan((int)offset, avail).CopyTo(destination.Span);
            return avail;
        }

        throw new CloudStoreException(
            CloudStatus.STATUS_CLOUD_FILE_NOT_SUPPORTED,
            $"Unsupported ZIP compression method {entry.CompressionMethod} on '{entry.RelativePath}'.");
    }

    private async ValueTask<long> EnsureDataOffsetResolvedAsync(RemoteZipEntryInfo entry, CancellationToken cancellationToken)
    {
        long cached = Volatile.Read(ref entry.ResolvedDataOffset);
        if (cached >= 0)
        {
            return cached;
        }

        byte[] localHdr = new byte[30];
        int n = await HttpRangeBlobStore.FetchHttpRangeWithRetriesAsync(
            _http,
            _url,
            entry.LocalHeaderOffset,
            localHdr,
            _strongETag,
            _maxRetries,
            cancellationToken).ConfigureAwait(false);

        if (n < 30 || BinaryPrimitives.ReadUInt32LittleEndian(localHdr) != SigLocalFileHeader)
        {
            throw new CloudStoreException(
                CloudStatus.STATUS_CLOUD_FILE_METADATA_CORRUPT,
                $"Corrupt ZIP Local File Header at offset {entry.LocalHeaderOffset} for '{entry.RelativePath}'.");
        }

        ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(localHdr.AsSpan(26, 2));
        ushort extraLen = BinaryPrimitives.ReadUInt16LittleEndian(localHdr.AsSpan(28, 2));
        long resolved = entry.LocalHeaderOffset + 30L + nameLen + extraLen;
        Volatile.Write(ref entry.ResolvedDataOffset, resolved);
        return resolved;
    }

    private async Task<byte[]> GetOrInflateDeflateEntryAsync(
        RemoteZipEntryInfo entry,
        long dataStart,
        CancellationToken cancellationToken)
    {
        if (_deflateCache.TryGetValue(entry.IdHex, out byte[]? existing))
        {
            return existing;
        }

        byte[] compressed = new byte[(int)entry.CompressedSize];
        int compRead = await HttpRangeBlobStore.FetchHttpRangeWithRetriesAsync(
            _http,
            _url,
            dataStart,
            compressed,
            _strongETag,
            _maxRetries,
            cancellationToken).ConfigureAwait(false);
        if (compRead != compressed.Length)
        {
            throw new CloudStoreException(
                CloudStatus.STATUS_CLOUD_FILE_METADATA_CORRUPT,
                $"Truncated Deflate payload for '{entry.RelativePath}' ({compRead}/{compressed.Length} B).");
        }

        if (entry.UncompressedSize > MaxInflatableEntryBytes ||
            (entry.UncompressedSize > 1024 * 1024 && entry.CompressedSize > 0 &&
             (double)entry.UncompressedSize / entry.CompressedSize > MaxDeflateExpansionRatio))
        {
            throw new CloudStoreException(
                CloudStatus.STATUS_CLOUD_FILE_VALIDATION_FAILED,
                $"Rejected potential ZIP bomb '{entry.RelativePath}' (compressed={entry.CompressedSize} B, uncompressed={entry.UncompressedSize} B).");
        }

        byte[] inflated = new byte[(int)entry.UncompressedSize];
        using (var ms = new MemoryStream(compressed, writable: false))
        using (var deflate = new DeflateStream(ms, CompressionMode.Decompress))
        {
            int total = 0;
            while (total < inflated.Length)
            {
                int n = await deflate.ReadAsync(inflated.AsMemory(total, inflated.Length - total), cancellationToken)
                    .ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }
                total += n;
            }

            // Detect deceptive ZIP bombs whose stream expands past declared UncompressedSize
            byte[] probe = new byte[1];
            if (await deflate.ReadAsync(probe, cancellationToken).ConfigureAwait(false) > 0)
            {
                throw new CloudStoreException(
                    CloudStatus.STATUS_CLOUD_FILE_VALIDATION_FAILED,
                    $"Deflate stream for '{entry.RelativePath}' exceeded declared uncompressed size ({entry.UncompressedSize} B).");
            }
        }

        if (_deflateCache.TryAdd(entry.IdHex, inflated))
        {
            _deflateCacheOrder.Enqueue(entry.IdHex);
            while (_deflateCache.Count > MaxCachedDeflateEntries && _deflateCacheOrder.TryDequeue(out string? evict))
            {
                _deflateCache.TryRemove(evict, out _);
            }
        }
        return inflated;
    }

    internal static int FindEocdOffset(ReadOnlySpan<byte> tail)
    {
        for (int i = tail.Length - 22; i >= 0; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.Slice(i, 4)) == SigEndOfCentralDir)
            {
                ushort commentLen = BinaryPrimitives.ReadUInt16LittleEndian(tail.Slice(i + 20, 2));
                if (i + 22 + commentLen == tail.Length)
                {
                    return i;
                }
            }
        }
        // Fallback if trailing padding bytes exist
        for (int i = tail.Length - 22; i >= 0; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.Slice(i, 4)) == SigEndOfCentralDir)
            {
                return i;
            }
        }
        return -1;
    }

    internal static List<RemoteZipEntryInfo> ParseCentralDirectory(Uri zipUrl, ReadOnlySpan<byte> cd)
    {
        var list = new List<RemoteZipEntryInfo>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int pos = 0;

        while (pos + 46 <= cd.Length && list.Count < MaxZipEntries)
        {
            uint sig = BinaryPrimitives.ReadUInt32LittleEndian(cd.Slice(pos, 4));
            if (sig != SigCentralDirFileHeader)
            {
                break;
            }

            ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(cd.Slice(pos + 8, 2));
            ushort method = BinaryPrimitives.ReadUInt16LittleEndian(cd.Slice(pos + 10, 2));
            ushort dosTime = BinaryPrimitives.ReadUInt16LittleEndian(cd.Slice(pos + 12, 2));
            ushort dosDate = BinaryPrimitives.ReadUInt16LittleEndian(cd.Slice(pos + 14, 2));
            long compSize = BinaryPrimitives.ReadUInt32LittleEndian(cd.Slice(pos + 20, 4));
            long uncompSize = BinaryPrimitives.ReadUInt32LittleEndian(cd.Slice(pos + 24, 4));
            ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.Slice(pos + 28, 2));
            ushort extraLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.Slice(pos + 30, 2));
            ushort commentLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.Slice(pos + 32, 2));
            long localOffset = BinaryPrimitives.ReadUInt32LittleEndian(cd.Slice(pos + 42, 4));

            int headerEnd = pos + 46 + nameLen + extraLen + commentLen;
            if (headerEnd > cd.Length)
            {
                break;
            }

            bool utf8 = (flags & 0x0800) != 0;
            string rawName = (utf8 ? Encoding.UTF8 : Encoding.Latin1).GetString(cd.Slice(pos + 46, nameLen));

            // Parse ZIP64 Extra Field (0x0001) when any 32-bit field is 0xFFFFFFFF
            if (uncompSize == 0xFFFFFFFFL || compSize == 0xFFFFFFFFL || localOffset == 0xFFFFFFFFL)
            {
                ParseZip64Extra(cd.Slice(pos + 46 + nameLen, extraLen), ref uncompSize, ref compSize, ref localOffset);
            }

            pos = headerEnd;

            // A ZIP64 field above long.MaxValue reads as negative; such an entry cannot be served.
            if (uncompSize < 0 || compSize < 0 || localOffset < 0)
            {
                continue;
            }

            // Skip directory entries and unsafe relative paths
            if (string.IsNullOrWhiteSpace(rawName) || rawName.EndsWith('/') || rawName.EndsWith('\\'))
            {
                continue;
            }

            string cleanPath;
            try
            {
                cleanPath = HttpRangeBlobStore.NormalizeRelativePath(rawName);
            }
            catch (InvalidDataException)
            {
                continue;
            }

            if (!seenPaths.Add(cleanPath))
            {
                continue;
            }

            string idHex = HttpRangeBlobStore.ComputeSyntheticId($"zip:{zipUrl}:{cleanPath}:{localOffset}:{uncompSize}");
            list.Add(new RemoteZipEntryInfo
            {
                IdHex = idHex,
                RelativePath = cleanPath,
                CompressionMethod = method,
                CompressedSize = compSize,
                UncompressedSize = uncompSize,
                LocalHeaderOffset = localOffset,
                LastWriteUtcTicks = DosDateTimeToUtcTicks(dosDate, dosTime),
            });
        }

        if (list.Count == 0)
        {
            throw new InvalidDataException($"Remote ZIP '{zipUrl}' contained zero mountable file entries.");
        }

        return list;
    }

    private static void ParseZip64Extra(
        ReadOnlySpan<byte> extra,
        ref long uncompSize,
        ref long compSize,
        ref long localOffset)
    {
        int p = 0;
        while (p + 4 <= extra.Length)
        {
            ushort id = BinaryPrimitives.ReadUInt16LittleEndian(extra.Slice(p, 2));
            ushort sz = BinaryPrimitives.ReadUInt16LittleEndian(extra.Slice(p + 2, 2));
            p += 4;
            if (p + sz > extra.Length)
            {
                break;
            }
            if (id == ExtraIdZip64)
            {
                ReadOnlySpan<byte> block = extra.Slice(p, sz);
                int bp = 0;
                if (uncompSize == 0xFFFFFFFFL && bp + 8 <= block.Length)
                {
                    uncompSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(block.Slice(bp, 8));
                    bp += 8;
                }
                if (compSize == 0xFFFFFFFFL && bp + 8 <= block.Length)
                {
                    compSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(block.Slice(bp, 8));
                    bp += 8;
                }
                if (localOffset == 0xFFFFFFFFL && bp + 8 <= block.Length)
                {
                    localOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(block.Slice(bp, 8));
                }
                return;
            }
            p += sz;
        }
    }

    private static long DosDateTimeToUtcTicks(ushort dosDate, ushort dosTime)
    {
        try
        {
            int year = ((dosDate >> 9) & 0x7F) + 1980;
            int month = Math.Clamp((dosDate >> 5) & 0x0F, 1, 12);
            int day = Math.Clamp(dosDate & 0x1F, 1, 28);
            int hour = Math.Clamp((dosTime >> 11) & 0x1F, 0, 23);
            int minute = Math.Clamp((dosTime >> 5) & 0x3F, 0, 59);
            int second = Math.Clamp((dosTime & 0x1F) * 2, 0, 59);
            return new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc).Ticks;
        }
        catch
        {
            return DateTime.UtcNow.Ticks;
        }
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _http.Dispose();
        }
    }
}
