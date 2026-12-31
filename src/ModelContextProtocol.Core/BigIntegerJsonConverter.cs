using Microsoft.Extensions.AI;
using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace ModelContextProtocol;

/// <summary>
/// Serializes <see cref="BigInteger"/> as an exact JSON integer.
/// </summary>
/// <remarks>
/// System.Text.Json has no built-in support for <see cref="BigInteger"/> and otherwise serializes it as an
/// object containing its public properties (<c>isPowerOfTwo</c>, <c>isZero</c>, <c>sign</c>, ...), losing the
/// value entirely, and fails to deserialize a JSON number into it. This converter writes the full decimal value
/// as a JSON number, so magnitudes beyond <see cref="long"/> are preserved exactly, and reads JSON numbers. When
/// <see cref="JsonNumberHandling.AllowReadingFromString"/> is set (as it is for
/// <see cref="McpJsonUtilities.DefaultOptions"/>), numeric strings are also accepted, which lets clients that
/// cannot represent large integers natively (for example JavaScript) send them as strings.
/// <para>
/// The JSON schema exporter cannot see through a custom converter and describes such a value as accepting anything,
/// so <see cref="AddSchemaTransform"/> supplies the matching <c>integer</c> schema.
/// </para>
/// </remarks>
internal sealed class BigIntegerJsonConverter : JsonConverter<BigInteger>
{
    private static readonly ConditionalWeakTable<AIJsonSchemaCreateOptions, AIJsonSchemaCreateOptions> s_schemaOptionsCache = new();
    private static readonly AIJsonSchemaCreateOptions s_defaultSchemaOptions = AddSchemaTransformCore(AIJsonSchemaCreateOptions.Default);

    private const NumberStyles IntegerStyle = NumberStyles.AllowLeadingSign;

    /// <inheritdoc />
    public override BigInteger Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType is JsonTokenType.Number)
        {
            return Parse(GetRawText(ref reader));
        }

        if (reader.TokenType is JsonTokenType.String &&
            (options.NumberHandling & JsonNumberHandling.AllowReadingFromString) != 0)
        {
            return Parse(reader.GetString()!);
        }

        throw new JsonException($"Unable to convert {reader.TokenType} to {nameof(BigInteger)}.");
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, BigInteger value, JsonSerializerOptions options)
    {
        string text = value.ToString(CultureInfo.InvariantCulture);

        if ((options.NumberHandling & JsonNumberHandling.WriteAsString) != 0)
        {
            writer.WriteStringValue(text);
        }
        else
        {
            writer.WriteRawValue(text, skipInputValidation: true);
        }
    }

    /// <inheritdoc />
    public override BigInteger ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        Parse(reader.GetString()!);

    /// <inheritdoc />
    public override void WriteAsPropertyName(Utf8JsonWriter writer, BigInteger value, JsonSerializerOptions options) =>
        writer.WritePropertyName(value.ToString(CultureInfo.InvariantCulture));

    private static string GetRawText(ref Utf8JsonReader reader)
    {
        if (reader.HasValueSequence)
        {
            return Encoding.UTF8.GetString(reader.ValueSequence.ToArray());
        }

#if NET
        return Encoding.UTF8.GetString(reader.ValueSpan);
#else
        return Encoding.UTF8.GetString(reader.ValueSpan.ToArray());
#endif
    }

    private static BigInteger Parse(string text)
    {
        // Only plain integers are accepted, matching the built-in Int64 handling: a fractional value or an exponent
        // ("1.5", "1e3") is rejected rather than silently truncated or expanded.
        if (!BigInteger.TryParse(text, IntegerStyle, CultureInfo.InvariantCulture, out BigInteger value))
        {
            throw new JsonException($"The JSON value '{text}' could not be converted to {nameof(BigInteger)}.");
        }

        return value;
    }

    /// <summary>
    /// Returns schema creation options that describe <see cref="BigInteger"/> values as JSON integers, layered under
    /// any <see cref="AIJsonSchemaCreateOptions.TransformSchemaNode"/> the caller already configured.
    /// </summary>
    /// <remarks>
    /// Results are cached per input instance so that repeated tool creation with the same options keeps producing
    /// the same options instance, which <see cref="AIFunctionFactory"/> relies on for its own caching.
    /// </remarks>
    internal static AIJsonSchemaCreateOptions AddSchemaTransform(AIJsonSchemaCreateOptions? options) =>
        options is null ? s_defaultSchemaOptions : s_schemaOptionsCache.GetValue(options, AddSchemaTransformCore);

    private static AIJsonSchemaCreateOptions AddSchemaTransformCore(AIJsonSchemaCreateOptions options)
    {
        Func<AIJsonSchemaCreateContext, JsonNode, JsonNode>? userTransform = options.TransformSchemaNode;
        return options with
        {
            TransformSchemaNode = userTransform is null
                ? TransformSchemaNode
                : (context, schema) => userTransform(context, TransformSchemaNode(context, schema)),
        };
    }

    private static JsonNode TransformSchemaNode(AIJsonSchemaCreateContext context, JsonNode schema)
    {
        JsonTypeInfo typeInfo = context.TypeInfo;
        if (IsBigInteger(typeInfo.Type))
        {
            return AddIntegerType(schema, typeInfo.Type);
        }

        // The exporter does not invoke the transform for the schema of an element or property whose type has a custom
        // converter, so such children are fixed up from their parent's schema node instead.
        if (schema is not JsonObject schemaObject)
        {
            return schema;
        }

        switch (typeInfo.Kind)
        {
            case JsonTypeInfoKind.Enumerable when IsBigInteger(typeInfo.ElementType):
                ReplaceChild(schemaObject, "items", typeInfo.ElementType!, addIfMissing: true);
                break;

            case JsonTypeInfoKind.Dictionary when IsBigInteger(typeInfo.ElementType):
                ReplaceChild(schemaObject, "additionalProperties", typeInfo.ElementType!, addIfMissing: true);
                break;

            case JsonTypeInfoKind.Object when schemaObject["properties"] is JsonObject properties:
                foreach (JsonPropertyInfo property in typeInfo.Properties)
                {
                    if (IsBigInteger(property.PropertyType))
                    {
                        ReplaceChild(properties, property.Name, property.PropertyType, addIfMissing: false);
                    }
                }

                break;
        }

        return schemaObject;
    }

    private static bool IsBigInteger(Type? type) => type == typeof(BigInteger) || type == typeof(BigInteger?);

    // An unconstrained "items" or "additionalProperties" may be omitted altogether rather than emitted as "true".
    private static void ReplaceChild(JsonObject parent, string name, Type type, bool addIfMissing)
    {
        JsonNode? child = parent[name];
        if (child is null && !addIfMissing)
        {
            return;
        }

        JsonNode updated = AddIntegerType(child ?? new JsonObject(), type);
        if (!ReferenceEquals(updated, child))
        {
            parent[name] = updated;
        }
    }

    // The exporter emits "true" (or an object holding only annotations such as a description) for a type with a
    // custom converter. Leave any explicit "type" alone in case something else already described the value.
    private static JsonNode AddIntegerType(JsonNode schema, Type type)
    {
        JsonObject schemaObject = schema as JsonObject ?? [];
        if (!schemaObject.ContainsKey("type"))
        {
            schemaObject["type"] = type == typeof(BigInteger?) ? new JsonArray("integer", "null") : "integer";
        }

        return schemaObject;
    }
}
