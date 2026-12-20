using System.Text.Json.Nodes;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>Takes the download targets out of final tool results and hands them to the download handler.</summary>
internal static class FileDownloads
{
    /// <summary>
    /// Removes the extension's entry from a final result's <c>_meta</c>, so that no target reaches the caller, and hands
    /// the valid download targets, at most <see cref="McpFilesClientOptions.MaxDownloadsPerResult"/> of them, to the
    /// download handler.
    /// </summary>
    /// <param name="files">The client the targets are downloaded with.</param>
    /// <param name="options">The client's options.</param>
    /// <param name="result">The final result; its targets are removed.</param>
    /// <param name="toolName">The tool's name, if known.</param>
    /// <param name="offer">
    /// Whether to hand the targets to the handler; <see langword="false"/> only removes them, for a result already offered.
    /// </param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    public static async ValueTask HandleFinalResultAsync(
        McpFilesClient files, McpFilesClientOptions options, JsonObject result, string? toolName, CancellationToken cancellationToken, bool offer = true)
    {
        if (result["_meta"] is not JsonObject meta)
        {
            return;
        }

        if (!JsonNodes.HasUniqueMembers(meta))
        {
            // It cannot be read or changed, and may hold targets; the tool ran, so its result is still returned.
            _ = result.Remove("_meta");
            return;
        }

        if (!meta.ContainsKey(McpFiles.ExtensionId))
        {
            return;
        }

        var entry = meta[McpFiles.ExtensionId];
        _ = meta.Remove(McpFiles.ExtensionId);
        if (meta.Count == 0)
        {
            _ = result.Remove("_meta");
        }

        if (!offer || options.DownloadHandler is not { } handler || entry is not JsonObject extension ||
            !JsonNodes.HasUniqueMembers(extension) || extension["downloads"] is not JsonArray downloads)
        {
            return;
        }

        var offered = new List<McpFileDownload>();
        var omitted = 0;
        foreach (var node in downloads)
        {
            if (offered.Count == options.MaxDownloadsPerResult || node is not JsonObject target)
            {
                omitted++;
                continue;
            }

            try
            {
                // A malformed entry is skipped; it must not hide the others. DownloadAsync checks the target again.
                TargetValidator.ValidateShape(target, upload: false);
                offered.Add(new McpFileDownload(files, (JsonObject)target.DeepClone()));
            }
            catch (TargetRejectedException)
            {
                omitted++;
            }
        }

        if (offered.Count > 0)
        {
            await handler(new McpFileDownloadContext(files, toolName, offered, omitted), cancellationToken).ConfigureAwait(false);
        }
    }
}
