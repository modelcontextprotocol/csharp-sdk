using System.Diagnostics.CodeAnalysis;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// Restricts a file parameter of a tool. Every <see cref="IMcpFile"/> or <see cref="FileInput"/> parameter (or array of
/// them) is a file argument; this attribute adds the <c>accept</c> and <c>maxSize</c> of its <c>x-mcp-file</c> keyword.
/// </summary>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class McpFileAttribute : Attribute
{
    /// <summary>Gets or sets accepted media types (<c>image/*</c> allowed) or dot-prefixed extensions; empty accepts any file.</summary>
    /// <remarks>
    /// With a restriction, the server checks the bytes against the declared type and refuses a type it cannot check (see
    /// <see cref="McpFilesServerOptions.TrustUnverifiedMediaTypes"/>), so list the exact types the tool handles rather
    /// than a pattern such as <c>image/*</c>, which also matches <c>image/svg+xml</c>.
    /// </remarks>
    public string[] Accept { get; set; } = [];

    /// <summary>Gets or sets the largest decoded size of each file in bytes; 0 means the server's <see cref="McpFilesServerOptions.MaxFileSize"/>.</summary>
    public long MaxSize { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the schema requires <c>digest</c>, so that the server checks every
    /// file's bytes against it, including inline data. Default <see langword="false"/>: a digest is checked when present.
    /// </summary>
    public bool RequireDigest { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the tool accepts a declared type that the server cannot check against the
    /// bytes, as <see cref="McpFilesServerOptions.TrustUnverifiedMediaTypes"/> does for every tool. Default
    /// <see langword="false"/>.
    /// </summary>
    /// <remarks>Set it only if the tool treats the bytes as untrusted whatever the declared type, for example if it never serves them to a browser.</remarks>
    public bool TrustDeclaredType { get; set; }
}
