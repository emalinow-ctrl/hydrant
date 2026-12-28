using System.Buffers;
using System.Collections.Concurrent;

namespace Hydrant.Core;

/// <summary>
/// Pinned Object Heap (<see cref="GC.AllocateArray{T}(int, bool)"/>) buffer pool for hot-path
/// <c>Socket.Receive</c> and <c>CfExecute(TRANSFER_DATA)</c> transfers.
/// Buffers stay permanently pinned on the POH across reads so neither the socket layer nor
/// <c>CfExecute</c> pays per-chunk allocation or GC relocation overhead.
/// </summary>
public static class PinnedBufferPool
{
    private const int MaxPerBucket = 16;

    private static readonly int[] BucketSizes =
    [
        65_536,      // 64 KiB
        262_144,     // 256 KiB
        524_288,     // 512 KiB
        1_048_576,   // 1 MiB
        2_097_152,   // 2 MiB
        4_194_304,   // 4 MiB
    ];

    private static readonly ConcurrentBag<byte[]>[] Buckets =
    [
        new(), new(), new(), new(), new(), new(),
    ];

    public static byte[] Rent(int minimumLength)
    {
        for (int i = 0; i < BucketSizes.Length; i++)
        {
            if (minimumLength <= BucketSizes[i])
            {
                if (Buckets[i].TryTake(out byte[]? buf))
                {
                    return buf;
                }
                return GC.AllocateUninitializedArray<byte>(BucketSizes[i], pinned: true);
            }
        }
        return ArrayPool<byte>.Shared.Rent(minimumLength);
    }

    public static void Return(byte[] buffer)
    {
        for (int i = 0; i < BucketSizes.Length; i++)
        {
            if (buffer.Length == BucketSizes[i])
            {
                if (Buckets[i].Count < MaxPerBucket)
                {
                    Buckets[i].Add(buffer);
                }
                return;
            }
        }
        ArrayPool<byte>.Shared.Return(buffer);
    }
}
