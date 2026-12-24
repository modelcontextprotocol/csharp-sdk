using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// Prepares the arguments of a tool call: writes each added file's metadata into its argument, inline or pending for
/// out-of-band upload.
/// </summary>
internal static class FileArguments
{
    // Inline files are held in memory as bytes and as a base64 string, whose length .NET caps near 2^30 characters.
    private const long MaxInlineBytesHardLimit = 512L * 1024 * 1024;

    /// <summary>
    /// Writes each added file's metadata into its argument and puts it into <c>data</c> while it fits the server's inline
    /// budget; the rest stay pending for out-of-band transfer. The result is kept for the logical call, so every retry
    /// sends the same arguments.
    /// </summary>
    public static async ValueTask<ToolCallState> PrepareAsync(
        McpClient client,
        JsonRpcRequest request,
        IReadOnlyDictionary<string, RegisteredFile> registered,
        McpFilesClientOptions options,
        ToolSchemas schemas,
        CancellationToken cancellationToken)
    {
        var state = new ToolCallState();
        if (request.Params?["arguments"] is not JsonObject original)
        {
            return state;
        }

        // The added files the arguments name, captured now so that a concurrent RemoveFile cannot remove one halfway.
        var added = new Dictionary<string, RegisteredFile>(StringComparer.Ordinal);
        var shaped = false;
        Scan(original, registered, added, ref shaped);
        if (added.Count == 0 && !shaped)
        {
            return state;
        }

        var server = McpFiles.GetSettings(client.ServerCapabilities);
        if (server is null)
        {
            return added.Count == 0 ? state
                : throw new InvalidOperationException($"The server does not advertise the '{McpFiles.ExtensionId}' extension.");
        }

        var toolName = JsonNodes.AsString(request.Params["name"]);
        var schema = toolName is null ? null : await schemas.GetInputSchemaAsync(client, toolName, cancellationToken).ConfigureAwait(false);
        if (schema is null)
        {
            // Without the tool's schema there are no file positions: added files are never bound by id alone.
            return added.Count == 0 ? state
                : throw new InvalidOperationException(
                    $"Tool '{toolName}' is not listed by the server, so it has no '{McpFiles.SchemaKeyword}' argument for the added files.");
        }

        // A copy: the filter changes the arguments it sends, never the caller's request.
        var arguments = (JsonObject)original.DeepClone();
        var positions = FileSchemaPositions.Find(schema, arguments);
        var files = new List<(JsonObject Node, RegisteredFile File)>();
        var others = new List<JsonObject>();
        Collect(arguments, positions, added, files, others);

        var changed = false;
        foreach (var other in others)
        {
            // "data": null is not allowed; serializers that write nulls produce it. An empty file must omit data.
            if (other.ContainsKey("data") &&
                (other["data"] is null || (other["data"] is JsonValue empty && empty.TryGetValue(out string? emptyText) && emptyText.Length == 0 &&
                                           JsonNodes.TryGetInteger(other["size"], out var emptySize) && emptySize == 0)))
            {
                _ = other.Remove("data");
                changed = true;
            }

            if (other["data"] is null && JsonNodes.TryGetInteger(other["size"], out var size) && size > 0)
            {
                state.Unfillable.Add(other["id"]!.GetValue<string>());
            }
        }

        if (files.Count == 0)
        {
            state.Arguments = changed ? arguments : null;
            return state;
        }

        // Clients must make each id unique within the call.
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in files.Select(f => f.Node).Concat(others))
        {
            var id = node["id"]!.GetValue<string>();
            if (!ids.Add(id))
            {
                throw new InvalidOperationException($"File id '{id}' appears more than once in the call.");
            }
        }

        long budget = JsonNodes.TryGetInteger(server["maxInlineBytes"], out var bytes) ? Math.Max(0, bytes) : 0;
        var outOfBand = options.Upload && server["upload"] is JsonObject;

        // Inline data the caller already set counts against the same budget.
        foreach (var other in others)
        {
            if (other["data"] is JsonValue data && data.TryGetValue(out string? text))
            {
                budget -= DecodedLength(text);
            }
        }

        if (budget < 0)
        {
            throw new InvalidOperationException("The inline data already in the arguments exceeds the server's inline limit.");
        }

        // When the server accepts uploads, added files beyond this client's own inline limit go out of band; otherwise
        // the client's limit for servers without uploads applies. Whatever the options say, no call inlines more than the
        // hard limit.
        var clientBudget = Math.Min(outOfBand ? options.MaxInlineBytes : options.MaxInlineBytesWithoutUpload, MaxInlineBytesHardLimit);

        foreach (var (node, file) in files)
        {
            // The arguments say what the caller or a model wrote; the bytes sent are the added file's, so its metadata
            // replaces whatever the node held, and no more bytes than its declared size are ever sent.
            WriteMetadata(node, file.Input);
            if (file.Input.Size == 0)
            {
                continue;
            }

            if (file.Input.Size <= budget && file.Input.Size <= clientBudget && (!options.PreferOutOfBand || !outOfBand))
            {
                budget -= file.Input.Size;
                clientBudget -= file.Input.Size;
                node["data"] = Convert.ToBase64String(await ReadInlineAsync(file, cancellationToken).ConfigureAwait(false));
            }
            else if (outOfBand)
            {
                state.Pending[file.Input.Id] = file;
            }
            else
            {
                var limit = file.Input.Size > clientBudget
                    ? $"the inline data this client still sends in this call ({clientBudget} bytes; see {nameof(McpFilesClientOptions)}.{nameof(McpFilesClientOptions.MaxInlineBytesWithoutUpload)})"
                    : $"the inline data the server still accepts in this call ({budget} bytes)";
                throw new InvalidOperationException(
                    $"File '{file.Input.Name}' ({file.Input.Size} bytes) exceeds {limit}, and the server does not accept out-of-band uploads.");
            }
        }

        state.Arguments = arguments;
        return state;
    }

    private static void WriteMetadata(JsonObject node, FileInput input)
    {
        node.Clear();
        node["id"] = input.Id;
        if (input.Name is not null)
        {
            node["name"] = input.Name;
        }

        node["mimeType"] = input.MimeType;
        node["size"] = input.Size;
        node["digest"] = new JsonObject { ["algorithm"] = McpFiles.Sha256, ["value"] = input.Digest!.Value };
    }

    /// <summary>
    /// Finds, anywhere in the arguments, the added files they name and whether any object has the
    /// <see cref="FileInput"/> shape. A file added to another <see cref="McpFilesClient"/> is not among them: its bytes are never sent
    /// through this one.
    /// </summary>
    private static void Scan(
        JsonNode? node, IReadOnlyDictionary<string, RegisteredFile> registered, Dictionary<string, RegisteredFile> added, ref bool shaped)
    {
        switch (node)
        {
            case JsonObject obj when JsonNodes.AsString(obj["id"]) is { } fileId && registered.TryGetValue(fileId, out var file):
                added[fileId] = file;
                break;
            case JsonObject obj:
                shaped |= IsFileInputShaped(obj);
                foreach (var member in obj)
                {
                    Scan(member.Value, registered, added, ref shaped);
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    Scan(item, registered, added, ref shaped);
                }

                break;
        }
    }

    /// <summary>
    /// Collects the objects at <c>x-mcp-file</c> positions: the added files among them, with the registered file
    /// <see cref="Scan"/> captured, and the other <see cref="FileInput"/>-shaped ones, whose ids and inline <c>data</c>
    /// count too (see <see cref="IsFileInputShaped"/>). An added file anywhere else is refused; other objects elsewhere
    /// are left alone.
    /// </summary>
    private static void Collect(
        JsonNode? node,
        HashSet<JsonObject> positions,
        Dictionary<string, RegisteredFile> added,
        List<(JsonObject Node, RegisteredFile File)> files,
        List<JsonObject> others)
    {
        switch (node)
        {
            case JsonObject obj when positions.Contains(obj):
                // A file argument holds no further file arguments.
                if (JsonNodes.AsString(obj["id"]) is { } fileId && added.TryGetValue(fileId, out var file))
                {
                    files.Add((obj, file));
                }
                else if (IsFileInputShaped(obj))
                {
                    others.Add(obj);
                }

                break;
            case JsonObject obj when JsonNodes.AsString(obj["id"]) is { } misplacedId && added.ContainsKey(misplacedId):
                throw new InvalidOperationException(
                    $"File '{misplacedId}' is not at a supported '{McpFiles.SchemaKeyword}' position of the tool's input schema (a top-level property or its items).");
            case JsonObject obj:
                foreach (var member in obj)
                {
                    Collect(member.Value, positions, added, files, others);
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    Collect(item, positions, added, files, others);
                }

                break;
        }
    }

    /// <summary>
    /// Whether an object the caller built counts as a <see cref="FileInput"/>: it has a string <c>id</c>, a string
    /// <c>mimeType</c> and a non-negative integer <c>size</c>.
    /// </summary>
    private static bool IsFileInputShaped(JsonObject obj) =>
        obj["id"] is JsonValue id && id.TryGetValue(out string? _) &&
        obj["mimeType"] is JsonValue mimeType && mimeType.TryGetValue(out string? _) &&
        JsonNodes.TryGetInteger(obj["size"], out var size) && size >= 0;

    /// <summary>
    /// The decoded length of RFC 4648 base64 <paramref name="base64"/>, ignoring whitespace.
    /// </summary>
    /// <exception cref="InvalidOperationException">The text is not valid base64.</exception>
    private static long DecodedLength(string base64)
    {
        long characters = 0;
        var padding = 0;
        foreach (var c in base64)
        {
            if (c is ' ' or '\t' or '\r' or '\n')
            {
                continue;
            }

            if (c == '=')
            {
                padding++;
                continue;
            }

            if (padding > 0 || !(c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '+' or '/'))
            {
                throw new InvalidOperationException("Inline data in the arguments is not valid base64.");
            }

            characters++;
        }

        if (padding > 2 || (characters + padding) % 4 != 0 || (padding > 0 && characters % 4 == 0))
        {
            throw new InvalidOperationException("Inline data in the arguments is not valid base64.");
        }

        return characters * 3 / 4;
    }

    private static async ValueTask<byte[]> ReadInlineAsync(RegisteredFile file, CancellationToken cancellationToken)
    {
        try
        {
            var buffer = new byte[file.Input.Size];
            using var stream = await file.OpenCheckedAsync(cancellationToken).ConfigureAwait(false);
            await CryptoHelpers.ReadExactlyAsync(stream, buffer, cancellationToken).ConfigureAwait(false);
            return buffer;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new McpFileTransferException($"File '{file.Input.Id}' could not be read: {e.Message}", e);
        }
    }
}

/// <summary>The state of one logical tool call, kept across its MRTR rounds.</summary>
internal sealed class ToolCallState
{
    /// <summary>The prepared arguments, or <see langword="null"/> to send the caller's arguments unchanged.</summary>
    public JsonObject? Arguments { get; set; }

    /// <summary>The added files sent without data, which the upload request must list.</summary>
    public Dictionary<string, RegisteredFile> Pending { get; } = new(StringComparer.Ordinal);

    /// <summary>Ids of non-empty files the caller built without data: this client has no bytes for them.</summary>
    public List<string> Unfillable { get; } = [];

    public bool UploadRequestAnswered { get; set; }
}
