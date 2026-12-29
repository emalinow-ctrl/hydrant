using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace Hydrant.Core;

/// <summary>
/// Format-aware speculative prefetcher that detects container file extensions from the mount
/// manifest and fetches known structural metadata in parallel with the first <c>offset == 0</c> read:
/// <list type="bullet">
///   <item><b>MP4 / MOV / MKV / WebM:</b> pre-fetches the trailing 256 KB (<c>moov</c> atom / MKV Cues) and the first 1 MB GOP in the same WAN RTT, cutting video Time-to-First-Frame (TTFF) from 3 RTTs to 1 RTT.</item>
///   <item><b>Parquet / ZIP:</b> pre-fetches the trailing 64 KB footer / Central Directory in parallel with the header.</item>
///   <item><b>Safetensors:</b> inspects the 8-byte little-endian header length and pre-fetches the full JSON tensor index.</item>
/// </list>
/// Prefetched ranges are held in a tiny bounded one-shot memory map and released as soon as consumed.
/// </summary>
public sealed class FormatAwarePrefetchBlobStore : IBlobStore
{
    private const int MediaTailBytes = 256 * 1024;
    private const int MediaFirstGopBytes = 1024 * 1024;
    private const int FooterTailBytes = 64 * 1024;
    private const long MaxSafetensorsHeaderBytes = 8L * 1024 * 1024;

    private readonly IBlobStore _inner;
    private readonly Dictionary<string, FileHint> _hints = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _triggered = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(string Sha, long Start, int Length), Task<byte[]>> _prefetched = new();
    private long _prefetchHits;
    private long _prefetchLaunched;

    public long PrefetchHits => Interlocked.Read(ref _prefetchHits);
    public long PrefetchLaunched => Interlocked.Read(ref _prefetchLaunched);

    public FormatAwarePrefetchBlobStore(IBlobStore inner, StoreManifest manifest)
    {
        _inner = inner;
        foreach (StoreManifestEntry entry in manifest.Files)
        {
            FormatKind kind = ClassifyExtension(entry.RelativePath);
            if (kind != FormatKind.None && entry.Size > 128 * 1024)
            {
                _hints[entry.Sha256Hex] = new FileHint(kind, entry.Size);
            }
        }
    }

    public static FormatKind ClassifyExtension(string relativePath)
    {
        string ext = Path.GetExtension(relativePath);
        if (string.IsNullOrEmpty(ext)) return FormatKind.None;
        return ext.ToLowerInvariant() switch
        {
            ".mp4" or ".m4v" or ".mov" or ".mkv" or ".webm" or ".avi" => FormatKind.MediaContainer,
            ".parquet" or ".zip" => FormatKind.TailFooter,
            ".safetensors" => FormatKind.Safetensors,
            _ => FormatKind.None,
        };
    }

    public async ValueTask<byte[]> ReadRangeAsync(string sha256Hex, long offset, int length, CancellationToken cancellationToken)
    {
        if (length <= 0) return [];
        byte[] buf = new byte[length];
        int n = await ReadRangeAsync(sha256Hex, offset, buf.AsMemory(), cancellationToken).ConfigureAwait(false);
        if (n != buf.Length) Array.Resize(ref buf, n);
        return buf;
    }

    public async ValueTask<int> ReadRangeAsync(string sha256Hex, long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        if (destination.IsEmpty)
        {
            return 0;
        }

        // 1. Check if this read is covered by a format-aware speculative prefetch already in flight/ready.
        if (TryFindCoveringPrefetch(sha256Hex, offset, destination.Length, out var key, out Task<byte[]>? task))
        {
            try
            {
                byte[] data = await task!.WaitAsync(cancellationToken).ConfigureAwait(false);
                int sliceOff = (int)(offset - key.Start);
                if (sliceOff >= 0 && sliceOff < data.Length)
                {
                    int take = Math.Min(destination.Length, data.Length - sliceOff);
                    data.AsSpan(sliceOff, take).CopyTo(destination.Span);
                    Interlocked.Increment(ref _prefetchHits);

                    // Release one-shot buffer once its tail is consumed
                    if (sliceOff + take >= key.Length)
                    {
                        _prefetched.TryRemove(key, out _);
                    }
                    return take;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                _prefetched.TryRemove(key, out _);
            }
        }

        // 2. On first header read (offset == 0), fire format-specific parallel prefetches BEFORE
        //    awaiting the header so header + moov/footer + first GOP return in ONE single WAN RTT!
        FileHint hint = default;
        bool hasHint = offset == 0 && _hints.TryGetValue(sha256Hex, out hint);
        if (hasHint && _triggered.TryAdd(sha256Hex, 1))
        {
            if (hint.Kind == FormatKind.MediaContainer)
            {
                long tailStart = Align4K(Math.Max(0, hint.Size - MediaTailBytes));
                int tailLen = (int)Math.Min(MediaTailBytes, hint.Size - tailStart);
                if (tailLen > 0 && tailStart >= destination.Length)
                {
                    LaunchPrefetch(sha256Hex, tailStart, tailLen);
                }

                long gopStart = destination.Length;
                int gopLen = (int)Math.Min(MediaFirstGopBytes, Math.Max(0, hint.Size - gopStart));
                if (gopLen > 0 && gopStart + gopLen <= tailStart)
                {
                    LaunchPrefetch(sha256Hex, gopStart, gopLen);
                }
            }
            else if (hint.Kind == FormatKind.TailFooter)
            {
                long tailStart = Align4K(Math.Max(0, hint.Size - FooterTailBytes));
                int tailLen = (int)Math.Min(FooterTailBytes, hint.Size - tailStart);
                if (tailLen > 0 && tailStart >= destination.Length)
                {
                    LaunchPrefetch(sha256Hex, tailStart, tailLen);
                }
            }
        }

        int read = await _inner.ReadRangeAsync(sha256Hex, offset, destination, cancellationToken).ConfigureAwait(false);

        // 3. Safetensors: parse the 8-byte little-endian JSON header length and prefetch the rest of the header.
        if (hasHint && hint.Kind == FormatKind.Safetensors && read >= 8)
        {
            ulong jsonLen = BinaryPrimitives.ReadUInt64LittleEndian(destination.Span[..8]);
            long totalHdr = 8L + (long)Math.Min(jsonLen, (ulong)MaxSafetensorsHeaderBytes);
            if (totalHdr > read && totalHdr <= hint.Size)
            {
                long remStart = read;
                int remLen = (int)Math.Min(MaxSafetensorsHeaderBytes, totalHdr - remStart);
                if (remLen > 0)
                {
                    LaunchPrefetch(sha256Hex, remStart, remLen);
                }
            }
        }

        return read;
    }

    private void LaunchPrefetch(string sha256Hex, long start, int length)
    {
        var key = (sha256Hex, start, length);
        if (_prefetched.ContainsKey(key))
        {
            return;
        }
        Interlocked.Increment(ref _prefetchLaunched);
        _prefetched[key] = Task.Run(async () =>
        {
            byte[] buf = new byte[length];
            int n = await _inner.ReadRangeAsync(sha256Hex, start, buf.AsMemory(), CancellationToken.None).ConfigureAwait(false);
            if (n != buf.Length)
            {
                Array.Resize(ref buf, n);
            }
            return buf;
        });
    }

    private bool TryFindCoveringPrefetch(
        string sha256Hex,
        long offset,
        int length,
        out (string Sha, long Start, int Length) matchedKey,
        out Task<byte[]>? matchedTask)
    {
        foreach (var kv in _prefetched)
        {
            if (string.Equals(kv.Key.Sha, sha256Hex, StringComparison.OrdinalIgnoreCase) &&
                offset >= kv.Key.Start &&
                offset + length <= kv.Key.Start + kv.Key.Length)
            {
                matchedKey = kv.Key;
                matchedTask = kv.Value;
                return true;
            }
        }
        matchedKey = default;
        matchedTask = null;
        return false;
    }

    private static long Align4K(long offset) => (offset / 4096L) * 4096L;

    public enum FormatKind
    {
        None = 0,
        MediaContainer = 1,
        TailFooter = 2,
        Safetensors = 3,
    }

    private readonly record struct FileHint(FormatKind Kind, long Size);
}
