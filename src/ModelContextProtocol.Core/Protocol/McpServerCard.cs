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

    /// <summary>Validates a remote Server Card document.</summary>
    /// <exception cref="JsonException">The document is not a valid Server Card.</exception>
    public static void Validate(JsonElement card)
    {
        ValidatePropertyNames(card);
        ValidateCard(card);
    }

    /// <summary>Validates an AI Catalog envelope and its MCP Server Card entries.</summary>
    /// <exception cref="JsonException">The catalog or an MCP Server Card entry is invalid.</exception>
    public static void ValidateCatalog(JsonElement catalog)
    {
        ValidatePropertyNames(catalog);
        if (GetString(catalog, "specVersion") != "1.0")
        {
            throw new JsonException("An AI Catalog must have specVersion '1.0'.");
        }

        foreach (var entry in Require(catalog, "entries", JsonValueKind.Array).EnumerateArray())
        {
            if (string.IsNullOrWhiteSpace(GetString(entry, "identifier")))
            {
                throw new JsonException("An AI Catalog entry must have a nonempty identifier.");
            }

            var type = GetString(entry, "type");
            if (string.IsNullOrWhiteSpace(type))
            {
                throw new JsonException("An AI Catalog entry must have a nonempty type.");
            }

            if (type != MediaType)
            {
                continue;
            }

            bool hasUrl = entry.TryGetProperty("url", out var url);
            bool hasData = entry.TryGetProperty("data", out var data);
            if (hasUrl == hasData)
            {
                throw new JsonException("A Server Card entry must have exactly one of 'url' and 'data'.");
            }

            if (hasUrl && (url.ValueKind != JsonValueKind.String || !TryGetHttpUri(url.GetString(), out _)))
            {
                throw new JsonException("A hosted Server Card requires an absolute HTTP or HTTPS URL.");
            }

            if (hasData)
            {
                ValidateCard(data);
            }
        }
    }

    internal static bool TryGetHttpUri(string? value, [NotNullWhen(true)] out Uri? uri) =>
        Uri.TryCreate(value, UriKind.Absolute, out uri) &&
        uri.Scheme is "http" or "https" && uri.Host.Length > 0 && uri.UserInfo.Length == 0;

    private static void ValidateCard(JsonElement card)
    {
        if (GetString(card, "$schema") != SchemaUri)
        {
            throw new JsonException($"A Server Card must use the schema '{SchemaUri}'.");
        }

        var name = GetString(card, "name", minLength: 3, maxLength: 200);
        if (!Regex.IsMatch(name, @"\A[a-zA-Z0-9.-]+/[a-zA-Z0-9._-]+\z"))
        {
            throw new JsonException("A Server Card name must have the form 'namespace/name'.");
        }

        GetString(card, "version", maxLength: 255);
        GetString(card, "description", minLength: 1, maxLength: 100);
        if (card.TryGetProperty("title", out _))
        {
            GetString(card, "title", minLength: 1, maxLength: 100);
        }

        if (card.TryGetProperty("packages", out _))
        {
            throw new JsonException("Server Cards describe remote connectivity and cannot declare packages.");
        }

        if (card.TryGetProperty("websiteUrl", out _))
        {
            ValidateUri(card, "websiteUrl");
        }

        if (card.TryGetProperty("repository", out _))
        {
            var repository = Require(card, "repository", JsonValueKind.Object);
            ValidateUri(repository, "url");
            GetString(repository, "source");
            ValidateStrings(repository, "id", "subfolder");
        }

        ValidateItems(card, "icons", icon =>
        {
            ValidateUri(icon, "src");
            ValidateStrings(icon, "mimeType");
            ValidateStringArray(icon, "sizes");
            if (icon.TryGetProperty("theme", out _) && GetString(icon, "theme") is not ("light" or "dark"))
            {
                throw new JsonException("A Server Card icon theme must be 'light' or 'dark'.");
            }
        });

        if (card.TryGetProperty("_meta", out _))
        {
            Require(card, "_meta", JsonValueKind.Object);
        }

        // Server Cards exist to advertise remote connectivity, so at least one remote is required.
        if (Require(card, "remotes", JsonValueKind.Array).GetArrayLength() == 0)
        {
            throw new JsonException("A Server Card must declare at least one remote.");
        }

        ValidateItems(card, "remotes", remote =>
        {
            if (GetString(remote, "type") is not ("streamable-http" or "sse"))
            {
                throw new JsonException("A Server Card remote must use Streamable HTTP or SSE.");
            }

            var url = GetString(remote, "url");
            if (!Regex.IsMatch(url, @"\A(?:https?://\S+|\{[a-zA-Z_][a-zA-Z0-9_]*\}\S*)\z"))
            {
                throw new JsonException("A Server Card remote must use an HTTP URL or URL template.");
            }

            ValidateStringArray(remote, "supportedProtocolVersions");
            ValidateMap(remote, "extensionsInfo", _ => { });
            ValidateMap(remote, "variables", ValidateInput);
            ValidateItems(remote, "headers", header =>
            {
                GetString(header, "name");
                ValidateInput(header);
                ValidateMap(header, "variables", ValidateInput);
            });
        });
    }

    private static void ValidateInput(JsonElement input)
    {
        ValidateStrings(input, "description", "placeholder", "value", "default");
        ValidateStringArray(input, "choices");
        if (input.TryGetProperty("format", out _) && GetString(input, "format") is not ("boolean" or "filepath" or "number" or "string"))
        {
            throw new JsonException("Unrecognized Server Card input format.");
        }

        foreach (var name in new[] { "isRequired", "isSecret" })
        {
            if (input.TryGetProperty(name, out var value) && value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw new JsonException($"Server Card '{name}' must be a boolean.");
            }
        }
    }

    private static void ValidateItems(JsonElement element, string name, Action<JsonElement> validate)
    {
        if (element.TryGetProperty(name, out _))
        {
            foreach (var item in Require(element, name, JsonValueKind.Array).EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw new JsonException($"Server Card '{name}' entries must be objects.");
                }

                validate(item);
            }
        }
    }

    private static void ValidateMap(JsonElement element, string name, Action<JsonElement> validate)
    {
        if (element.TryGetProperty(name, out _))
        {
            foreach (var property in Require(element, name, JsonValueKind.Object).EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.Object)
                {
                    throw new JsonException($"Server Card '{name}' values must be objects.");
                }

                validate(property.Value);
            }
        }
    }

    private static void ValidateStrings(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out _))
            {
                GetString(element, name);
            }
        }
    }

    private static void ValidateStringArray(JsonElement element, string name)
    {
        if (element.TryGetProperty(name, out _) &&
            Require(element, name, JsonValueKind.Array).EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
        {
            throw new JsonException($"Server Card '{name}' entries must be strings.");
        }
    }

    private static void ValidateUri(JsonElement element, string name)
    {
        if (!Uri.TryCreate(GetString(element, name), UriKind.Absolute, out _))
        {
            throw new JsonException($"Server Card '{name}' must be an absolute URI.");
        }
    }

    private static void ValidatePropertyNames(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            HashSet<string> names = new(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                {
                    throw new JsonException($"Duplicate discovery document property '{property.Name}'.");
                }

                ValidatePropertyNames(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                ValidatePropertyNames(item);
            }
        }
    }

    private static string GetString(JsonElement element, string name, int minLength = 0, int maxLength = int.MaxValue)
    {
        var value = Require(element, name, JsonValueKind.String).GetString()!;
        // JSON Schema counts Unicode code points, not UTF-16 code units.
        int length = value.Length;
        if (length > maxLength)
        {
            for (int i = 1; i < value.Length; i++)
            {
                if (char.IsSurrogatePair(value[i - 1], value[i]))
                {
                    length--;
                }
            }
        }

        return length >= minLength && length <= maxLength
            ? value
            : throw new JsonException($"Discovery document '{name}' has an invalid length.");
    }

    private static JsonElement Require(JsonElement element, string name, JsonValueKind kind) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == kind
            ? value
            : throw new JsonException($"Discovery document requires '{name}' of type {kind}.");
}
