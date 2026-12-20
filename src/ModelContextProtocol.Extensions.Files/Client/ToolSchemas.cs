using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// The input schemas of the tools of each MCP client a <see cref="McpFilesClient"/> serves, so that files are filled only
/// at <c>x-mcp-file</c> positions.
/// </summary>
internal sealed class ToolSchemas
{
    // How many pages of tools/list are requested, at most, to find the schema of a tool not seen yet.
    private const int MaxListPages = 100;

    private readonly ConditionalWeakTable<McpClient, ClientTools> _clients = new();

    /// <summary>Records the tools of a <c>tools/list</c> response the filter has seen.</summary>
    public void RecordPage(McpClient client, JsonRpcRequest request, JsonRpcResponse response)
    {
        if (response.Result?["tools"] is JsonArray tools)
        {
            _clients.GetValue(client, _ => new ClientTools()).AddPage(
                JsonNodes.AsString(request.Params?["cursor"]), tools, JsonNodes.AsString(response.Result["nextCursor"]));
        }
    }

    /// <summary>
    /// Returns the input schema of a tool: from the listings the filter has seen, or else by listing the server's tools,
    /// page by page, until the tool is found. <see langword="null"/> when the server does not list it.
    /// </summary>
    /// <remarks>
    /// The listing goes through the client's request filters, the files filter included, which records every page it
    /// sees; only a <c>tools/call</c> starts a listing, so it cannot recurse. The low-level overload is used because the
    /// high-level one resets the client's own tool cache.
    /// </remarks>
    public async ValueTask<JsonObject?> GetInputSchemaAsync(McpClient client, string toolName, CancellationToken cancellationToken)
    {
        if (_clients.TryGetValue(client, out var tools) && tools.TryGet(toolName, out var cached))
        {
            return cached;
        }

        var parameters = new ListToolsRequestParams();
        for (var page = 0; page < MaxListPages; page++)
        {
            var result = await client.ListToolsAsync(parameters, cancellationToken).ConfigureAwait(false);
            foreach (var tool in result.Tools)
            {
                if (tool.Name == toolName)
                {
                    return JsonNode.Parse(tool.InputSchema.GetRawText()) as JsonObject;
                }
            }

            if (result.NextCursor is null)
            {
                break;
            }

            parameters = new ListToolsRequestParams { Cursor = result.NextCursor };
        }

        return null;
    }

    /// <summary>
    /// The input schemas of one MCP client's tools, from the <c>tools/list</c> pages the filter has seen. Readers see an
    /// immutable snapshot that is swapped atomically, never a cleared or half-filled one: each page updates the snapshot's
    /// entries, and a listing followed from the first page to the last replaces it, dropping tools the server no longer
    /// lists.
    /// </summary>
    private sealed class ClientTools
    {
        private readonly object _gate = new();
        private Dictionary<string, JsonObject> _tools = new(StringComparer.Ordinal);
        private Dictionary<string, JsonObject>? _listing;
        private string? _listingCursor;

        public bool TryGet(string name, [NotNullWhen(true)] out JsonObject? schema) =>
            Volatile.Read(ref _tools).TryGetValue(name, out schema);

        /// <summary>Records a page: <paramref name="cursor"/> is the request's cursor, <paramref name="nextCursor"/> the response's.</summary>
        public void AddPage(string? cursor, JsonArray tools, string? nextCursor)
        {
            var page = new List<(string Name, JsonObject? Schema)>();
            foreach (var node in tools)
            {
                if (node is JsonObject tool && JsonNodes.AsString(tool["name"]) is { } name)
                {
                    page.Add((name, tool["inputSchema"] is JsonObject schema ? (JsonObject)schema.DeepClone() : null));
                }
            }

            lock (_gate)
            {
                var updated = new Dictionary<string, JsonObject>(_tools, StringComparer.Ordinal);
                Apply(updated, page);

                // A first page starts a listing; a page whose cursor continues it adds to it. Only the latest listing is
                // followed; pages of others just update the entries.
                var listing = cursor is null ? new Dictionary<string, JsonObject>(StringComparer.Ordinal)
                    : cursor == _listingCursor ? _listing
                    : null;
                if (listing is not null)
                {
                    Apply(listing, page);
                    if (nextCursor is null)
                    {
                        updated = listing;
                        _listing = null;
                        _listingCursor = null;
                    }
                    else
                    {
                        _listing = listing;
                        _listingCursor = nextCursor;
                    }
                }

                Volatile.Write(ref _tools, updated);
            }
        }

        private static void Apply(Dictionary<string, JsonObject> tools, List<(string Name, JsonObject? Schema)> page)
        {
            foreach (var (name, schema) in page)
            {
                if (schema is not null)
                {
                    tools[name] = schema;
                }
                else
                {
                    _ = tools.Remove(name);
                }
            }
        }
    }
}
