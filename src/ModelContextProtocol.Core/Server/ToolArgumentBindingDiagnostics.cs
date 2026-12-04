using Microsoft.Extensions.AI;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace ModelContextProtocol.Server;

/// <summary>
/// Produces actionable, schema-based error messages when MCP tool argument binding fails,
/// without echoing raw exception messages or caller-supplied argument values.
/// </summary>
internal static class ToolArgumentBindingDiagnostics
{
    private const int MaxReportedErrors = 10;
    private const int MaxEnumValuesToList = 20;
    private const int MaxUnknownArgNameLength = 64;
    private const int MaxRefResolutionDepth = 16;
    private const int MaxNestedObjectDepth = 4;

    /// <summary>
    /// Inspects <paramref name="arguments"/> against <paramref name="inputSchema"/> and <paramref name="aiFunction"/>
    /// to produce a safe, actionable binding error message, or <see langword="null"/> if no binding violation is detected.
    /// </summary>
    public static string? FormatBindingError(
        JsonElement inputSchema,
        IDictionary<string, JsonElement>? arguments,
        AIFunction aiFunction)
    {
        if (inputSchema.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        bool hasProperties = inputSchema.TryGetProperty("properties", out JsonElement properties) &&
            properties.ValueKind == JsonValueKind.Object;

        List<string> errors = [];

        // 1. Check missing required arguments declared by the input schema.
        if (inputSchema.TryGetProperty("required", out JsonElement requiredElement) &&
            requiredElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement req in requiredElement.EnumerateArray())
            {
                if (errors.Count >= MaxReportedErrors)
                {
                    break;
                }

                if (req.ValueKind == JsonValueKind.String && req.GetString() is { } reqName)
                {
                    if (arguments is null || !arguments.ContainsKey(reqName))
                    {
                        errors.Add($"Missing required argument '{reqName}'.");
                    }
                }
            }
        }

        // 2. Check undeclared top-level arguments when strict unmapped member handling is enabled.
        if (errors.Count < MaxReportedErrors && arguments is { Count: > 0 } && IsStrictUnmappedHandling(inputSchema, aiFunction))
        {
            foreach (var kvp in arguments)
            {
                if (errors.Count >= MaxReportedErrors)
                {
                    break;
                }

                if (!hasProperties || !properties.TryGetProperty(kvp.Key, out _))
                {
                    errors.Add($"Unknown argument '{FormatSafeIdentifier(kvp.Key)}'.");
                }
            }
        }

        // 3. Check provided arguments that are declared in the input schema.
        if (errors.Count < MaxReportedErrors && hasProperties && arguments is { Count: > 0 })
        {
            Dictionary<string, ParameterInfo>? parametersByName = BuildParameterMap(aiFunction.UnderlyingMethod);
            bool caseInsensitiveNestedProperties = aiFunction.JsonSerializerOptions.PropertyNameCaseInsensitive;

            foreach (JsonProperty prop in properties.EnumerateObject())
            {
                if (errors.Count >= MaxReportedErrors)
                {
                    break;
                }

                if (!arguments.TryGetValue(prop.Name, out JsonElement argValue))
                {
                    continue;
                }

                JsonElement resolvedSchema = ResolveSchemaRef(inputSchema, prop.Value);
                bool failedBinding;

                if (parametersByName is not null &&
                    parametersByName.TryGetValue(prop.Name, out ParameterInfo? parameter) &&
                    aiFunction.JsonSerializerOptions.TryGetTypeInfo(parameter.ParameterType, out JsonTypeInfo? typeInfo))
                {
                    failedBinding = !TryCanDeserialize(argValue, typeInfo) ||
                        (argValue.ValueKind == JsonValueKind.Null && !SchemaAllowsNull(resolvedSchema, inputSchema));
                }
                else
                {
                    failedBinding = !MatchesSchema(argValue, resolvedSchema, inputSchema, caseInsensitiveNestedProperties, depth: 0);
                }

                if (failedBinding)
                {
                    errors.Add(FormatInvalidArgumentError(
                        prop.Name,
                        resolvedSchema,
                        inputSchema,
                        argValue,
                        caseInsensitiveNestedProperties));
                }
            }
        }

        return errors.Count > 0 ? string.Join(" ", errors) : null;
    }

    private static bool IsStrictUnmappedHandling(JsonElement inputSchema, AIFunction aiFunction)
    {
        if (aiFunction.JsonSerializerOptions.UnmappedMemberHandling == JsonUnmappedMemberHandling.Disallow)
        {
            return true;
        }

        return inputSchema.TryGetProperty("additionalProperties", out JsonElement additionalProps) &&
            additionalProps.ValueKind == JsonValueKind.False;
    }

    private static Dictionary<string, ParameterInfo>? BuildParameterMap(MethodInfo? method)
    {
        if (method is null)
        {
            return null;
        }

        ParameterInfo[] parameters = method.GetParameters();
        if (parameters.Length == 0)
        {
            return null;
        }

        Dictionary<string, ParameterInfo> map = new(parameters.Length, StringComparer.Ordinal);
        foreach (ParameterInfo parameter in parameters)
        {
            if (parameter.Name is { } name)
            {
                map[name] = parameter;
            }
        }

        return map;
    }

    private static bool TryCanDeserialize(JsonElement element, JsonTypeInfo typeInfo)
    {
        try
        {
            _ = JsonSerializer.Deserialize(element, typeInfo);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string FormatInvalidArgumentError(
        string argName,
        JsonElement propSchema,
        JsonElement rootSchema,
        JsonElement argValue,
        bool caseInsensitiveNestedProperties)
    {
        if (argValue.ValueKind == JsonValueKind.Object &&
            SchemaAllowsType(propSchema, rootSchema, "object") &&
            TryDescribeNestedObjectViolation(propSchema, rootSchema, argValue, caseInsensitiveNestedProperties, depth: 0) is { } nestedViolation)
        {
            return $"Invalid value for argument '{argName}': {nestedViolation}.";
        }

        if (TryDescribeExpected(propSchema, rootSchema) is { } expected)
        {
            if (argValue.ValueKind == JsonValueKind.Object && expected == "object")
            {
                return $"Invalid value for argument '{argName}': value does not match expected object schema.";
            }

            return $"Invalid value for argument '{argName}': expected {expected}.";
        }

        return $"Invalid value for argument '{argName}'.";
    }

    private static string? TryDescribeNestedObjectViolation(
        JsonElement objectSchema,
        JsonElement rootSchema,
        JsonElement objectValue,
        bool caseInsensitiveProperties,
        int depth)
    {
        if (depth >= MaxNestedObjectDepth)
        {
            return null;
        }

        JsonElement resolved = ResolveSchemaRef(rootSchema, objectSchema);
        if (resolved.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // Unwrap nullable anyOf/oneOf to find the object schema branch.
        if (TryFindBranchForType(resolved, rootSchema, "object") is { } objectBranch)
        {
            resolved = objectBranch;
        }

        if (resolved.TryGetProperty("required", out JsonElement requiredElement) &&
            requiredElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement req in requiredElement.EnumerateArray())
            {
                if (req.ValueKind == JsonValueKind.String &&
                    req.GetString() is { } reqName &&
                    !TryGetObjectProperty(objectValue, reqName, caseInsensitiveProperties, out _))
                {
                    return $"missing required property '{reqName}'";
                }
            }
        }

        if (resolved.TryGetProperty("properties", out JsonElement nestedProps) &&
            nestedProps.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty nestedProp in nestedProps.EnumerateObject())
            {
                if (!TryGetObjectProperty(objectValue, nestedProp.Name, caseInsensitiveProperties, out JsonElement nestedValue))
                {
                    continue;
                }

                JsonElement nestedSchema = ResolveSchemaRef(rootSchema, nestedProp.Value);
                if (!MatchesSchema(nestedValue, nestedSchema, rootSchema, caseInsensitiveProperties, depth + 1))
                {
                    if (nestedValue.ValueKind == JsonValueKind.Object &&
                        SchemaAllowsType(nestedSchema, rootSchema, "object") &&
                        TryDescribeNestedObjectViolation(nestedSchema, rootSchema, nestedValue, caseInsensitiveProperties, depth + 1) is { } deeper)
                    {
                        return $"invalid value for property '{nestedProp.Name}': {deeper}";
                    }

                    if (TryDescribeExpected(nestedSchema, rootSchema) is { } expected)
                    {
                        return $"invalid value for property '{nestedProp.Name}': expected {expected}";
                    }

                    return $"invalid value for property '{nestedProp.Name}'";
                }
            }
        }

        return null;
    }

    private static bool TryGetObjectProperty(
        JsonElement obj,
        string propertyName,
        bool caseInsensitive,
        out JsonElement value)
    {
        if (obj.TryGetProperty(propertyName, out value))
        {
            return true;
        }

        if (caseInsensitive)
        {
            foreach (JsonProperty prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static bool MatchesSchema(
        JsonElement value,
        JsonElement schema,
        JsonElement rootSchema,
        bool caseInsensitiveNestedProperties,
        int depth)
    {
        if (depth > MaxNestedObjectDepth)
        {
            return true;
        }

        JsonElement resolved = ResolveSchemaRef(rootSchema, schema);
        if (resolved.ValueKind == JsonValueKind.False)
        {
            return false;
        }

        if (resolved.ValueKind != JsonValueKind.Object)
        {
            return true;
        }

        if (resolved.TryGetProperty("const", out JsonElement constElement))
        {
            return JsonElementsMatch(value, constElement, caseInsensitiveStrings: false);
        }

        if (resolved.TryGetProperty("enum", out JsonElement enumElement) &&
            enumElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement allowed in enumElement.EnumerateArray())
            {
                if (JsonElementsMatch(value, allowed, caseInsensitiveStrings: true))
                {
                    return true;
                }
            }

            return false;
        }

        if (TryGetCompositeBranches(resolved, out JsonElement branches))
        {
            foreach (JsonElement branch in branches.EnumerateArray())
            {
                if (MatchesSchema(value, branch, rootSchema, caseInsensitiveNestedProperties, depth + 1))
                {
                    return true;
                }
            }

            return false;
        }

        if (resolved.TryGetProperty("type", out JsonElement typeElement))
        {
            if (!MatchesTypeElement(value, typeElement))
            {
                return false;
            }
        }

        if (value.ValueKind == JsonValueKind.Array &&
            resolved.TryGetProperty("items", out JsonElement itemsSchema))
        {
            foreach (JsonElement item in value.EnumerateArray())
            {
                if (!MatchesSchema(item, itemsSchema, rootSchema, caseInsensitiveNestedProperties, depth + 1))
                {
                    return false;
                }
            }
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            if (resolved.TryGetProperty("required", out JsonElement requiredElement) &&
                requiredElement.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement req in requiredElement.EnumerateArray())
                {
                    if (req.ValueKind == JsonValueKind.String &&
                        req.GetString() is { } reqName &&
                        !TryGetObjectProperty(value, reqName, caseInsensitiveNestedProperties, out _))
                    {
                        return false;
                    }
                }
            }

            if (resolved.TryGetProperty("properties", out JsonElement nestedProps) &&
                nestedProps.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty nestedProp in nestedProps.EnumerateObject())
                {
                    if (TryGetObjectProperty(value, nestedProp.Name, caseInsensitiveNestedProperties, out JsonElement nestedVal) &&
                        !MatchesSchema(nestedVal, nestedProp.Value, rootSchema, caseInsensitiveNestedProperties, depth + 1))
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    private static bool MatchesTypeElement(JsonElement value, JsonElement typeElement)
    {
        if (typeElement.ValueKind == JsonValueKind.String)
        {
            return MatchesSingleType(value, typeElement.GetString());
        }

        if (typeElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in typeElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && MatchesSingleType(value, item.GetString()))
                {
                    return true;
                }
            }

            return false;
        }

        return true;
    }

    private static bool MatchesSingleType(JsonElement value, string? schemaType) =>
        schemaType switch
        {
            "null" => value.ValueKind == JsonValueKind.Null,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "string" => value.ValueKind == JsonValueKind.String,
            "array" => value.ValueKind == JsonValueKind.Array,
            "object" => value.ValueKind == JsonValueKind.Object,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number && (value.TryGetInt64(out _) || value.TryGetUInt64(out _)),
            _ => true,
        };

    private static bool JsonElementsMatch(JsonElement actual, JsonElement expected, bool caseInsensitiveStrings)
    {
        if (actual.ValueKind != expected.ValueKind)
        {
            return false;
        }

        return actual.ValueKind switch
        {
            JsonValueKind.Null => true,
            JsonValueKind.True => true,
            JsonValueKind.False => true,
            JsonValueKind.String => string.Equals(
                actual.GetString(),
                expected.GetString(),
                caseInsensitiveStrings ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
            JsonValueKind.Number => actual.TryGetDecimal(out decimal a) && expected.TryGetDecimal(out decimal b) && a == b,
            _ => string.Equals(actual.GetRawText(), expected.GetRawText(), StringComparison.Ordinal),
        };
    }

    private static bool SchemaAllowsNull(JsonElement schema, JsonElement rootSchema, int depth = 0)
    {
        if (depth >= MaxRefResolutionDepth)
        {
            return true;
        }

        JsonElement resolved = ResolveSchemaRef(rootSchema, schema);
        if (resolved.ValueKind != JsonValueKind.Object)
        {
            return resolved.ValueKind != JsonValueKind.False;
        }

        if (resolved.TryGetProperty("enum", out JsonElement enumElement) &&
            enumElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in enumElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Null)
                {
                    return true;
                }
            }

            return false;
        }

        if (TryGetCompositeBranches(resolved, out JsonElement branches))
        {
            foreach (JsonElement branch in branches.EnumerateArray())
            {
                if (SchemaAllowsNull(branch, rootSchema, depth + 1))
                {
                    return true;
                }
            }

            return false;
        }

        if (resolved.TryGetProperty("type", out JsonElement typeElement))
        {
            if (typeElement.ValueKind == JsonValueKind.String)
            {
                return typeElement.GetString() == "null";
            }

            if (typeElement.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in typeElement.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() == "null")
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        // Schema does not constrain type/enum/anyOf/oneOf.
        return true;
    }

    private static bool SchemaAllowsType(JsonElement schema, JsonElement rootSchema, string expectedType, int depth = 0)
    {
        if (depth >= MaxRefResolutionDepth)
        {
            return false;
        }

        JsonElement resolved = ResolveSchemaRef(rootSchema, schema);
        if (resolved.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (resolved.TryGetProperty("type", out JsonElement typeElement))
        {
            if (typeElement.ValueKind == JsonValueKind.String)
            {
                return typeElement.GetString() == expectedType;
            }

            if (typeElement.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in typeElement.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() == expectedType)
                    {
                        return true;
                    }
                }
            }
        }

        if (TryGetCompositeBranches(resolved, out JsonElement branches))
        {
            foreach (JsonElement branch in branches.EnumerateArray())
            {
                if (SchemaAllowsType(branch, rootSchema, expectedType, depth + 1))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static JsonElement? TryFindBranchForType(JsonElement schema, JsonElement rootSchema, string expectedType)
    {
        if (!TryGetCompositeBranches(schema, out JsonElement branches))
        {
            return null;
        }

        foreach (JsonElement branch in branches.EnumerateArray())
        {
            JsonElement resolvedBranch = ResolveSchemaRef(rootSchema, branch);
            if (SchemaAllowsType(resolvedBranch, rootSchema, expectedType))
            {
                return resolvedBranch;
            }
        }

        return null;
    }

    private static string? TryDescribeExpected(JsonElement schema, JsonElement rootSchema, int depth = 0)
    {
        if (depth >= MaxNestedObjectDepth)
        {
            return null;
        }

        JsonElement resolved = ResolveSchemaRef(rootSchema, schema);
        if (resolved.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (resolved.TryGetProperty("enum", out JsonElement enumElement) &&
            enumElement.ValueKind == JsonValueKind.Array)
        {
            return DescribeEnum(enumElement);
        }

        if (resolved.TryGetProperty("const", out JsonElement constElement))
        {
            return FormatSchemaLiteral(constElement);
        }

        if (TryGetCompositeBranches(resolved, out JsonElement branches))
        {
            return DescribeCompositeBranches(branches, rootSchema, depth + 1);
        }

        if (resolved.TryGetProperty("type", out JsonElement typeElement))
        {
            string? format = resolved.TryGetProperty("format", out JsonElement formatElement) &&
                formatElement.ValueKind == JsonValueKind.String
                ? formatElement.GetString()
                : null;

            if (typeElement.ValueKind == JsonValueKind.String && typeElement.GetString() is { } typeName)
            {
                return DescribeSingleType(typeName, format, resolved, rootSchema, depth);
            }

            if (typeElement.ValueKind == JsonValueKind.Array)
            {
                List<string> types = [];
                foreach (JsonElement item in typeElement.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { } t)
                    {
                        types.Add(DescribeSingleType(t, t == "string" ? format : null, resolved, rootSchema, depth));
                    }
                }

                if (types.Count > 0)
                {
                    return string.Join(" or ", types);
                }
            }
        }

        return null;
    }

    private static string DescribeSingleType(
        string typeName,
        string? format,
        JsonElement schema,
        JsonElement rootSchema,
        int depth)
    {
        if (typeName == "string" && !string.IsNullOrEmpty(format))
        {
            return $"string (format: {format})";
        }

        if (typeName == "array" &&
            depth < MaxNestedObjectDepth - 1 &&
            schema.TryGetProperty("items", out JsonElement itemsSchema) &&
            TryDescribeExpected(itemsSchema, rootSchema, depth + 1) is { } itemDescription &&
            !itemDescription.StartsWith("one of ", StringComparison.Ordinal))
        {
            return $"array of {itemDescription}";
        }

        return typeName;
    }

    private static string? DescribeEnum(JsonElement enumElement)
    {
        List<string> values = [];
        bool allowsNull = false;
        bool truncated = false;

        foreach (JsonElement item in enumElement.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Null)
            {
                allowsNull = true;
                continue;
            }

            if (values.Count >= MaxEnumValuesToList)
            {
                truncated = true;
                break;
            }

            values.Add(FormatSchemaLiteral(item));
        }

        if (values.Count == 0)
        {
            return allowsNull ? "null" : null;
        }

        string joined = string.Join(", ", values);
        if (truncated)
        {
            joined += ", ...";
        }

        if (allowsNull)
        {
            return $"one of {joined}, or null";
        }

        return $"one of {joined}";
    }

    private static string? DescribeCompositeBranches(JsonElement branches, JsonElement rootSchema, int depth)
    {
        List<string> nonNullDescriptions = [];
        bool allowsNull = false;

        foreach (JsonElement branch in branches.EnumerateArray())
        {
            JsonElement resolved = ResolveSchemaRef(rootSchema, branch);
            if (resolved.ValueKind == JsonValueKind.Object &&
                resolved.TryGetProperty("type", out JsonElement typeEl) &&
                typeEl.ValueKind == JsonValueKind.String &&
                typeEl.GetString() == "null")
            {
                allowsNull = true;
                continue;
            }

            if (TryDescribeExpected(resolved, rootSchema, depth) is { } desc)
            {
                nonNullDescriptions.Add(desc);
            }
        }

        if (nonNullDescriptions.Count == 0)
        {
            return allowsNull ? "null" : null;
        }

        if (nonNullDescriptions.Count == 1 && allowsNull)
        {
            string only = nonNullDescriptions[0];
            if (only.StartsWith("one of ", StringComparison.Ordinal))
            {
                return only.EndsWith(", or null", StringComparison.Ordinal) ? only : $"{only}, or null";
            }

            return $"{only} or null";
        }

        if (allowsNull)
        {
            nonNullDescriptions.Add("null");
        }

        return string.Join(" or ", nonNullDescriptions);
    }

    private static bool TryGetCompositeBranches(JsonElement schema, out JsonElement branches)
    {
        if (schema.TryGetProperty("anyOf", out branches) && branches.ValueKind == JsonValueKind.Array)
        {
            return true;
        }

        if (schema.TryGetProperty("oneOf", out branches) && branches.ValueKind == JsonValueKind.Array)
        {
            return true;
        }

        branches = default;
        return false;
    }

    private static string FormatSchemaLiteral(JsonElement element) =>
        element.ValueKind == JsonValueKind.String
            ? $"\"{element.GetString()}\""
            : element.GetRawText();

    private static JsonElement ResolveSchemaRef(JsonElement rootSchema, JsonElement schema)
    {
        JsonElement current = schema;
        for (int i = 0; i < MaxRefResolutionDepth; i++)
        {
            if (current.ValueKind != JsonValueKind.Object ||
                !current.TryGetProperty("$ref", out JsonElement refElement) ||
                refElement.ValueKind != JsonValueKind.String ||
                refElement.GetString() is not { } reference ||
                !TryResolveJsonPointer(rootSchema, reference, out JsonElement target))
            {
                break;
            }

            current = target;
        }

        return current;
    }

    private static bool TryResolveJsonPointer(JsonElement root, string reference, out JsonElement target)
    {
        if (reference is "#" or "")
        {
            target = root;
            return true;
        }

        if (!reference.StartsWith("#/", StringComparison.Ordinal))
        {
            target = default;
            return false;
        }

        string pointer = reference.Substring(2);
        string[] segments = pointer.Split('/');
        JsonElement current = root;

        foreach (string rawSegment in segments)
        {
            string segment = Uri.UnescapeDataString(rawSegment)
                .Replace("~1", "/")
                .Replace("~0", "~");

            if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(segment, out JsonElement next))
            {
                current = next;
            }
            else if (current.ValueKind == JsonValueKind.Array &&
                int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out int index) &&
                index >= 0 &&
                index < current.GetArrayLength())
            {
                current = current[index];
            }
            else
            {
                target = default;
                return false;
            }
        }

        target = current;
        return true;
    }

    private static string FormatSafeIdentifier(string name)
    {
        StringBuilder sb = new(Math.Min(name.Length, MaxUnknownArgNameLength));
        bool truncated = false;

        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            string? escaped = null;

            if (c == '\\')
            {
                escaped = "\\\\";
            }
            else if (c == '\r')
            {
                escaped = "\\r";
            }
            else if (c == '\n')
            {
                escaped = "\\n";
            }
            else if (c == '\t')
            {
                escaped = "\\t";
            }
            else if (char.IsControl(c) || char.IsSurrogate(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format)
            {
                if (char.IsHighSurrogate(c) && i + 1 < name.Length && char.IsLowSurrogate(name[i + 1]))
                {
                    if (sb.Length + 2 > MaxUnknownArgNameLength)
                    {
                        truncated = true;
                        break;
                    }

                    sb.Append(c);
                    sb.Append(name[++i]);
                    continue;
                }

                escaped = $"\\u{(int)c:X4}";
            }

            if (escaped is not null)
            {
                if (sb.Length + escaped.Length > MaxUnknownArgNameLength)
                {
                    truncated = true;
                    break;
                }

                sb.Append(escaped);
            }
            else
            {
                if (sb.Length + 1 > MaxUnknownArgNameLength)
                {
                    truncated = true;
                    break;
                }

                sb.Append(c);
            }
        }

        if (truncated)
        {
            sb.Append("...");
        }

        return sb.ToString();
    }
}
