using System.Diagnostics.CodeAnalysis;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>Options for the server side of the MCP Files extension.</summary>
/// <remarks>
/// The defaults suit a server that untrusted clients can reach. Per-user or per-client quotas are the upload store's
/// job: refuse a target from <see cref="McpFileUploadStore.CreateTargetAsync"/>.
/// </remarks>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public sealed class McpFilesServerOptions
{
    /// <summary>Gets or sets the largest total decoded size of inline data in one request; 0 disables inline transfer. Default 1 MiB.</summary>
    public long MaxInlineBytes { get; set; } = 1024 * 1024;

    /// <summary>
    /// Gets or sets the largest size of one file, inline or out of band; 0 means no limit. Default 100 MiB. A tool's
    /// <see cref="McpFileAttribute.MaxSize"/> can only lower it.
    /// </summary>
    public long MaxFileSize { get; set; } = 100L * 1024 * 1024;

    /// <summary>Gets or sets the largest number of files in one call; 0 means no limit. Default 32.</summary>
    public int MaxFilesPerCall { get; set; } = 32;

    /// <summary>
    /// Gets or sets a value that isolates this server's <c>requestState</c> from other MCP servers that share the
    /// application's Data Protection key ring. Every instance of one server must use the same value.
    /// </summary>
    public string? ProtectionDiscriminator { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a tool that restricts types accepts a declared type the server cannot
    /// check against the bytes. Default <see langword="false"/>: such a file is refused before it is uploaded.
    /// </summary>
    /// <remarks>
    /// The server checks the signatures of PDF, PNG, JPEG, GIF, ZIP and Office Open XML files, and checks
    /// <c>text/plain</c>, <c>text/csv</c>, <c>text/markdown</c> and <c>text/tab-separated-values</c> as UTF-8 without
    /// control characters. Prefer a <see cref="ContentInspector"/>, or <see cref="McpFileAttribute.TrustDeclaredType"/>
    /// on a single tool.
    /// </remarks>
    public bool TrustUnverifiedMediaTypes { get; set; }

    /// <summary>
    /// Gets or sets a check of the content of each file of a tool that restricts types; returning
    /// <see langword="false"/> refuses the file with a tool error.
    /// </summary>
    /// <remarks>
    /// It runs after the built-in check, once per logical call, and decides alone for types without a built-in check.
    /// It must not keep the stream it opens.
    /// </remarks>
    public Func<McpFileInspectionContext, CancellationToken, ValueTask<bool>>? ContentInspector { get; set; }

    /// <summary>
    /// Gets or sets the store for out-of-band uploads. When <see langword="null"/>, the <see cref="McpFileUploadStore"/>
    /// registered with <c>WithUploadStore</c> is used; without one, the server accepts files inline only.
    /// </summary>
    public McpFileUploadStore? UploadStore { get; set; }

    /// <summary>Gets or sets how long the <c>requestState</c> of an upload request stays valid, for the transfer and the retry. Default 30 minutes.</summary>
    /// <remarks>A tool that asks for input after its uploads were confirmed gets a new <c>requestState</c> with this lifetime.</remarks>
    public TimeSpan RequestStateLifetime { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Gets or sets how long an upload target accepts the start of a transfer. Must be shorter than
    /// <see cref="RequestStateLifetime"/>. Default 15 minutes.
    /// </summary>
    public TimeSpan UploadTargetLifetime { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Gets or sets a value indicating whether tools with file arguments are hidden from clients that do not declare the extension. Default <see langword="true"/>.</summary>
    public bool HideFileToolsFromClientsWithoutExtension { get; set; } = true;

    internal void Validate(string paramName)
    {
        if (RequestStateLifetime <= TimeSpan.Zero || UploadTargetLifetime <= TimeSpan.Zero || UploadTargetLifetime >= RequestStateLifetime)
        {
            throw new ArgumentException("UploadTargetLifetime must be positive and shorter than RequestStateLifetime.", paramName);
        }

        if (MaxInlineBytes < 0 || MaxFileSize < 0 || MaxFilesPerCall < 0)
        {
            throw new ArgumentException("The size and file limits must not be negative.", paramName);
        }
    }
}
