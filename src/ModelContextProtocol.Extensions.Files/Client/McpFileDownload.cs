using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// The download targets of one tool result, handed to <see cref="McpFilesClientOptions.DownloadHandler"/>.
/// </summary>
/// <remarks>The targets themselves have been removed from the result, which never carries them to the caller.</remarks>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public sealed class McpFileDownloadContext
{
    internal McpFileDownloadContext(McpFilesClient files, string? toolName, IReadOnlyList<McpFileDownload> downloads, int omittedCount)
    {
        FilesClient = files;
        ToolName = toolName;
        Downloads = downloads;
        OmittedCount = omittedCount;
    }

    /// <summary>Gets the files client, and so the server, the result came from.</summary>
    public McpFilesClient FilesClient { get; }

    /// <summary>
    /// Gets the name of the tool whose result offered the files, as the call named it, or <see langword="null"/> when the
    /// result is the result of a task, fetched with <c>tasks/get</c>.
    /// </summary>
    public string? ToolName { get; }

    /// <summary>
    /// Gets the files offered for download, in the order of the result. Entries that fail the draft's checks for targets
    /// are left out, and so are those beyond the first <see cref="McpFilesClientOptions.MaxDownloadsPerResult"/>.
    /// </summary>
    public IReadOnlyList<McpFileDownload> Downloads { get; }

    /// <summary>
    /// Gets how many entries of the result are not in <see cref="Downloads"/>: those that fail the draft's checks for
    /// targets, and those beyond <see cref="McpFilesClientOptions.MaxDownloadsPerResult"/>.
    /// </summary>
    public int OmittedCount { get; }
}

/// <summary>A file a tool result offers for download, bound to the server that offered it.</summary>
/// <remarks>
/// The target's address and headers are not exposed: they can carry signed URLs, and the draft forbids placing them in
/// model context. <see cref="Name"/>, <see cref="MimeType"/> and <see cref="Size"/> come from the server and are untrusted.
/// </remarks>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public sealed class McpFileDownload
{
    private readonly McpFilesClient _files;
    private readonly JsonObject _target;

    internal McpFileDownload(McpFilesClient files, JsonObject target)
    {
        _files = files;
        _target = target;
        Name = target["name"]?.GetValue<string>();
        MimeType = target["mimeType"]!.GetValue<string>();
        _ = JsonNodes.TryGetInteger(target["size"], out var size);
        Size = size;
        Digest = target["digest"]?["value"]?.GetValue<string>();
        ExpiresAt = Rfc3339.Parse(target["expiresAt"]);
    }

    /// <summary>Gets the display name the server gave the file. Never use it as a path without reducing it to a safe base name.</summary>
    public string? Name { get; }

    /// <summary>Gets the media type the server declared.</summary>
    public string MimeType { get; }

    /// <summary>Gets the size in bytes the server declared; <see cref="DownloadAsync"/> checks it.</summary>
    public long Size { get; }

    /// <summary>Gets the SHA-256 digest (base64url, no padding) the server declared, if any; <see cref="DownloadAsync"/> checks it.</summary>
    public string? Digest { get; }

    /// <summary>Gets the advisory latest start of the download, if any.</summary>
    public DateTimeOffset? ExpiresAt { get; }

    /// <summary>Downloads the file into <paramref name="destination"/>, checking its size and digest.</summary>
    /// <param name="destination">The stream that receives the bytes.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>A task that completes when the download is verified.</returns>
    /// <exception cref="McpFileTransferException">The target was rejected or expired, the download failed or timed out, or the bytes fail the size or digest check. Discard what <paramref name="destination"/> received.</exception>
    /// <exception cref="ObjectDisposedException">The <see cref="McpFilesClient"/> has been disposed.</exception>
    /// <remarks>Downloaded files are untrusted content and may carry prompt injection.</remarks>
    public Task DownloadAsync(Stream destination, CancellationToken cancellationToken = default)
    {
        Throw.IfNull(destination);
        return _files.DownloadAsync(_target, destination, cancellationToken);
    }
}
