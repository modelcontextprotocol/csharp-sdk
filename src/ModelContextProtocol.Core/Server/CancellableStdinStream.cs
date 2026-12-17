namespace ModelContextProtocol.Server;

/// <summary>
/// Wraps the standard input stream so that a pending read can be canceled.
/// </summary>
/// <remarks>
/// <para>
/// Neither WindowsConsoleStream nor UnixConsoleStream respect CancellationTokens or cancel any I/O on Dispose.
/// WindowsConsoleStream will return an EOS on Ctrl-C, but that is not the only reason the shutdownToken may fire.
/// </para>
/// <para>
/// A canceled read is therefore abandoned, not stopped: the read on the underlying stream keeps running and
/// can still write data later. This stream always reads into a buffer it owns and copies the data out only
/// after the read completes. It never hands the caller's buffer to the underlying stream, because that buffer
/// may be a pooled array, for example a <see cref="System.IO.Pipelines.PipeReader"/> segment, which goes back
/// to its pool once the caller stops reading. The data of an abandoned read is not lost: the next read
/// returns it.
/// </para>
/// </remarks>
internal sealed class CancellableStdinStream(Stream stdinStream) : Stream
{
    internal const int BufferSize = 64 * 1024;

    private readonly byte[] _buffer = new byte[BufferSize];
    private Task<int>? _pendingRead;
    private int _bufferedOffset;
    private int _bufferedCount;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadCoreAsync(new Memory<byte>(buffer, offset, count), cancellationToken).AsTask();

#if NET
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => ReadCoreAsync(buffer, cancellationToken);
#endif

    private async ValueTask<int> ReadCoreAsync(Memory<byte> destination, CancellationToken cancellationToken)
    {
        if (destination.IsEmpty)
        {
            return 0;
        }

        if (_bufferedCount == 0)
        {
            // Continue a read that an earlier, canceled call abandoned instead of starting a second one.
            Task<int> read = _pendingRead ??= stdinStream.ReadAsync(_buffer, 0, _buffer.Length, CancellationToken.None);

            int count;
            try
            {
                count = await read.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch when (read.IsFaulted || read.IsCanceled)
            {
                // The read itself failed, so there is nothing to continue.
                _pendingRead = null;
                throw;
            }

            _pendingRead = null;
            _bufferedOffset = 0;
            _bufferedCount = count;

            if (count == 0)
            {
                return 0;
            }
        }

        int copied = Math.Min(_bufferedCount, destination.Length);
        _buffer.AsSpan(_bufferedOffset, copied).CopyTo(destination.Span);
        _bufferedOffset += copied;
        _bufferedCount -= copied;
        return copied;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            stdinStream.Dispose();
        }

        base.Dispose(disposing);
    }

    // The McpServer shouldn't call flush on the stdin Stream, but it doesn't need to throw just in case.
    public override void Flush() { }

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
