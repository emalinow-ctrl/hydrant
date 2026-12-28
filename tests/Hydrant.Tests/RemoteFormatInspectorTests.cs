using System.Buffers.Binary;
using System.Text;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class RemoteFormatInspectorTests
{
    private sealed class MemSource(byte[] data) : IRangeSource
    {
        public long ReadBytes;
        public long Length => data.Length;
        public ValueTask<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken ct)
        {
            int n = (int)Math.Min(destination.Length, Math.Max(0, data.Length - offset));
            Interlocked.Add(ref ReadBytes, n);
            if (n > 0)
            {
                data.AsSpan((int)offset, n).CopyTo(destination.Span);
            }
            return ValueTask.FromResult(n);
        }
        public void Dispose() { }
    }

    [Fact]
    public async Task SafeTensorsInspectorReadsHeaderOnlyWithoutTouchingWeights()
    {
        string headerJson = """{"__metadata__":{"format":"pt"},"layer0.weight":{"dtype":"F16","shape":[4,8],"data_offsets":[0,64]},"layer0.bias":{"dtype":"F16","shape":[8],"data_offsets":[64,80]}}""";
        byte[] jsonBytes = Encoding.UTF8.GetBytes(headerJson);
        byte[] file = new byte[8 + jsonBytes.Length + 1024 * 1024]; // 1 MiB fake weights
        BinaryPrimitives.WriteUInt64LittleEndian(file, (ulong)jsonBytes.Length);
        jsonBytes.CopyTo(file, 8);

        using var src = new MemSource(file);
        SafeTensorsInspection info = await RemoteFormatInspector.InspectSafeTensorsAsync(src);

        Assert.Equal(2, info.Tensors.Count);
        Assert.Equal("layer0.weight", info.Tensors[0].Name);
        Assert.Equal("F16", info.Tensors[0].DType);
        Assert.Equal([4L, 8L], info.Tensors[0].Shape);
        Assert.Equal(64, info.Tensors[0].ByteLength);
        Assert.Equal(8 + jsonBytes.Length, src.ReadBytes); // Zero weight bytes read!
    }

    [Fact]
    public async Task ParquetInspectorValidatesHeadTailMagicAndFooterLength()
    {
        byte[] file = new byte[4096];
        "PAR1"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(file.Length - 8), 128);
        "PAR1"u8.CopyTo(file.AsSpan(file.Length - 4));

        using var src = new MemSource(file);
        ParquetInspection info = await RemoteFormatInspector.InspectParquetAsync(src);

        Assert.True(info.ValidMagic);
        Assert.Equal(128u, info.FooterLength);
        Assert.Equal(12, src.ReadBytes); // Only 4 head + 8 tail bytes!
    }

    [Fact]
    public async Task RemoteTarBlobStoreMountsAndReadsExactSlice()
    {
        byte[] payload = Encoding.UTF8.GetBytes("hello-from-tar-range-hydration!");
        byte[] tar = new byte[512 + 512 + 512]; // header + 1 data block + zero EOF block
        Encoding.ASCII.GetBytes("docs/hello.txt").CopyTo(tar, 0);
        Encoding.ASCII.GetBytes(Convert.ToString(payload.Length, 8).PadLeft(11, '0')).CopyTo(tar, 124);
        tar[156] = (byte)'0';
        payload.CopyTo(tar, 512);

        using var src = new MemSource(tar);
        using var store = await RemoteTarBlobStore.OpenAsync(src, "test.tar");

        Assert.Single(store.Manifest.Files);
        Assert.Equal("docs/hello.txt", store.Manifest.Files[0].RelativePath);
        byte[] slice = await store.ReadRangeAsync(store.Manifest.Files[0].Sha256Hex, 6, 4, default);
        Assert.Equal("from", Encoding.UTF8.GetString(slice));
    }
}
