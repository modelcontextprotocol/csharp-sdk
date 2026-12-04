using ModelContextProtocol.Server;
using System.Text;

namespace ModelContextProtocol.Tests.Transport;

public class CancellableStdinStreamTests
{
    [Fact]
    public async Task Canceled_Read_Does_Not_Write_Into_The_Callers_Buffer_Later()
    {
        var inner = new ControlledStream();
        using var stream = new CancellableStdinStream(inner);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        // The caller's buffer stands in for a pooled PipeReader segment.
        byte[] callerBuffer = new byte[16];
        Task<int> read = stream.ReadAsync(callerBuffer, 0, callerBuffer.Length, cts.Token);
        Assert.False(read.IsCompleted);
        Assert.NotSame(callerBuffer, inner.LastBuffer);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);

        // The abandoned read on the underlying stream completes after the caller gave up on it, as a
        // console read does when the peer writes to stdin while the transport is being disposed.
        inner.Complete("hello"u8);
        Assert.All(callerBuffer, b => Assert.Equal(0, b));

        // The data of the abandoned read is not lost.
        byte[] next = new byte[16];
        int count = await stream.ReadAsync(next, 0, next.Length, TestContext.Current.CancellationToken);
        Assert.Equal("hello", Encoding.UTF8.GetString(next, 0, count));
        Assert.Equal(1, inner.ReadCount);
    }

    [Fact]
    public async Task Data_Larger_Than_The_Callers_Buffer_Is_Returned_Over_Several_Reads()
    {
        var inner = new ControlledStream();
        using var stream = new CancellableStdinStream(inner);

        byte[] buffer = new byte[3];
        Task<int> first = stream.ReadAsync(buffer, 0, buffer.Length, TestContext.Current.CancellationToken);
        inner.Complete("abcdefg"u8);

        Assert.Equal(3, await first);
        Assert.Equal("abc", Encoding.UTF8.GetString(buffer, 0, 3));
        Assert.Equal(3, await stream.ReadAsync(buffer, 0, buffer.Length, TestContext.Current.CancellationToken));
        Assert.Equal("def", Encoding.UTF8.GetString(buffer, 0, 3));
        Assert.Equal(1, await stream.ReadAsync(buffer, 0, buffer.Length, TestContext.Current.CancellationToken));
        Assert.Equal("g", Encoding.UTF8.GetString(buffer, 0, 1));
        Assert.Equal(1, inner.ReadCount);
    }

    [Fact]
    public async Task End_Of_Stream_Is_Returned_As_Zero()
    {
        var inner = new ControlledStream();
        using var stream = new CancellableStdinStream(inner);

        Task<int> read = stream.ReadAsync(new byte[8], 0, 8, TestContext.Current.CancellationToken);
        inner.Complete([]);

        Assert.Equal(0, await read);
    }

    /// <summary>
    /// A stream whose reads, like console reads, ignore cancellation and complete only when the test says so.
    /// </summary>
    private sealed class ControlledStream : Stream
    {
        private TaskCompletionSource<int>? _pending;

        public byte[]? LastBuffer { get; private set; }
        private int _lastOffset;

        public int ReadCount { get; private set; }

        public void Complete(ReadOnlySpan<byte> data)
        {
            data.CopyTo(LastBuffer.AsSpan(_lastOffset));
            _pending!.SetResult(data.Length);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ReadCount++;
            LastBuffer = buffer;
            _lastOffset = offset;
            _pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            return _pending.Task;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
