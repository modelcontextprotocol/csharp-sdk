namespace ModelContextProtocol.Extensions.Files;

/// <summary>A file added to <see cref="McpFilesClient"/>: its argument value and a way to open its bytes.</summary>
internal sealed record RegisteredFile(FileInput Input, Func<CancellationToken, ValueTask<Stream>> Open)
{
    /// <summary>
    /// Opens the file through a <see cref="CheckedFileStream"/>, which yields exactly the declared size and only the bytes
    /// the digest describes.
    /// </summary>
    public async ValueTask<Stream> OpenCheckedAsync(CancellationToken cancellationToken) =>
        new CheckedFileStream(await Open(cancellationToken).ConfigureAwait(false), Input.Size, Input.Digest?.Value);
}
