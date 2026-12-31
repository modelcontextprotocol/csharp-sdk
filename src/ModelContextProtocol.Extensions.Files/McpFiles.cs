using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// Constants and helpers for the draft MCP Files extension (<c>io.modelcontextprotocol/files</c>).
/// </summary>
/// <remarks>
/// The extension adds no methods, result types, or error codes. A tool marks a file argument with the
/// <see cref="SchemaKeyword"/> JSON Schema keyword, and the client fills it with a <see cref="FileInput"/>.
/// Small files travel inline as base64; larger files travel out of band: the server answers with an
/// <c>input_required</c> result whose <c>_meta</c> lists upload targets, the client sends the bytes over HTTP,
/// and the core multi round-trip retry runs the tool. See the
/// <see href="https://github.com/modelcontextprotocol/experimental-ext-file-uploads/blob/de5d3fb0e82cbc6ed3c5f2644704f6d81897106b/specification/draft/file-uploads.md">draft specification</see>.
/// </remarks>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public static class McpFiles
{
    /// <summary>The extension identifier.</summary>
    public const string ExtensionId = "io.modelcontextprotocol/files";

    /// <summary>The JSON Schema keyword that marks a tool argument as a file.</summary>
    public const string SchemaKeyword = "x-mcp-file";

    /// <summary>The only digest algorithm the extension defines.</summary>
    public const string Sha256 = "sha-256";

    /// <summary>
    /// Gets serializer options for tools that take file parameters: <see cref="McpJsonUtilities.DefaultOptions"/>
    /// plus source-generated metadata for the file types.
    /// </summary>
    /// <remarks>
    /// Pass them when registering such tools if reflection-based serialization is disabled (for example with Native AOT):
    /// <c>.WithTools&lt;MyTools&gt;(serializerOptions: McpFiles.SerializerOptions)</c>.
    /// </remarks>
    public static JsonSerializerOptions SerializerOptions { get; } = CreateSerializerOptions();

    private static JsonSerializerOptions CreateSerializerOptions()
    {
        var options = new JsonSerializerOptions(McpJsonUtilities.DefaultOptions);
        options.TypeInfoResolverChain.Insert(0, McpFilesJsonContext.Default);
        options.MakeReadOnly();
        return options;
    }

    /// <summary>Gets the extension's settings from capabilities, or <see langword="null"/> if the peer did not declare it.</summary>
    /// <param name="extensions">The <c>extensions</c> member of client or server capabilities.</param>
    /// <returns>The settings object, or <see langword="null"/>.</returns>
    /// <remarks>
    /// A value that is not a JSON object counts as not declared.
    /// Settings with a <c>revision</c> count as not declared: this implementation knows only the initial revision, which
    /// has no <c>revision</c>, and the draft says a peer should not enable the extension for a revision it does not know.
    /// </remarks>
    public static JsonObject? GetSettings(IDictionary<string, object>? extensions)
    {
        if (extensions is null || !extensions.TryGetValue(ExtensionId, out var value))
        {
            return null;
        }

        var settings = value switch
        {
            // Only an object declares the extension; true, a string or a JSON null does not.
            JsonObject obj => obj,
            JsonNode => null,
            JsonElement { ValueKind: JsonValueKind.Object } element => JsonNode.Parse(element.GetRawText()) as JsonObject,
            JsonElement => null,
            null or string or ValueType => null,
            _ => JsonSerializer.SerializeToNode(value, McpJsonUtilities.DefaultOptions.GetTypeInfo(value.GetType())) as JsonObject,
        };

        return settings?["revision"] is null ? settings : null;
    }

    /// <summary>Gets the extension's settings from server capabilities.</summary>
    /// <param name="capabilities">The server capabilities.</param>
    /// <returns>The settings object, or <see langword="null"/> if the server does not advertise the extension.</returns>
    public static JsonObject? GetSettings(ServerCapabilities? capabilities) => GetSettings(capabilities?.Extensions);

    /// <summary>Encodes bytes as base64url without padding, the encoding of <see cref="FileDigest.Value"/>.</summary>
    /// <param name="bytes">The bytes to encode.</param>
    /// <returns>The encoded text.</returns>
    public static string Base64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
