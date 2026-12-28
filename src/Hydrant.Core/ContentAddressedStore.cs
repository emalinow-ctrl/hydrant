using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hydrant.Core;

public sealed class StoreManifestEntry
{
    public string RelativePath { get; set; } = string.Empty;
    public long Size { get; set; }
    public string Sha256Hex { get; set; } = string.Empty;
    public long LastWriteUtcTicks { get; set; }
}

public sealed class StoreManifest
{
    public int FormatVersion { get; set; } = 1;
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public List<StoreManifestEntry> Files { get; set; } = [];
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(StoreManifest))]
[JsonSerializable(typeof(StoreManifestEntry))]
public sealed partial class StoreManifestJsonContext : JsonSerializerContext
{
}

public sealed record InitStoreOptions(
    int SmallFileCount = 10_000,
    int SmallUniqueBlobCount = 256,
    int LargeFileMb = 2048,
    int TortureFileCount = 16,
    int Seed = 42,
    string LargeFileName = "media/scrub-demo-2gb.bin");

/// <summary>
/// Local content-addressed fake-cloud backend storing immutable blobs at blobs/&lt;xx&gt;/&lt;sha256&gt;
/// alongside a NativeAOT source-generated manifest.json.
/// </summary>
public sealed class ContentAddressedStore : IBlobStore
{
    public const string ManifestFileName = "manifest.json";
    public const string BlobsDirectoryName = "blobs";

    public string RootPath { get; }
    public string ManifestPath { get; }
    public string BlobsPath { get; }

    public ContentAddressedStore(string rootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        RootPath = Path.GetFullPath(rootPath);
        ManifestPath = Path.Combine(RootPath, ManifestFileName);
        BlobsPath = Path.Combine(RootPath, BlobsDirectoryName);
    }

    public string GetBlobPath(string sha256Hex)
    {
        string lower = sha256Hex.ToLowerInvariant();
        if (lower.Length != 64)
        {
            throw new ArgumentException("SHA-256 hex digest must be 64 characters.", nameof(sha256Hex));
        }
        return Path.Combine(BlobsPath, lower[..2], lower);
    }

    public StoreManifest LoadManifest()
    {
        if (!File.Exists(ManifestPath))
        {
            throw new FileNotFoundException($"Store manifest not found: {ManifestPath}", ManifestPath);
        }

        using var stream = File.OpenRead(ManifestPath);
        return JsonSerializer.Deserialize(stream, StoreManifestJsonContext.Default.StoreManifest)
            ?? throw new InvalidDataException("Store manifest deserialized to null.");
    }

    public void SaveManifest(StoreManifest manifest)
    {
        Directory.CreateDirectory(RootPath);
        string tmp = ManifestPath + ".tmp";
        using (var stream = File.Create(tmp))
        {
            JsonSerializer.Serialize(stream, manifest, StoreManifestJsonContext.Default.StoreManifest);
        }
        File.Move(tmp, ManifestPath, overwrite: true);
    }

    public string PutBytes(ReadOnlySpan<byte> data)
    {
        string hex = Convert.ToHexStringLower(SHA256.HashData(data));
        string blobPath = GetBlobPath(hex);
        if (!File.Exists(blobPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(blobPath)!);
            File.WriteAllBytes(blobPath, data);
        }
        return hex;
    }

    public async ValueTask<byte[]> ReadRangeAsync(
        string sha256Hex,
        long offset,
        int length,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);

        if (length == 0)
        {
            return [];
        }

        var buffer = new byte[length];
        int totalRead = await ReadRangeAsync(sha256Hex, offset, buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
        if (totalRead == 0)
        {
            return [];
        }
        if (totalRead != buffer.Length)
        {
            Array.Resize(ref buffer, totalRead);
        }
        return buffer;
    }

    public ValueTask<int> ReadRangeAsync(
        string sha256Hex,
        long offset,
        Memory<byte> destination,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        cancellationToken.ThrowIfCancellationRequested();

        if (destination.IsEmpty)
        {
            return ValueTask.FromResult(0);
        }

        string blobPath = GetBlobPath(sha256Hex);
        Microsoft.Win32.SafeHandles.SafeFileHandle handle;
        try
        {
            // Synchronous RandomAccess.Read on a non-overlapped handle avoids binding and tearing down
            // a 30 KB Windows IOCP ThreadPoolBoundHandle on every 64 KB chunk while allocating zero chunk buffers.
            handle = File.OpenHandle(
                blobPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                FileOptions.RandomAccess);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new CloudStoreException(
                CloudStatus.STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE,
                $"Blob {sha256Hex} is missing from CAS store at {blobPath}.",
                ex);
        }

        using (handle)
        {
            long fileLen = RandomAccess.GetLength(handle);
            if (offset >= fileLen)
            {
                return ValueTask.FromResult(0);
            }

            int toRead = (int)Math.Min(destination.Length, fileLen - offset);
            Span<byte> span = destination.Span[..toRead];
            int totalRead = 0;
            while (totalRead < toRead)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int n = RandomAccess.Read(handle, span[totalRead..], offset + totalRead);
                if (n == 0)
                {
                    break;
                }
                totalRead += n;
            }

            return ValueTask.FromResult(totalRead);
        }
    }

    public StoreManifest InitializeSyntheticStore(InitStoreOptions options)
    {
        Directory.CreateDirectory(RootPath);
        Directory.CreateDirectory(BlobsPath);

        var rng = new Xorshift64((ulong)(options.Seed == 0 ? 1 : options.Seed));
        var manifest = new StoreManifest { CreatedUtc = DateTimeOffset.UtcNow };
        long baseTicks = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc).Ticks;

        // 1. Small files (deduplicated across SmallUniqueBlobCount blobs so 10,000 placeholders initialize fast)
        int uniqueCount = Math.Max(1, Math.Min(options.SmallUniqueBlobCount, Math.Max(1, options.SmallFileCount)));
        var smallBlobs = new List<(string Sha, long Size)>(uniqueCount);
        if (options.SmallFileCount > 0)
        {
            for (int i = 0; i < uniqueCount; i++)
            {
                int size = 4096 + (int)(rng.NextUInt64() % 28_672); // 4 KB .. 32 KB (deliberately unaligned sizes)
                var data = new byte[size];
                rng.Fill(data);
                string hex = PutBytes(data);
                smallBlobs.Add((hex, size));
            }

            for (int i = 0; i < options.SmallFileCount; i++)
            {
                var blob = smallBlobs[i % smallBlobs.Count];
                int bucket = i / 100;
                manifest.Files.Add(new StoreManifestEntry
                {
                    RelativePath = $"files/bucket-{bucket:D3}/item-{i:D5}.bin",
                    Size = blob.Size,
                    Sha256Hex = blob.Sha,
                    LastWriteUtcTicks = baseTicks + i * TimeSpan.TicksPerSecond,
                });
            }
        }

        // 2. Deliberately unaligned torture files to hammer 4 KB / EOF rules
        if (options.TortureFileCount > 0)
        {
            long[] specialSizes =
            [
                0,
                1,
                4095,
                4096,
                4097,
                65_535,
                65_536,
                65_537,
                131_071,
                262_143,
                262_147,
                524_293,
                1_048_579,
                73_729,
                199_999,
                314_159,
            ];

            for (int i = 0; i < options.TortureFileCount; i++)
            {
                long size = specialSizes[i % specialSizes.Length];
                string hex = WriteDeterministicBlob(size, ref rng);
                manifest.Files.Add(new StoreManifestEntry
                {
                    RelativePath = $"torture/t-{i:D2}-{size}b.dat",
                    Size = size,
                    Sha256Hex = hex,
                    LastWriteUtcTicks = baseTicks + (i + 1) * TimeSpan.TicksPerMinute,
                });
            }
        }

        // 3. Large file (e.g., 2 GB) for video-scrubbing / exact byte-range demo
        if (options.LargeFileMb > 0)
        {
            long largeBytes = options.LargeFileMb * 1024L * 1024L;
            string hex = WriteDeterministicBlob(largeBytes, ref rng);
            manifest.Files.Add(new StoreManifestEntry
            {
                RelativePath = options.LargeFileName.Replace('\\', '/'),
                Size = largeBytes,
                Sha256Hex = hex,
                LastWriteUtcTicks = baseTicks + TimeSpan.TicksPerHour,
            });
        }

        SaveManifest(manifest);
        return manifest;
    }

    private string WriteDeterministicBlob(long size, ref Xorshift64 rng)
    {
        if (size == 0)
        {
            return PutBytes([]);
        }

        string tempPath = Path.Combine(BlobsPath, $".tmp-{Guid.NewGuid():N}");
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var chunk = new byte[Math.Min(size, 1024 * 1024)];

        using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
        {
            long remaining = size;
            while (remaining > 0)
            {
                int count = (int)Math.Min(remaining, chunk.Length);
                var span = chunk.AsSpan(0, count);
                rng.Fill(span);
                fs.Write(span);
                hasher.AppendData(span);
                remaining -= count;
            }
        }

        string hex = Convert.ToHexStringLower(hasher.GetHashAndReset());
        string finalPath = GetBlobPath(hex);
        if (File.Exists(finalPath))
        {
            File.Delete(tempPath);
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
            File.Move(tempPath, finalPath, overwrite: false);
        }
        return hex;
    }

    private struct Xorshift64(ulong state)
    {
        private ulong _state = state == 0 ? 0x9E3779B97F4A7C15UL : state;

        public ulong NextUInt64()
        {
            ulong x = _state;
            x ^= x >> 12;
            x ^= x << 25;
            x ^= x >> 27;
            _state = x;
            return x * 2685821657736338717UL;
        }

        public void Fill(Span<byte> destination)
        {
            int i = 0;
            while (i + 8 <= destination.Length)
            {
                ulong v = NextUInt64();
                BitConverter.TryWriteBytes(destination.Slice(i, 8), v);
                i += 8;
            }
            if (i < destination.Length)
            {
                Span<byte> tail = stackalloc byte[8];
                BitConverter.TryWriteBytes(tail, NextUInt64());
                tail[..(destination.Length - i)].CopyTo(destination[i..]);
            }
        }
    }
}
