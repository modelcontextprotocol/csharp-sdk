using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ModelContextProtocol.Protocol;

/// <summary>Validates experimental SEP-2127 Server Cards and AI Catalogs.</summary>
[Experimental(Experimentals.SpecificationFeature_DiagnosticId, Message = Experimentals.ServerCard_Message, UrlFormat = Experimentals.ServerCard_Url)]
public static class McpServerCard
{
    /// <summary>The schema URI for Server Card documents.</summary>
    public const string SchemaUri = "https://static.modelcontextprotocol.io/schemas/v1/server-card.schema.json";

    /// <summary>The media type for hosted Server Card documents.</summary>
    public const string MediaType = "application/mcp-server-card+json";

    /// <summary>The media type for AI Catalog documents.</summary>
    public const string CatalogMediaType = "application/ai-catalog+json";

    /// <summary>The domain-wide AI Catalog discovery path.</summary>
    public const string CatalogPath = "/.well-known/ai-catalog.json";

    /// <summary>Validates the required members, names, lengths, and URLs of a Server Card.</summary>
    /// <exception cref="JsonException">The document is not a valid Server Card.</exception>
    public static void Validate(JsonElement card)
    {
        Check(GetString(card, "$schema") == SchemaUri, $"A Server Card must use the schema '{SchemaUri}'.");
        Check(Regex.IsMatch(GetString(card, "name", 3, 200), @"\A[a-zA-Z0-9.-]+/[a-zA-Z0-9._-]+\z"), "A Server Card name must have the form 'namespace/name'.");
        GetString(card, "version", 1, 255);
        GetString(card, "description", 1, 100);
        if (card.TryGetProperty("title", out _))
        {
            GetString(card, "title", 1, 100);
        }

        if (card.TryGetProperty("websiteUrl", out _))
        {
            CheckHttpUrl(GetString(card, "websiteUrl"));
        }

        if (card.TryGetProperty("repository", out var repository))
        {
            CheckHttpUrl(GetString(repository, "url"));
        }

        foreach (var icon in GetArray(card, "icons"))
        {
            CheckHttpUrl(GetString(icon, "src"));
        }

        foreach (var remote in GetArray(card, "remotes"))
        {
            Check(GetString(remote, "type") is "streamable-http" or "sse", "A Server Card remote must use Streamable HTTP or SSE.");
            var url = GetString(remote, "url");
            Check(Regex.IsMatch(url, @"\A(?:https?://\S+|\{[a-zA-Z_][a-zA-Z0-9_]*\}\S*)\z") && !Regex.IsMatch(url, @"\A[^/]*//[^/?#]*@"),
                "A Server Card remote must use an HTTP(S) URL or URL template without credentials.");
        }
    }

    /// <summary>Validates an AI Catalog envelope and its MCP Server Card entries.</summary>
    /// <exception cref="JsonException">The catalog or an MCP Server Card entry is invalid.</exception>
    public static void ValidateCatalog(JsonElement catalog)
    {
        Check(GetString(catalog, "specVersion") == "1.0", "An AI Catalog must have specVersion '1.0'.");
        foreach (var entry in GetArray(catalog, "entries", required: true))
        {
            GetString(entry, "identifier", 1);
            if (GetString(entry, "type", 1) != MediaType)
            {
                continue;
            }

            bool hasUrl = entry.TryGetProperty("url", out _);
            Check(hasUrl != entry.TryGetProperty("data", out var data), "A Server Card entry must have exactly one of 'url' and 'data'.");
            if (hasUrl)
            {
                CheckHttpUrl(GetString(entry, "url"));
            }
            else
            {
                Validate(data);
            }
        }
    }

    private static void CheckHttpUrl(string value) =>
        Check(Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.Host.Length > 0 && uri.UserInfo.Length == 0,
            $"'{value}' must be an absolute HTTP(S) URL without credentials.");

    private static JsonElement.ArrayEnumerator GetArray(JsonElement element, string name, bool required = false)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            Check(!required, $"'{name}' is required.");
            return default;
        }

        Check(value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.Object), $"'{name}' must be an array of objects.");
        return value.EnumerateArray();
    }

    private static string GetString(JsonElement element, string name, int minLength = 0, int maxLength = int.MaxValue)
    {
        JsonElement value = default;
        Check(element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.String, $"'{name}' must be a string.");
        var text = value.GetString()!;
        // JSON Schema counts code points, not UTF-16 code units.
        int length = text.Length - text.Count(char.IsLowSurrogate);
        Check(length >= minLength && length <= maxLength, $"'{name}' must be {minLength} to {maxLength} characters.");
        return text;
    }

    private static void Check([DoesNotReturnIf(false)] bool condition, string message)
    {
        if (!condition)
        {
            throw new JsonException(message);
        }
    }
}
