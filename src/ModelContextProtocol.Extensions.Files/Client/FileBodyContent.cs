using System.Net;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// The body of a <c>PUT</c> or <c>POST</c> without <c>form</c>: the file's bytes, with a known length, sent at most once.
/// </summary>
/// <remarks>
/// A handler that follows a 307 or 308 redirect, or otherwise resends the request, would send the body again to a
/// destination no target named. The second send fails instead, before any byte is written.
/// </remarks>
internal sealed class FileBodyContent(Stream file, long length) : HttpContent
{
    private int _sent;

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeAsync(stream, CancellationToken.None);

#if NET
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
        SerializeAsync(stream, cancellationToken);
#endif

    protected override bool TryComputeLength(out long length1)
    {
        length1 = length;
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            file.Dispose();
        }

        base.Dispose(disposing);
    }

    private Task SerializeAsync(Stream stream, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _sent, 1) != 0)
        {
            throw new BodyResentException();
        }

        return file.CopyToAsync(stream, 81920, cancellationToken);
    }
}

/// <summary>A transfer tried to send a file body a second time (a followed redirect or a resend); retrying cannot help.</summary>
internal sealed class BodyResentException() : IOException("The file body was already sent once and is never sent again; the transfer was redirected or resent.");
