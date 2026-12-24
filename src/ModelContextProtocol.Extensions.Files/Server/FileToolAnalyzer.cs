using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>A file argument: a top-level property of the tool's input schema.</summary>
/// <param name="Name">The name of the property.</param>
/// <param name="IsArray">Whether the property holds an array of files.</param>
/// <param name="Accept">The accepted media types and extensions; empty to accept any.</param>
/// <param name="MaxSize">The effective size limit of each file; 0 for none.</param>
/// <param name="RequireDigest">Whether each file must carry a digest.</param>
/// <param name="TrustDeclaredType">Whether a declared type the server cannot check is accepted (see <see cref="McpFileAttribute.TrustDeclaredType"/>).</param>
internal sealed record FileParameter(
    string Name, bool IsArray, string[] Accept, long MaxSize, bool RequireDigest, bool TrustDeclaredType = false)
{
    /// <summary>Gets a value indicating whether the tool restricts the type: an empty list or <c>*/*</c> accepts any file.</summary>
    public bool RestrictsType { get; } = Accept.Length > 0 && !Accept.Contains("*/*");
}

/// <summary>What the filters need to know about a tool.</summary>
/// <param name="Parameters">The file arguments.</param>
/// <param name="Unsupported">The schema carries <c>x-mcp-file</c> where this server cannot find it.</param>
/// <param name="TakesToolFiles">The tool's method takes an <see cref="McpToolFiles"/>, for example to offer downloads without file arguments.</param>
/// <param name="MarkedSchema">The input schema to give each instance of the tool, or <see langword="null"/> to keep its own.</param>
/// <param name="RequiresDownload">The tool carries <see cref="McpRequiresDownloadAttribute"/>.</param>
/// <param name="UnsupportedReason">Why the tool's files cannot be checked, when <paramref name="Unsupported"/>.</param>
internal sealed record ToolAnalysis(
    FileParameter[] Parameters, bool Unsupported, bool TakesToolFiles, JsonElement? MarkedSchema = null, bool RequiresDownload = false, string? UnsupportedReason = null);

/// <summary>Finds the file arguments of tools and marks their input schemas with <c>x-mcp-file</c>.</summary>
internal sealed class FileToolAnalyzer(long serverMaxSize, bool trustDeclaredTypes = false)
{
    /// <summary>Serializes the first assignment of each instance's marked schema.</summary>
    private readonly object _markLock = new();

    // The analysis of each tool is cached per instance, and per definition (name and schema as first seen) for tools
    // whose instances are recreated, for example when the SDK builds McpServerOptions for every stateless HTTP request.
    // Keying by definition, not by name alone, keeps two tools that share a name apart.
    private readonly ConditionalWeakTable<McpServerTool, ToolAnalysis> _byInstance = new();
    private readonly ConcurrentDictionary<string, ToolAnalysis> _byDefinition = new(StringComparer.Ordinal);

    /// <summary>Marks the file arguments of every tool, and returns the names of the tools that have any.</summary>
    public HashSet<string> MarkTools(McpServerPrimitiveCollection<McpServerTool>? tools)
    {
        var fileTools = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in tools ?? [])
        {
            if (Analyze(tool) is { Parameters.Length: > 0 } or { Unsupported: true })
            {
                fileTools.Add(tool.ProtocolTool.Name);
            }
        }

        return fileTools;
    }

    /// <summary>
    /// Analyzes the tool once, and marks the schema of each instance with the file arguments it found.
    /// </summary>
    /// <remarks>
    /// The server marks every tool of its collection eagerly, before it serves requests and when the collection
    /// changes, so that the schema is written before any <c>tools/list</c> reads it. The write happens once per
    /// instance, under a lock, and a racing thread waits for it rather than writing again.
    /// </remarks>
    public ToolAnalysis Analyze(McpServerTool tool)
    {
        if (_byInstance.TryGetValue(tool, out var known))
        {
            return known;
        }

        lock (_markLock)
        {
            if (_byInstance.TryGetValue(tool, out known))
            {
                return known;
            }

            var analysis = _byDefinition.GetOrAdd(tool.ProtocolTool.Name + "\0" + tool.ProtocolTool.InputSchema.GetRawText(), _ => Compute(tool));
            if (analysis.MarkedSchema is { } schema)
            {
                tool.ProtocolTool.InputSchema = schema;
            }

            _byInstance.Add(tool, analysis);
            return analysis;
        }
    }

    private ToolAnalysis Compute(McpServerTool tool)
    {
        var inputSchema = tool.ProtocolTool.InputSchema;

        // The method is the first metadata item of a tool built from one; with explicit metadata it may be elsewhere, or
        // missing, in which case the schema scan below still finds an unmarked FileInput. (An IMcpFile parameter of such a
        // tool has no FileInput-shaped schema to find: it binds to nothing, so every call fails when its arguments are bound.)
        var method = tool.Metadata.OfType<MethodInfo>().FirstOrDefault();
        var takesToolFiles = method?.GetParameters().Any(p => p.ParameterType == typeof(McpToolFiles)) is true;
        var requiresDownload = tool.Metadata.OfType<McpRequiresDownloadAttribute>().Any();
        if (method?.GetParameters().Select(p => ToFileParameter(p, serverMaxSize, trustDeclaredTypes)).OfType<FileParameter>().ToArray() is { Length: > 0 } declared)
        {
            var marked = MarkFileArguments(inputSchema, declared);
            return CountUnmarkedFileInputs(marked) > 0
                ? Unchecked(takesToolFiles, requiresDownload, marked)
                : new(declared, Unsupported: false, takesToolFiles, marked, requiresDownload);
        }

        if (CountUnmarkedFileInputs(inputSchema) > 0)
        {
            return Unchecked(takesToolFiles, requiresDownload, null);
        }

        var fromSchema = FromSchema(inputSchema, serverMaxSize, trustDeclaredTypes, out var unsupported);
        return new(fromSchema, unsupported, takesToolFiles, unsupported ? null : NormalizeFileSchemas(inputSchema, fromSchema), requiresDownload,
            unsupported ? "places x-mcp-file where this server cannot find it" : null);
    }

    /// <summary>A tool that takes a <see cref="FileInput"/> the server cannot find: its calls fail without running it.</summary>
    private static ToolAnalysis Unchecked(bool takesToolFiles, bool requiresDownload, JsonElement? marked) =>
        new([], Unsupported: true, takesToolFiles, marked, requiresDownload,
            "takes a file that is not a top-level argument (for example, one nested in another object), or was created without its MethodInfo in its metadata, so this server cannot check it");

    /// <summary>
    /// Counts objects shaped like the schema of <see cref="FileInput"/> (properties among the six <c>FileInput</c>
    /// members, including <c>id</c>, <c>mimeType</c>, <c>size</c> and <c>data</c>) that lack <c>x-mcp-file</c>: a
    /// <see cref="FileInput"/> the server would not check, whose inline data the tool could read unchecked.
    /// </summary>
    private static int CountUnmarkedFileInputs(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => (IsUnmarkedFileInput(element) ? 1 : 0) + element.EnumerateObject().Sum(p => CountUnmarkedFileInputs(p.Value)),
        JsonValueKind.Array => element.EnumerateArray().Sum(CountUnmarkedFileInputs),
        _ => 0,
    };

    private static bool IsUnmarkedFileInput(JsonElement schema)
    {
        if (schema.TryGetProperty(McpFiles.SchemaKeyword, out _) ||
            !schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var names = properties.EnumerateObject().Select(p => p.Name).ToList();
        return names.All(s_fileInputMembers.Contains) && new[] { "id", "mimeType", "size", "data" }.All(names.Contains);
    }

    private static readonly HashSet<string> s_fileInputMembers = ["id", "name", "mimeType", "size", "digest", "data"];

    /// <summary>The parameter types of a file argument: the wire type, and the one that can open its bytes.</summary>
    private static bool IsFileType(Type type) => type == typeof(FileInput) || type == typeof(IMcpFile);

    /// <summary>An array of file types, or a generic collection the binder fills from a JSON array, such as a list.</summary>
    private static bool IsFileCollection(Type type)
    {
        if (type.IsArray)
        {
            return IsFileType(type.GetElementType()!);
        }

        // No MakeGenericType: it is not safe under Native AOT.
        return type.IsGenericType && type.GetGenericArguments() is [var item] &&
            (item == typeof(FileInput) ? typeof(IEnumerable<FileInput>) : item == typeof(IMcpFile) ? typeof(IEnumerable<IMcpFile>) : null)?.IsAssignableFrom(type) is true;
    }

    private static FileParameter? ToFileParameter(ParameterInfo parameter, long serverMaxSize, bool trustDeclaredTypes)
    {
        var type = parameter.ParameterType;
        var isArray = IsFileCollection(type);
        if (!IsFileType(type) && !isArray)
        {
            return null;
        }

        var attribute = parameter.GetCustomAttribute<McpFileAttribute>();
        return new FileParameter(
            parameter.Name!, isArray, attribute?.Accept ?? [], EffectiveMaxSize(attribute?.MaxSize ?? 0, serverMaxSize), attribute?.RequireDigest ?? false,
            TrustDeclaredType: trustDeclaredTypes || attribute?.TrustDeclaredType is true);
    }

    /// <summary>
    /// File arguments of a tool whose schema already carries the keyword, for tools not built from a method: on a
    /// top-level property or its <c>items</c>. <paramref name="unsupported"/> reports a keyword anywhere else, such as in
    /// a union branch, a nested object or behind <c>$ref</c>: the filter cannot check those files.
    /// </summary>
    private static FileParameter[] FromSchema(JsonElement schema, long serverMaxSize, bool trustDeclaredTypes, out bool unsupported)
    {
        var total = CountKeywords(schema);
        unsupported = false;
        if (total == 0)
        {
            return [];
        }

        var parameters = new List<FileParameter>();
        if (schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in properties.EnumerateObject())
            {
                // The keyword on the property is a file; on its items, an array of files.
                JsonElement fileSchema;
                bool isArray;
                if (HasDescriptor(property.Value))
                {
                    (fileSchema, isArray) = (property.Value, false);
                }
                else if (property.Value.ValueKind == JsonValueKind.Object && property.Value.TryGetProperty("items", out var items) && HasDescriptor(items))
                {
                    (fileSchema, isArray) = (items, true);
                }
                else
                {
                    continue;
                }

                var descriptor = fileSchema.GetProperty(McpFiles.SchemaKeyword);
                string[] accept = descriptor.TryGetProperty("accept", out var acceptValue) && acceptValue.ValueKind == JsonValueKind.Array
                    ? [.. acceptValue.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString()!)]
                    : [];
                var requireDigest = fileSchema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array &&
                    required.EnumerateArray().Any(r => r.ValueKind == JsonValueKind.String && r.GetString() == "digest");
                parameters.Add(new FileParameter(
                    property.Name, isArray, accept, EffectiveMaxSize(DeclaredMaxSize(descriptor), serverMaxSize), requireDigest, trustDeclaredTypes));
            }
        }

        unsupported = parameters.Count != total;
        return unsupported ? [] : [.. parameters];
    }

    private static bool HasDescriptor(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty(McpFiles.SchemaKeyword, out var descriptor) && descriptor.ValueKind == JsonValueKind.Object;

    private static int CountKeywords(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().Sum(p => (p.Name == McpFiles.SchemaKeyword ? 1 : 0) + CountKeywords(p.Value)),
        JsonValueKind.Array => element.EnumerateArray().Sum(CountKeywords),
        _ => 0,
    };

    private static long DeclaredMaxSize(JsonElement descriptor) =>
        descriptor.TryGetProperty("maxSize", out var maxValue) && maxValue.ValueKind == JsonValueKind.Number && maxValue.TryGetInt64(out var max) && max > 0 ? max : 0;

    /// <summary>
    /// Makes each file schema of a tool whose schema already carried the keyword require the <c>FileInput</c> shape, as
    /// the draft requires of servers: <c>type</c> <c>object</c>, the <c>FileInput</c> members it does not define, and
    /// <c>id</c>, <c>mimeType</c> and <c>size</c> in <c>required</c>. Also sets <c>maxSize</c> to the effective
    /// limit, which the server option can lower. Returns <see langword="null"/> if every schema already does so.
    /// </summary>
    private static JsonElement? NormalizeFileSchemas(JsonElement inputSchema, FileParameter[] parameters)
    {
        if (parameters.Length == 0)
        {
            return null;
        }

        var schema = JsonNode.Parse(inputSchema.GetRawText())!.AsObject();
        var changed = false;
        foreach (var parameter in parameters)
        {
            var property = schema["properties"]![parameter.Name]!;
            var fileSchema = (parameter.IsArray ? property["items"]! : property).AsObject();
            if (fileSchema["type"] is not JsonValue type || !type.TryGetValue(out string? typeName) || typeName != "object")
            {
                fileSchema["type"] = "object";
                changed = true;
            }

            if (fileSchema["properties"] is not JsonObject properties)
            {
                fileSchema["properties"] = properties = [];
                changed = true;
            }

            foreach (var member in s_fileSchema["properties"]!.AsObject())
            {
                if (!properties.ContainsKey(member.Key))
                {
                    properties[member.Key] = member.Value!.DeepClone();
                    changed = true;
                }
            }

            if (fileSchema["required"] is not JsonArray required)
            {
                fileSchema["required"] = required = [];
                changed = true;
            }

            foreach (var name in new[] { "id", "mimeType", "size" })
            {
                if (!required.Any(r => r is JsonValue v && v.TryGetValue(out string? s) && s == name))
                {
                    required.Add((JsonNode)name);
                    changed = true;
                }
            }

            var descriptor = fileSchema[McpFiles.SchemaKeyword]!;
            if (parameter.MaxSize > 0 &&
                (descriptor["maxSize"] is not JsonValue current || !current.TryGetValue(out long declared) || declared != parameter.MaxSize))
            {
                descriptor["maxSize"] = parameter.MaxSize;
                changed = true;
            }
        }

        return changed ? JsonSerializer.SerializeToElement(schema, McpFilesJsonContext.Default.JsonObject) : null;
    }

    private static long EffectiveMaxSize(long toolMaxSize, long serverMaxSize) =>
        toolMaxSize > 0 && (serverMaxSize == 0 || toolMaxSize < serverMaxSize) ? toolMaxSize : serverMaxSize;

    private static JsonElement MarkFileArguments(JsonElement inputSchema, FileParameter[] parameters)
    {
        var schema = JsonNode.Parse(inputSchema.GetRawText())!.AsObject();
        var properties = schema["properties"] as JsonObject ?? [];
        foreach (var parameter in parameters)
        {
            // The generated schema of an IMcpFile, which has a converter, may not be an object; it is replaced either way.
            var description = (properties[parameter.Name] as JsonObject)?["description"]?.DeepClone();
            var fileSchema = FileSchema(parameter);
            JsonObject property = parameter.IsArray ? new() { ["type"] = "array", ["items"] = fileSchema } : fileSchema;
            if (description is not null)
            {
                property["description"] = description;
            }

            properties[parameter.Name] = property;
        }

        schema["properties"] = properties;
        return JsonSerializer.SerializeToElement(schema, McpFilesJsonContext.Default.JsonObject);
    }

    /// <summary>The schema of a <see cref="FileInput"/>, with an empty descriptor, for <see cref="FileSchema"/> to complete.</summary>
    private static readonly JsonObject s_fileSchema = JsonNode.Parse($$"""
        {
          "type": "object",
          "{{McpFiles.SchemaKeyword}}": {},
          "properties": {
            "id": { "type": "string", "minLength": 1, "maxLength": 128 },
            "name": { "type": "string" },
            "mimeType": { "type": "string" },
            "size": { "type": "integer", "minimum": 0 },
            "digest": {
              "type": "object",
              "properties": {
                "algorithm": { "const": "{{McpFiles.Sha256}}" },
                "value": { "type": "string" }
              },
              "required": ["algorithm", "value"]
            },
            "data": { "type": "string" }
          },
          "required": ["id", "mimeType", "size"]
        }
        """)!.AsObject();

    private static JsonObject FileSchema(FileParameter parameter)
    {
        var schema = s_fileSchema.DeepClone().AsObject();
        var descriptor = schema[McpFiles.SchemaKeyword]!.AsObject();
        if (parameter.Accept.Length > 0)
        {
            descriptor["accept"] = new JsonArray([.. parameter.Accept.Select(a => (JsonNode)a!)]);
        }

        if (parameter.MaxSize > 0)
        {
            descriptor["maxSize"] = parameter.MaxSize;
        }

        if (parameter.RequireDigest)
        {
            schema["required"]!.AsArray().Add((JsonNode)"digest");
        }

        return schema;
    }
}
