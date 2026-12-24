using System.Security.Cryptography;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// Reads exactly the declared size of a file and no more. It fails, before handing out the last bytes, if the source
/// is shorter or longer than the declared size or its SHA-256 differs from the declared digest, so a file that changed
/// after it was added never completes a transfer.
/// </summary>
internal sealed class CheckedFileStream(Stream inner, long size, string? digest) : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private long _delivered;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => size;

    public override long Position
    {
        get => _delivered;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var limit = Limit(count);
        if (limit == 0)
        {
            return 0;
        }

        var read = inner.Read(buffer, offset, limit);
        var probe = read > 0 && _delivered + read == size ? inner.Read(new byte[1], 0, 1) : 0;
        return Account(buffer, offset, read, probe);
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        var limit = Limit(count);
        if (limit == 0)
        {
            return 0;
        }

        var read = await inner.ReadAsync(buffer, offset, limit, cancellationToken).ConfigureAwait(false);
        var probe = read > 0 && _delivered + read == size ? await inner.ReadAsync(new byte[1], 0, 1, cancellationToken).ConfigureAwait(false) : 0;
        return Account(buffer, offset, read, probe);
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hash.Dispose();
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    private int Limit(int count) => (int)Math.Min(count, size - _delivered);

    /// <summary>Counts <paramref name="read"/> bytes; on the read that reaches the size, checks the end and the digest.</summary>
    private int Account(byte[] buffer, int offset, int read, int probe)
    {
        if (read == 0)
        {
            throw new FileChangedException($"The file is shorter than its declared size of {size} bytes.");
        }

        _hash.AppendData(buffer, offset, read);
        _delivered += read;
        if (_delivered == size)
        {
            if (probe > 0)
            {
                throw new FileChangedException($"The file is longer than its declared size of {size} bytes.");
            }

            if (digest is not null && McpFiles.Base64Url(_hash.GetHashAndReset()) != digest)
            {
                throw new FileChangedException("The file no longer matches its digest.");
            }
        }

        return read;
    }
}

/// <summary>The bytes of a file no longer match the size or digest it was added with.</summary>
internal sealed class FileChangedException(string message) : IOException(message);
