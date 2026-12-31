using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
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
/// <param name="Unsupported">The tool takes a file this server cannot find or check, so its calls fail.</param>
/// <param name="ToolFiles">Whether the tool's method takes an <see cref="McpToolFiles"/>, for example to offer downloads without file arguments.</param>
/// <param name="MarkedSchema">The input schema to give each instance of the tool, or <see langword="null"/> to keep its own.</param>
/// <param name="RequiresDownload">The tool carries <see cref="McpRequiresDownloadAttribute"/>.</param>
/// <param name="UnsupportedReason">Why the tool's files cannot be checked, when <paramref name="Unsupported"/>.</param>
internal sealed record ToolAnalysis(
    FileParameter[] Parameters, bool Unsupported, ToolFilesParameter ToolFiles, JsonElement? MarkedSchema = null, bool RequiresDownload = false, string? UnsupportedReason = null);

/// <summary>Whether a tool's method takes an <see cref="McpToolFiles"/>.</summary>
internal enum ToolFilesParameter
{
    No,
    Yes,

    /// <summary>The tool's metadata does not have its method, as with explicit metadata or a tool not built from a method.</summary>
    Unknown,
}

/// <summary>Finds the file arguments of tools and marks their input schemas with <c>x-mcp-file</c>.</summary>
internal sealed class FileToolAnalyzer(long serverMaxSize, bool trustDeclaredTypes = false)
{
    /// <summary>Serializes the first assignment of each instance's marked schema.</summary>
    private readonly object _markLock = new();

    // The analysis of each tool is cached per instance, and per definition for tools whose instances are recreated, for
    // example when the SDK builds McpServerOptions for every stateless HTTP request.
    private readonly ConditionalWeakTable<McpServerTool, ToolAnalysis> _byInstance = new();
    private readonly ConcurrentDictionary<Definition, ToolAnalysis> _byDefinition = new();

    /// <summary>
    /// Everything an analysis depends on, so that tools that share a name but differ in anything else are kept apart: the
    /// schema as first seen, the method, which determines the parameters and their <see cref="McpFileAttribute"/>s, and
    /// whether the metadata has a <see cref="McpRequiresDownloadAttribute"/>.
    /// </summary>
    private readonly record struct Definition(string Name, string InputSchema, MethodInfo? Method, bool RequiresDownload);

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

            // The method is the first metadata item of a tool built from one; with explicit metadata it may be elsewhere, or
            // missing.
            var definition = new Definition(
                tool.ProtocolTool.Name,
                tool.ProtocolTool.InputSchema.GetRawText(),
                tool.Metadata.OfType<MethodInfo>().FirstOrDefault(),
                tool.Metadata.OfType<McpRequiresDownloadAttribute>().Any());
            var analysis = _byDefinition.GetOrAdd(definition, d => Compute(tool.ProtocolTool.InputSchema, d.Method, d.RequiresDownload));
            if (analysis.MarkedSchema is { } schema)
            {
                tool.ProtocolTool.InputSchema = schema;
            }

            _byInstance.Add(tool, analysis);
            return analysis;
        }
    }

    private ToolAnalysis Compute(JsonElement inputSchema, MethodInfo? method, bool requiresDownload)
    {
        // Without the method, the schema scan below still finds an unmarked FileInput. (An IMcpFile parameter of such a tool
        // has no FileInput-shaped schema to find: it binds to nothing, so every call fails when its arguments are bound.)
        var toolFiles = method is null ? ToolFilesParameter.Unknown
            : method.GetParameters().Any(p => p.ParameterType == typeof(McpToolFiles)) ? ToolFilesParameter.Yes
            : ToolFilesParameter.No;
        if (method?.GetParameters().Select(p => ToFileParameter(p, serverMaxSize, trustDeclaredTypes)).OfType<FileParameter>().ToArray() is { Length: > 0 } declared)
        {
            var marked = MarkFileArguments(inputSchema, declared);
            return CountUnmarkedFileInputs(marked, method) > 0
                ? Unchecked(toolFiles, requiresDownload, marked)
                : new(declared, Unsupported: false, toolFiles, marked, requiresDownload);
        }

        if (CountUnmarkedFileInputs(inputSchema, method) > 0)
        {
            return Unchecked(toolFiles, requiresDownload, null);
        }

        var fromSchema = FromSchema(inputSchema, serverMaxSize, trustDeclaredTypes, out var unsupportedReason);
        return unsupportedReason is not null
            ? new([], Unsupported: true, toolFiles, MarkedSchema: null, requiresDownload, unsupportedReason)
            : new(fromSchema, Unsupported: false, toolFiles, NormalizeFileSchemas(inputSchema, fromSchema), requiresDownload);
    }

    /// <summary>A tool that takes a <see cref="FileInput"/> the server cannot find: its calls fail without running it.</summary>
    private static ToolAnalysis Unchecked(ToolFilesParameter toolFiles, bool requiresDownload, JsonElement? marked) =>
        new([], Unsupported: true, toolFiles, marked, requiresDownload,
            "takes a file that is not a top-level argument (for example, one nested in another object), or was created without its MethodInfo in its metadata, so this server cannot check it");

    /// <summary>
    /// Counts objects shaped like the schema of <see cref="FileInput"/> that lack <c>x-mcp-file</c>: a
    /// <see cref="FileInput"/> the server would not check, whose inline data the tool could read unchecked.
    /// </summary>
    /// <remarks>
    /// A schema written by hand can leave out the optional <c>name</c> and <c>digest</c>, so four members are enough. If
    /// the property is a parameter of the method whose type holds no <see cref="FileInput"/>, it takes all six: that is a
    /// type of the tool's own. (All six still count, since trimming can hide a member of the type from reflection.) Anywhere
    /// else, such as under <c>$defs</c>, four are enough: this scan does not follow a <c>$ref</c>. The input schema itself
    /// is the object of all arguments, so it never counts.
    /// </remarks>
    private static int CountUnmarkedFileInputs(JsonElement inputSchema, MethodInfo? method)
    {
        return inputSchema.EnumerateObject().Sum(member => member.Name == "properties" && member.Value.ValueKind == JsonValueKind.Object
            ? member.Value.EnumerateObject().Sum(CountInArgument)
            : CountUnmarkedFileInputs(member.Value, s_requiredShape));

        int CountInArgument(JsonProperty argument)
        {
            // Look into the parameter's type only if its schema has something to decide.
            var count = CountUnmarkedFileInputs(argument.Value, s_requiredShape);
            return count > 0 && method?.GetParameters().FirstOrDefault(p => p.Name == argument.Name) is { } parameter && !MayHoldFileInput(parameter.ParameterType, [])
                ? CountUnmarkedFileInputs(argument.Value, s_fileInputMembers)
                : count;
        }
    }

    private static int CountUnmarkedFileInputs(JsonElement element, HashSet<string> shape) => element.ValueKind switch
    {
        JsonValueKind.Object => (IsUnmarkedFileInput(element, shape) ? 1 : 0) + element.EnumerateObject().Sum(p => CountUnmarkedFileInputs(p.Value, shape)),
        JsonValueKind.Array => element.EnumerateArray().Sum(e => CountUnmarkedFileInputs(e, shape)),
        _ => 0,
    };

    /// <summary>Whether the schema has every member of <paramref name="shape"/>, and none that <see cref="FileInput"/> does not have.</summary>
    private static bool IsUnmarkedFileInput(JsonElement schema, HashSet<string> shape)
    {
        if (schema.TryGetProperty(McpFiles.SchemaKeyword, out _) ||
            !schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var names = properties.EnumerateObject().Select(p => p.Name).ToList();
        return names.All(s_fileInputMembers.Contains) && shape.All(names.Contains);
    }

    /// <summary>
    /// Whether an argument of the type can hold a <see cref="FileInput"/>: in a serialized member, an element, a type argument
    /// or a declared derived type, or because the type itself does not tell what it holds, such as <see cref="JsonElement"/>,
    /// an interface, an untyped collection or a type with a converter. A member of such a type (<paramref name="isMember"/>),
    /// for example an id with a converter, does not count: it says nothing about the other members. A type nested deeper than
    /// <see cref="MaxTypeDepth"/> does count, since a generic type can expand without end (<c>T&lt;A&gt;</c> with a member of
    /// type <c>T&lt;T&lt;A&gt;&gt;</c>).
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "A trimmed member can only hide a FileInput whose generated schema has all six members, which counts regardless.")]
    private static bool MayHoldFileInput(Type type, HashSet<(Type, bool)> visited, bool isMember = false, int depth = 0)
    {
        if (type == typeof(FileInput) || depth > MaxTypeDepth)
        {
            return true;
        }

        if (!isMember && (type == typeof(object) || type == typeof(JsonElement) || type == typeof(JsonDocument) || typeof(JsonNode).IsAssignableFrom(type)))
        {
            return true;
        }

        if (!visited.Add((type, isMember)))
        {
            return false;
        }

        // A type of the tool's own can derive from a collection, so its elements are in the interfaces.
        var itemTypes = type.GetInterfaces().Append(type).Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>)).ToList();
        if ((type.HasElementType && MayHoldFileInput(type.GetElementType()!, visited, isMember, depth + 1)) ||
            type.GetGenericArguments().Concat(itemTypes.SelectMany(i => i.GetGenericArguments())).Any(t => MayHoldFileInput(t, visited, isMember, depth + 1)))
        {
            return true;
        }

        if (!isMember && itemTypes.Count == 0 && typeof(IEnumerable).IsAssignableFrom(type))
        {
            return true;
        }

        if (type.HasElementType || type.IsPrimitive || type.IsEnum || type.Namespace is "System" || type.Namespace?.StartsWith("System.", StringComparison.Ordinal) is true)
        {
            return false;
        }

        var derivedTypes = type.GetCustomAttributes<JsonDerivedTypeAttribute>(inherit: false).Select(a => a.DerivedType).ToList();
        if (!isMember && ((type.IsAbstract && derivedTypes.Count == 0) || type.IsDefined(typeof(JsonConverterAttribute), inherit: false)))
        {
            return true;
        }

        return derivedTypes.Any(t => MayHoldFileInput(t, visited, isMember, depth + 1)) ||
            SerializedMembers(type).Any(m => MayHoldFileInput(m is PropertyInfo p ? p.PropertyType : ((FieldInfo)m).FieldType, visited, isMember: true, depth + 1));
    }

    /// <summary>The public members, and the others with a <see cref="JsonIncludeAttribute"/>, unless they are ignored.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "See MayHoldFileInput.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "See MayHoldFileInput.")]
    private static IEnumerable<MemberInfo> SerializedMembers(Type type)
    {
        const BindingFlags Public = BindingFlags.Instance | BindingFlags.Public;
        const BindingFlags NonPublic = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        IEnumerable<MemberInfo> members = [.. type.GetProperties(Public), .. type.GetFields(Public)];

        // Reflection returns the private members of a base type only from that type.
        for (var declaring = type; declaring is not null; declaring = declaring.BaseType)
        {
            members = members.Concat(((MemberInfo[])[.. declaring.GetProperties(NonPublic), .. declaring.GetFields(NonPublic)])
                .Where(m => m.IsDefined(typeof(JsonIncludeAttribute))));
        }

        return members.Where(m => m.GetCustomAttribute<JsonIgnoreAttribute>() is not { Condition: JsonIgnoreCondition.Always });
    }

    private const int MaxTypeDepth = 64;
    private static readonly HashSet<string> s_fileInputMembers = ["id", "name", "mimeType", "size", "digest", "data"];
    private static readonly HashSet<string> s_requiredShape = ["id", "mimeType", "size", "data"];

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
    /// top-level property or its <c>items</c>. <paramref name="unsupportedReason"/> reports a keyword anywhere else, such
    /// as in a union branch, a nested object or behind <c>$ref</c>, whose files the filter cannot check, or one with a limit
    /// it cannot read, which must not count as no limit.
    /// </summary>
    private static FileParameter[] FromSchema(JsonElement schema, long serverMaxSize, bool trustDeclaredTypes, out string? unsupportedReason)
    {
        var total = CountKeywords(schema);
        unsupportedReason = null;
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
                if (!TryReadAccept(descriptor, out var accept) || !TryReadMaxSize(descriptor, out var maxSize))
                {
                    unsupportedReason = "has an x-mcp-file this server cannot read (accept must be an array of strings, and maxSize a positive integer)";
                    return [];
                }

                var requireDigest = fileSchema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array &&
                    required.EnumerateArray().Any(r => r.ValueKind == JsonValueKind.String && r.GetString() == "digest");
                parameters.Add(new FileParameter(
                    property.Name, isArray, accept, EffectiveMaxSize(maxSize, serverMaxSize), requireDigest, trustDeclaredTypes));
            }
        }

        if (parameters.Count != total)
        {
            unsupportedReason = "places x-mcp-file where this server cannot find it";
            return [];
        }

        return [.. parameters];
    }

    private static bool HasDescriptor(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty(McpFiles.SchemaKeyword, out var descriptor) && descriptor.ValueKind == JsonValueKind.Object;

    private static int CountKeywords(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().Sum(p => (p.Name == McpFiles.SchemaKeyword ? 1 : 0) + CountKeywords(p.Value)),
        JsonValueKind.Array => element.EnumerateArray().Sum(CountKeywords),
        _ => 0,
    };

    /// <summary>Reads <c>accept</c>: empty if absent. Returns <see langword="false"/> if it is not an array of strings.</summary>
    private static bool TryReadAccept(JsonElement descriptor, out string[] accept)
    {
        accept = [];
        if (!descriptor.TryGetProperty("accept", out var value))
        {
            return true;
        }

        if (value.ValueKind != JsonValueKind.Array || value.EnumerateArray().Any(a => a.ValueKind != JsonValueKind.String))
        {
            return false;
        }

        accept = [.. value.EnumerateArray().Select(a => a.GetString()!)];
        return true;
    }

    /// <summary>
    /// Reads <c>maxSize</c>, an integer in any JSON spelling (<c>5</c>, <c>5.0</c> or <c>5e0</c>): 0 if absent. Returns
    /// <see langword="false"/> if it is anything else, or not positive.
    /// </summary>
    private static bool TryReadMaxSize(JsonElement descriptor, out long maxSize)
    {
        maxSize = 0;
        if (!descriptor.TryGetProperty("maxSize", out var value))
        {
            return true;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var number) ||
            number != decimal.Truncate(number) || number is <= 0 or > long.MaxValue)
        {
            return false;
        }

        maxSize = (long)number;
        return true;
    }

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
