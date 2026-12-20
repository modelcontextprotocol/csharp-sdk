using System.Security.Claims;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>What the server filters read from a request: the client's settings, the transport, and the principal.</summary>
internal static class FilesRequestContext
{
    /// <summary>The request's settings for the extension, from its <c>_meta</c> or the session; null if not declared.</summary>
    public static JsonObject? ClientSettings(JsonRpcRequest request, McpServer server)
    {
        if (request.Params?["_meta"]?[MetaKeys.ClientCapabilities]?["extensions"]?[McpFiles.ExtensionId] is JsonObject fromMeta)
        {
            return McpFiles.GetSettings(new Dictionary<string, object> { [McpFiles.ExtensionId] = fromMeta });
        }

        return McpFiles.GetSettings(request.Context?.ClientCapabilities?.Extensions ?? server.ClientCapabilities?.Extensions);
    }

    /// <summary>Whether the client declared the setting <paramref name="name"/> (<c>upload</c> or <c>download</c>) of the extension.</summary>
    public static bool HasClientSetting(JsonRpcRequest request, McpServer server, string name) =>
        ClientSettings(request, server)?[name] is JsonObject;

    /// <summary>The error for a call that needs the setting <paramref name="name"/> of the extension, which the client did not declare.</summary>
    public static MissingRequiredClientCapabilityException MissingClientSetting(string name, string message) =>
        new(new ClientCapabilities { Extensions = new Dictionary<string, object> { [McpFiles.ExtensionId] = new JsonObject { [name] = new JsonObject() } } }, message);

    /// <summary>
    /// Whether the request arrived over Streamable HTTP, the only transport with an MCP address under which a
    /// <c>path</c> target resolves and whose origin a <c>credentials: "include"</c> target can share. Every other
    /// transport, including stdio, streams, the legacy SSE transport and custom transports, counts as having none.
    /// </summary>
    public static bool HasMcpAddress(JsonRpcRequest request) =>
        request.Context?.RelatedTransport?.GetType() is { FullName: "ModelContextProtocol.Server.StreamableHttpPostTransport" } type &&
        type.Assembly == typeof(StreamableHttpServerTransport).Assembly;

    /// <summary>
    /// A stable identifier of the authenticated principal, and whether the request is authenticated at all. The
    /// identifier is <see langword="null"/> for an anonymous request, and for an authenticated one without a usable claim.
    /// </summary>
    /// <remarks>
    /// The name identifier claim, then <c>sub</c>, then <c>oid</c>, prefixed with the authentication type and the claim's
    /// issuer. Hosts whose authentication has none of them (API keys, for example) add a name identifier claim, for
    /// example with an <c>IClaimsTransformation</c>.
    /// </remarks>
    public static (string? Id, bool Authenticated) PrincipalId(MessageContext request)
    {
        var user = request.User;
        if (user?.Identity?.IsAuthenticated is not true)
        {
            return (null, false);
        }

        // Not the name claim: it is often a display name that two users can share, and the binding must tell them apart.
        var subject = user.FindFirst(ClaimTypes.NameIdentifier) ?? user.FindFirst("sub") ?? user.FindFirst("oid") ??
            user.FindFirst("http://schemas.microsoft.com/identity/claims/objectidentifier");
        return (subject is null ? null : $"{user.Identity.AuthenticationType}|{subject.Issuer}|{subject.Value}", true);
    }

    /// <summary>A tool result that reports <paramref name="message"/> as an error.</summary>
    public static CallToolResult Error(string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = message }],
    };
}
