using System.Text.Json.Nodes;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// Redacts the extension's secrets from the JSON-RPC messages the SDK logs at <c>Trace</c> level, as the draft requires:
/// upload and download targets (their URLs, paths, headers and form fields) and inline file <c>data</c>.
/// </summary>
/// <remarks>
/// The core SDK already redacts <c>requestState</c>. The redactor is registered once per process, the first time a files
/// client or server is created, and stays registered. It replaces the extension's entry in every <c>_meta</c> object of
/// a message, wherever it is nested (for example in the tool result that a <c>tasks/get</c> response or a
/// <c>notifications/tasks/status</c> notification carries), and the <c>data</c> of <see cref="FileInput"/>-shaped values in
/// tool arguments.
/// </remarks>
internal static class FilesLogRedaction
{
    // Messages nest; a bound keeps a hostile message from recursing deeply. Values deeper than this are withheld.
    private const int MaxDepth = 64;

    private static readonly IDisposable s_registration = McpLogRedaction.AddRedactor(Redact);

    /// <summary>Makes sure the redactor is registered.</summary>
    public static void EnsureRegistered() => GC.KeepAlive(s_registration);

    internal static void Redact(JsonObject message)
    {
        if (message["params"] is JsonObject parameters)
        {
            RedactExtensionMeta(parameters, depth: 0);

            // Inline file data in tool arguments.
            if (parameters["arguments"] is JsonNode arguments)
            {
                RedactInlineData(arguments, depth: 0);
            }
        }

        if (message["result"] is JsonObject result)
        {
            RedactExtensionMeta(result, depth: 0);
        }
    }

    /// <summary>Replaces the extension's entry of every <c>_meta</c> object under <paramref name="node"/>.</summary>
    private static void RedactExtensionMeta(JsonNode node, int depth)
    {
        switch (node)
        {
            case JsonObject obj:
                if (obj["_meta"] is JsonObject meta && meta.ContainsKey(McpFiles.ExtensionId))
                {
                    meta[McpFiles.ExtensionId] = McpLogRedaction.RedactedValue;
                }

                foreach (var property in obj.ToArray())
                {
                    Descend(obj, property.Key, property.Value, depth, RedactExtensionMeta);
                }

                break;

            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    Descend(array, i, array[i], depth, RedactExtensionMeta);
                }

                break;
        }
    }

    /// <summary>
    /// Replaces the <c>data</c> of every <see cref="FileInput"/>-shaped object under <paramref name="node"/>: an object
    /// with a <c>data</c> member and a <c>mimeType</c> or <c>size</c> member, in any letter case, so that a malformed file
    /// argument the server will refuse is not logged with its bytes either.
    /// </summary>
    private static void RedactInlineData(JsonNode node, int depth)
    {
        switch (node)
        {
            case JsonObject obj:
                var dataKeys = obj.Select(p => p.Key).Where(k => string.Equals(k, "data", StringComparison.OrdinalIgnoreCase)).ToArray();
                if (dataKeys.Length > 0 && obj.Any(p =>
                        string.Equals(p.Key, "mimeType", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(p.Key, "size", StringComparison.OrdinalIgnoreCase)))
                {
                    foreach (var key in dataKeys)
                    {
                        obj[key] = McpLogRedaction.RedactedValue;
                    }
                }

                foreach (var property in obj.ToArray())
                {
                    Descend(obj, property.Key, property.Value, depth, RedactInlineData);
                }

                break;

            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    Descend(array, i, array[i], depth, RedactInlineData);
                }

                break;
        }
    }

    private static void Descend(JsonObject parent, string key, JsonNode? child, int depth, Action<JsonNode, int> visit)
    {
        if (child is JsonObject or JsonArray)
        {
            if (depth + 1 >= MaxDepth)
            {
                parent[key] = McpLogRedaction.RedactedValue; // too deep to inspect: withhold rather than log unchecked
            }
            else
            {
                visit(child, depth + 1);
            }
        }
    }

    private static void Descend(JsonArray parent, int index, JsonNode? child, int depth, Action<JsonNode, int> visit)
    {
        if (child is JsonObject or JsonArray)
        {
            if (depth + 1 >= MaxDepth)
            {
                parent[index] = McpLogRedaction.RedactedValue;
            }
            else
            {
                visit(child, depth + 1);
            }
        }
    }
}
