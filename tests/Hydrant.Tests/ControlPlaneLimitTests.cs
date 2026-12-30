using System.Text;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class ControlPlaneLimitTests
{
    private static Task<ControlPlaneServer.BoundedLine> Read(byte[] bytes, int max = 64, Stream? stream = null)
        => ControlPlaneServer.ReadBoundedLineAsync(stream ?? new MemoryStream(bytes), max, CancellationToken.None);

    [Fact]
    public async Task ReadsOneLineAndDropsCarriageReturn()
    {
        var line = await Read(Encoding.UTF8.GetBytes("{\"action\":\"status\"}\r\nignored"));
        Assert.False(line.TooLong);
        Assert.Equal("{\"action\":\"status\"}", line.Line);
    }

    [Fact]
    public async Task AcceptsALineExactlyAtTheLimit()
    {
        var line = await Read(Encoding.ASCII.GetBytes(new string('a', 64) + "\n"));
        Assert.False(line.TooLong);
        Assert.Equal(64, line.Line!.Length);
    }

    [Fact]
    public async Task RejectsALineOverTheLimitWithoutReadingItAll()
    {
        var endless = new EndlessStream();
        var line = await Read([], max: 1024, stream: endless);
        Assert.True(line.TooLong);
        Assert.Null(line.Line);
        Assert.True(endless.Served < 16 * 1024, $"read {endless.Served} bytes");
    }

    [Fact]
    public async Task EmptyStreamIsNoRequest()
    {
        var line = await Read([]);
        Assert.False(line.TooLong);
        Assert.Null(line.Line);
    }

    [Fact]
    public async Task MultiByteCharactersSplitAcrossReadsSurvive()
    {
        byte[] text = Encoding.UTF8.GetBytes("ünïcødé\n");
        var line = await Read([], stream: new TrickleStream(text));
        Assert.Equal("ünïcødé", line.Line);
    }

    [Fact]
    public async Task SlowClientIsCutOffByCancellation()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ControlPlaneServer.ReadBoundedLineAsync(new NeverStream(), 1024, cts.Token));
    }

    private sealed class EndlessStream : Stream
    {
        public long Served;
        public override int Read(byte[] buffer, int offset, int count)
        {
            Array.Fill(buffer, (byte)'x', offset, count);
            Served += count;
            return count;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class TrickleStream(byte[] data) : Stream
    {
        private int _pos;
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= data.Length) return 0;
            buffer[offset] = data[_pos++];
            return 1;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class NeverStream : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
