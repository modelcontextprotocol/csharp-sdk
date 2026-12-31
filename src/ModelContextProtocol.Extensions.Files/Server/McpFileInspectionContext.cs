using System.Diagnostics.CodeAnalysis;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// A file whose content <see cref="McpFilesServerOptions.ContentInspector"/> checks against the types its tool accepts.
/// </summary>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public sealed class McpFileInspectionContext
{
    private readonly Func<CancellationToken, ValueTask<Stream>> _open;

    internal McpFileInspectionContext(
        string toolName, string argumentName, FileInput file, IReadOnlyList<string> accept, bool verifiedBySignature,
        Func<CancellationToken, ValueTask<Stream>> open)
    {
        ToolName = toolName;
        ArgumentName = argumentName;
        File = file;
        Accept = accept;
        VerifiedBySignature = verifiedBySignature;
        _open = open;
    }

    /// <summary>Gets the name of the tool.</summary>
    public string ToolName { get; }

    /// <summary>Gets the name of the tool argument that holds the file.</summary>
    public string ArgumentName { get; }

    /// <summary>
    /// Gets the file's metadata as the client declared it, without <see cref="FileInput.Data"/>. Its
    /// <see cref="FileInput.MimeType"/> and <see cref="FileInput.Name"/> are client-asserted; the size and the digest, if
    /// present, have been checked against the bytes.
    /// </summary>
    public FileInput File { get; }

    /// <summary>Gets the media types and extensions the tool accepts.</summary>
    public IReadOnlyList<string> Accept { get; }

    /// <summary>
    /// Gets a value indicating whether the server's built-in check confirmed the declared type (by the signature of a
    /// known binary format, or as plain text), or, for <c>application/octet-stream</c>, the type of the name's extension if
    /// the tool accepts that extension. When <see langword="false"/>, the server knows no check for that type, and the file
    /// is refused unless the inspector returns <see langword="true"/>.
    /// </summary>
    public bool VerifiedBySignature { get; }

    /// <summary>Opens the bytes of the file.</summary>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>A readable stream the caller disposes.</returns>
    public ValueTask<Stream> OpenReadAsync(CancellationToken cancellationToken = default) => _open(cancellationToken);
}
