using Microsoft.Extensions.AI;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Protocol;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace ModelContextProtocol;

/// <summary>Provides a collection of utility methods for working with JSON data in the context of MCP.</summary>
public static partial class McpJsonUtilities
{
    /// <summary>
    /// Gets the <see cref="JsonSerializerOptions"/> singleton used as the default in JSON serialization operations.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For Native AOT or applications disabling <see cref="JsonSerializer.IsReflectionEnabledByDefault"/>, this instance
    /// includes source generated contracts for all common exchange types contained in the ModelContextProtocol library.
    /// </para>
    /// <para>
    /// It additionally turns on the following settings:
    /// <list type="number">
    /// <item>Enables <see cref="JsonSerializerDefaults.Web"/> defaults.</item>
    /// <item>Enables <see cref="JsonNumberHandling.AllowReadingFromString"/> as the default number handling for number types.</item>
    /// </list>
    /// </para>
    /// <para>
    /// Property names are matched case-insensitively, as with <see cref="JsonSerializerDefaults.Web"/>, because these
    /// options are also used for user-defined data such as tool arguments and results. The SDK deserializes protocol
    /// messages with <see cref="ProtocolOptions"/> instead, so a protocol property such as <c>params.name</c> is only
    /// recognized with the casing defined by the MCP specification. Protocol types deserialized through these options
    /// keep case-insensitive matching.
    /// </para>
    /// </remarks>
    public static JsonSerializerOptions DefaultOptions { get; } = CreateDefaultOptions(propertyNameCaseInsensitive: true);

    /// <summary>
    /// Gets the <see cref="JsonSerializerOptions"/> singleton used to deserialize MCP and JSON-RPC protocol messages.
    /// </summary>
    /// <remarks>
    /// <para>
    /// These options are configured like <see cref="DefaultOptions"/>, except that property names are matched
    /// case-sensitively. Protocol property names are defined by the MCP and JSON-RPC specifications, so a property such
    /// as <c>params.Name</c> or <c>error.Code</c> is not bound to <c>name</c> or <c>code</c>.
    /// </para>
    /// <para>
    /// Use these options when deserializing protocol messages yourself. User-defined data, such as tool arguments,
    /// should continue to use <see cref="DefaultOptions"/> or caller-supplied options.
    /// </para>
    /// </remarks>
    public static JsonSerializerOptions ProtocolOptions { get; } = CreateDefaultOptions(propertyNameCaseInsensitive: false);

    /// <summary>
    /// Creates default options to use for MCP-related serialization.
    /// </summary>
    /// <param name="propertyNameCaseInsensitive">Whether property names are matched case-insensitively.</param>
    /// <returns>The configured options.</returns>
    [UnconditionalSuppressMessage("ReflectionAnalysis", "IL3050:RequiresDynamicCode", Justification = "Converter is guarded by IsReflectionEnabledByDefault check.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026:Members annotated with 'RequiresUnreferencedCodeAttribute' require dynamic access", Justification = "Converter is guarded by IsReflectionEnabledByDefault check.")]
    private static JsonSerializerOptions CreateDefaultOptions(bool propertyNameCaseInsensitive)
    {
        // Copy the configuration from the source generated context. The context matches protocol property names
        // case-sensitively; DefaultOptions is also used for user-defined types (for example tool parameters),
        // so it keeps the web default.
        JsonSerializerOptions options = new(JsonContext.Default.Options)
        {
            PropertyNameCaseInsensitive = propertyNameCaseInsensitive,
        };

        // Chain with all supported types from MEAI.
        options.TypeInfoResolverChain.Add(AIJsonUtilities.DefaultOptions.TypeInfoResolver!);

        // Add a converter for user-defined enums, if reflection is enabled by default.
        if (JsonSerializer.IsReflectionEnabledByDefault)
        {
            options.Converters.Add(new JsonStringEnumConverter());
        }

        options.MakeReadOnly();
        return options;
    }

    /// <summary>
    /// Writes a JSON string property, using segmented writes for large strings so
    /// <see cref="Utf8JsonWriter"/> bounds its escape scratch buffer.
    /// </summary>
    internal static void WriteStringSegmented(this Utf8JsonWriter writer, ReadOnlySpan<byte> utf8PropertyName, string? value)
    {
        if (value is null)
        {
            writer.WriteNull(utf8PropertyName);
            return;
        }

#if NET10_0_OR_GREATER || NETSTANDARD2_0
        const int SegmentThreshold = 64 * 1024;
        const int ChunkSize = 16 * 1024;

        if (value.Length > SegmentThreshold)
        {
            writer.WritePropertyName(utf8PropertyName);
            for (int i = 0; i < value.Length; i += ChunkSize)
            {
                int length = Math.Min(ChunkSize, value.Length - i);
                writer.WriteStringValueSegment(value.AsSpan(i, length), isFinalSegment: i + length == value.Length);
            }

            return;
        }
#endif

        writer.WriteString(utf8PropertyName, value);
    }

    /// <summary>
    /// Writes a UTF-8 JSON string property, using segmented writes for large payloads so
    /// <see cref="Utf8JsonWriter"/> bounds its escape scratch buffer.
    /// </summary>
    internal static void WriteStringSegmented(this Utf8JsonWriter writer, ReadOnlySpan<byte> utf8PropertyName, ReadOnlySpan<byte> utf8Value)
    {
#if NET10_0_OR_GREATER || NETSTANDARD2_0
        const int SegmentThreshold = 64 * 1024;
        const int ChunkSize = 16 * 1024;

        if (utf8Value.Length > SegmentThreshold)
        {
            writer.WritePropertyName(utf8PropertyName);
            for (int i = 0; i < utf8Value.Length; i += ChunkSize)
            {
                int length = Math.Min(ChunkSize, utf8Value.Length - i);
                writer.WriteStringValueSegment(utf8Value.Slice(i, length), isFinalSegment: i + length == utf8Value.Length);
            }

            return;
        }
#endif

        writer.WriteString(utf8PropertyName, utf8Value);
    }

    /// <summary>
    /// Gets the resolved <see cref="JsonTypeInfo{T}"/> for <typeparamref name="T"/> from the specified options.
    /// </summary>
    /// <typeparam name="T">The type whose serialization metadata should be resolved.</typeparam>
    /// <param name="options">The serializer options providing the type-info resolver chain.</param>
    /// <returns>The resolved <see cref="JsonTypeInfo{T}"/>.</returns>
    public static JsonTypeInfo<T> GetTypeInfo<T>(this JsonSerializerOptions options) =>
        (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));

    internal static JsonElement DefaultMcpToolSchema { get; } = ParseJsonElement("""{"type":"object"}"""u8);
    internal static object? AsObject(this JsonElement element) => element.ValueKind is JsonValueKind.Null ? null : element;

    internal static bool IsValidMcpToolSchema(JsonElement element)
    {
        if (element.ValueKind is not JsonValueKind.Object)
        {
            return false;
        }

        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (property.NameEquals("type"))
            {
                if (property.Value.ValueKind is not JsonValueKind.String ||
                    !property.Value.ValueEquals("object"))
                {
                    return false;
                }

                return true; // No need to check other properties
            }
        }

        return false; // No type keyword found.
    }

    // Per SEP-2106, a tool's outputSchema may be any valid JSON Schema document — not just
    // schemas with type:"object". Validation is therefore reduced to a structural check
    // matching JSON Schema 2020-12: a schema may be either a JSON object (the usual form
    // with keywords like "type", "properties", etc.) or a boolean (`true` matches anything,
    // `false` matches nothing). Stricter keyword-level validation is intentionally not
    // performed. Pre-2026-07-28 clients still receive the legacy wrapped wire shape — that
    // wiring lives in AIFunctionMcpServerTool.CreateStructuredResponse and McpServerImpl's
    // listToolsHandler.
    internal static bool IsValidToolOutputSchema(JsonElement element) =>
        element.ValueKind is JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False;

    // Keep in sync with CreateDefaultOptions above. Like ProtocolOptions, property names are matched
    // case-sensitively: these contracts deserialize protocol messages, whose property names are defined
    // by the MCP and JSON-RPC specifications, and must agree with the JSON-RPC envelope converter.
    [JsonSourceGenerationOptions(JsonSerializerDefaults.Web,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        PropertyNameCaseInsensitive = false)]

    // JSON-RPC
    [JsonSerializable(typeof(JsonRpcMessage))]
    [JsonSerializable(typeof(JsonRpcMessage[]))]
    [JsonSerializable(typeof(JsonRpcRequest))]
    [JsonSerializable(typeof(JsonRpcNotification))]
    [JsonSerializable(typeof(JsonRpcResponse))]
    [JsonSerializable(typeof(JsonRpcError))]
    [JsonSerializable(typeof(JsonRpcErrorDetail))]

    // MCP Notification Params
    [JsonSerializable(typeof(CancelledNotificationParams))]
    [JsonSerializable(typeof(InitializedNotificationParams))]
    [JsonSerializable(typeof(LoggingMessageNotificationParams))]
    [JsonSerializable(typeof(ElicitationCompleteNotificationParams))]
    [JsonSerializable(typeof(ProgressNotificationParams))]
    [JsonSerializable(typeof(PromptListChangedNotificationParams))]
    [JsonSerializable(typeof(ResourceListChangedNotificationParams))]
    [JsonSerializable(typeof(ResourceUpdatedNotificationParams))]
    [JsonSerializable(typeof(RootsListChangedNotificationParams))]
    [JsonSerializable(typeof(ToolListChangedNotificationParams))]

    // MCP Request Params / Results
    [JsonSerializable(typeof(CallToolRequestParams))]
    [JsonSerializable(typeof(CallToolResult))]
    [JsonSerializable(typeof(CompleteRequestParams))]
    [JsonSerializable(typeof(CompleteResult))]
    [JsonSerializable(typeof(CreateMessageRequestParams))]
    [JsonSerializable(typeof(CreateMessageResult))]
    [JsonSerializable(typeof(DiscoverRequestParams))]
    [JsonSerializable(typeof(DiscoverResult))]
    [JsonSerializable(typeof(ElicitRequestParams))]
    [JsonSerializable(typeof(ElicitResult))]
    [JsonSerializable(typeof(MissingRequiredClientCapabilityErrorData))]
    [JsonSerializable(typeof(SubscriptionsListenRequestParams))]
    [JsonSerializable(typeof(SubscriptionsAcknowledgedNotificationParams))]
    [JsonSerializable(typeof(UnsupportedProtocolVersionErrorData))]
    [JsonSerializable(typeof(UrlElicitationRequiredErrorData))]
    [JsonSerializable(typeof(EmptyResult))]
    [JsonSerializable(typeof(GetPromptRequestParams))]
    [JsonSerializable(typeof(GetPromptResult))]
    [JsonSerializable(typeof(InitializeRequestParams))]
    [JsonSerializable(typeof(InitializeResult))]
    [JsonSerializable(typeof(ListPromptsRequestParams))]
    [JsonSerializable(typeof(ListPromptsResult))]
    [JsonSerializable(typeof(ListResourcesRequestParams))]
    [JsonSerializable(typeof(ListResourcesResult))]
    [JsonSerializable(typeof(ListResourceTemplatesRequestParams))]
    [JsonSerializable(typeof(ListResourceTemplatesResult))]
    [JsonSerializable(typeof(ListRootsRequestParams))]
    [JsonSerializable(typeof(ListRootsResult))]
    [JsonSerializable(typeof(ListToolsRequestParams))]
    [JsonSerializable(typeof(ListToolsResult))]
    [JsonSerializable(typeof(PingRequestParams))]
    [JsonSerializable(typeof(PingResult))]
    [JsonSerializable(typeof(ReadResourceRequestParams))]
    [JsonSerializable(typeof(ReadResourceResult))]
    [JsonSerializable(typeof(CacheScope))]
    [JsonSerializable(typeof(SetLevelRequestParams))]
    [JsonSerializable(typeof(SubscribeRequestParams))]
    [JsonSerializable(typeof(UnsubscribeRequestParams))]

    // MCP MRTR (Multi Round-Trip Requests)
    [JsonSerializable(typeof(InputRequiredResult))]
    [JsonSerializable(typeof(InputRequest))]
    [JsonSerializable(typeof(InputResponse))]
    [JsonSerializable(typeof(IDictionary<string, InputRequest>))]
    [JsonSerializable(typeof(IDictionary<string, InputResponse>))]

    // MCP Content
    [JsonSerializable(typeof(ContentBlock))]
    [JsonSerializable(typeof(TextContentBlock))]
    [JsonSerializable(typeof(ImageContentBlock))]
    [JsonSerializable(typeof(AudioContentBlock))]
    [JsonSerializable(typeof(EmbeddedResourceBlock))]
    [JsonSerializable(typeof(ResourceLinkBlock))]
    [JsonSerializable(typeof(ContentBlock[]))]
    [JsonSerializable(typeof(IEnumerable<ContentBlock>))]
    [JsonSerializable(typeof(PromptMessage))]
    [JsonSerializable(typeof(IEnumerable<PromptMessage>))]
    [JsonSerializable(typeof(PromptReference))]
    [JsonSerializable(typeof(ResourceTemplateReference))]
    [JsonSerializable(typeof(BlobResourceContents))]
    [JsonSerializable(typeof(TextResourceContents))]

    // Other MCP Types
    [JsonSerializable(typeof(IDictionary<string, object>))]
    [JsonSerializable(typeof(IReadOnlyDictionary<string, object>))]
    [JsonSerializable(typeof(ProgressToken))]
    [JsonSerializable(typeof(JsonElement))]
    [JsonSerializable(typeof(Implementation))]
    [JsonSerializable(typeof(ClientCapabilities))]
    [JsonSerializable(typeof(ServerCapabilities))]
    [JsonSerializable(typeof(LoggingLevel))]

    [JsonSerializable(typeof(ProtectedResourceMetadata))]
    [JsonSerializable(typeof(AuthorizationServerMetadata))]
    [JsonSerializable(typeof(TokenResponse))]
    [JsonSerializable(typeof(DynamicClientRegistrationRequest))]
    [JsonSerializable(typeof(DynamicClientRegistrationResponse))]

    // For Enterprise Managed Authorization flow as specified at
    // https://github.com/modelcontextprotocol/ext-auth/blob/main/specification/draft/enterprise-managed-authorization.mdx
    [JsonSerializable(typeof(JagTokenExchangeResponse))]
    [JsonSerializable(typeof(JwtBearerAccessTokenResponse))]
    [JsonSerializable(typeof(OAuthErrorResponse))]

    // Primitive types for use in consuming AIFunctions
    [JsonSerializable(typeof(string))]
    [JsonSerializable(typeof(byte))]
    [JsonSerializable(typeof(byte?))]
    [JsonSerializable(typeof(sbyte))]
    [JsonSerializable(typeof(sbyte?))]
    [JsonSerializable(typeof(ushort))]
    [JsonSerializable(typeof(ushort?))]
    [JsonSerializable(typeof(short))]
    [JsonSerializable(typeof(short?))]
    [JsonSerializable(typeof(uint))]
    [JsonSerializable(typeof(uint?))]
    [JsonSerializable(typeof(int))]
    [JsonSerializable(typeof(int?))]
    [JsonSerializable(typeof(ulong))]
    [JsonSerializable(typeof(ulong?))]
    [JsonSerializable(typeof(long))]
    [JsonSerializable(typeof(long?))]
    [JsonSerializable(typeof(nuint))]
    [JsonSerializable(typeof(nuint?))]
    [JsonSerializable(typeof(nint))]
    [JsonSerializable(typeof(nint?))]
    [JsonSerializable(typeof(bool))]
    [JsonSerializable(typeof(bool?))]
    [JsonSerializable(typeof(char))]
    [JsonSerializable(typeof(char?))]
    [JsonSerializable(typeof(float))]
    [JsonSerializable(typeof(float?))]
    [JsonSerializable(typeof(double))]
    [JsonSerializable(typeof(double?))]
    [JsonSerializable(typeof(decimal))]
    [JsonSerializable(typeof(decimal?))]
    [JsonSerializable(typeof(Guid))]
    [JsonSerializable(typeof(Guid?))]
    [JsonSerializable(typeof(Uri))]
    [JsonSerializable(typeof(Version))]
    [JsonSerializable(typeof(TimeSpan))]
    [JsonSerializable(typeof(TimeSpan?))]
    [JsonSerializable(typeof(DateTime))]
    [JsonSerializable(typeof(DateTime?))]
    [JsonSerializable(typeof(DateTimeOffset))]
    [JsonSerializable(typeof(DateTimeOffset?))]
#if NET
    [JsonSerializable(typeof(DateOnly))]
    [JsonSerializable(typeof(DateOnly?))]
    [JsonSerializable(typeof(TimeOnly))]
    [JsonSerializable(typeof(TimeOnly?))]
    [JsonSerializable(typeof(Half))]
    [JsonSerializable(typeof(Half?))]
    [JsonSerializable(typeof(Int128))]
    [JsonSerializable(typeof(Int128?))]
    [JsonSerializable(typeof(UInt128))]
    [JsonSerializable(typeof(UInt128?))]
#endif

    [ExcludeFromCodeCoverage]
    internal sealed partial class JsonContext : JsonSerializerContext;

    private static JsonElement ParseJsonElement(ReadOnlySpan<byte> utf8Json)
    {
        Utf8JsonReader reader = new(utf8Json);
        return JsonElement.ParseValue(ref reader);
    }
}
