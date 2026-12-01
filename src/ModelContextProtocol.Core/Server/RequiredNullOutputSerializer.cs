using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace ModelContextProtocol.Server;

internal sealed class RequiredNullOutputSerializer
{
    private const int DefaultMaxDepth = 64;
    private readonly PlanNode _root;
    private readonly int _maxDepth;
    private readonly int _maxRecoveryDepth;

    private RequiredNullOutputSerializer(PlanNode root, int maxDepth, int maxRecoveryDepth)
    {
        _root = root;
        _maxDepth = maxDepth;
        _maxRecoveryDepth = maxRecoveryDepth;
    }

    internal static RequiredNullOutputSerializer? Create(Type returnType, JsonElement schema, JsonSerializerOptions options)
    {
        if (options.DefaultIgnoreCondition != JsonIgnoreCondition.WhenWritingNull ||
            options.TypeInfoResolver is null)
        {
            return null;
        }

        try
        {
            int maxDepth = options.MaxDepth == 0 ? DefaultMaxDepth : options.MaxDepth;
            int maxRecoveryDepth = maxDepth;
            PlanNode root = CreatePlan(returnType, schema, options, maxRecoveryDepth);
            return HasRequiredNulls(root) ? new(root, maxDepth, maxRecoveryDepth) : null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    internal JsonElement Apply(JsonElement serialized)
    {
        if (!ContainsMissing(_root, serialized, 0))
        {
            return serialized;
        }

        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream, new JsonWriterOptions { MaxDepth = _maxDepth }))
        {
            WritePatched(_root, serialized, writer, 0);
        }

        using JsonDocument document = JsonDocument.Parse(
            stream.ToArray(), new JsonDocumentOptions { MaxDepth = _maxDepth });
        return document.RootElement.Clone();
    }

    private static PlanNode CreatePlan(Type type, JsonElement schema, JsonSerializerOptions options, int maxDepth)
    {
        Dictionary<(Type, JsonElement, JsonElement), PlanNode> nodes = new();
        Queue<(PlanNode Plan, JsonTypeInfo TypeInfo, JsonElement Schema, JsonElement Root, int Depth)> pending = new();
        PlanNode rootPlan = GetOrCreatePlan(type, schema, schema, 0);
        while (pending.Count > 0)
        {
            var (plan, typeInfo, currentSchema, root, depth) = pending.Dequeue();
            if (typeInfo.Kind == JsonTypeInfoKind.Enumerable)
            {
                if (typeInfo.ElementType is { } elementType && currentSchema.TryGetProperty("items", out JsonElement items))
                {
                    plan.Kind = PlanKind.Array;
                    plan.Element = GetOrCreatePlan(elementType, items, root, depth + 1);
                }

                continue;
            }

            if (typeInfo.Kind == JsonTypeInfoKind.Dictionary)
            {
                if (typeInfo.ElementType is { } valueType && currentSchema.TryGetProperty("additionalProperties", out JsonElement values))
                {
                    plan.Kind = PlanKind.Dictionary;
                    plan.Element = GetOrCreatePlan(valueType, values, root, depth + 1);
                }

                continue;
            }

            if (typeInfo.Kind != JsonTypeInfoKind.Object ||
                typeInfo.PolymorphismOptions is not null ||
                !currentSchema.TryGetProperty("properties", out JsonElement properties) ||
                properties.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            HashSet<string> required = new(StringComparer.Ordinal);
            if (currentSchema.TryGetProperty("required", out JsonElement requiredNames) && requiredNames.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement name in requiredNames.EnumerateArray())
                {
                    if (name.ValueKind == JsonValueKind.String && name.GetString() is { } value)
                    {
                        required.Add(value);
                    }
                }
            }

            Dictionary<string, JsonElement> propertySchemas = new(StringComparer.Ordinal);
            foreach (JsonProperty property in properties.EnumerateObject())
            {
                propertySchemas[property.Name] = property.Value;
            }

            plan.Kind = PlanKind.Object;
            foreach (JsonPropertyInfo property in typeInfo.Properties)
            {
                if (property.IsExtensionData || !propertySchemas.TryGetValue(property.Name, out JsonElement propertySchema))
                {
                    continue;
                }

                bool customConverter = property.CustomConverter is not null ||
                    (property.AttributeProvider is ICustomAttributeProvider attributes &&
                        attributes.IsDefined(typeof(JsonConverterAttribute), true));
                bool addNullWhenMissing = !customConverter &&
                    required.Contains(property.Name) &&
                    AllowsNull(propertySchema, root) &&
                    CanOverrideNullOmission(property, options);

                PlanNode? child = null;
                if (!customConverter && property.PropertyType != typeof(object) && property.Get is not null)
                {
                    child = GetOrCreatePlan(property.PropertyType, propertySchema, root, depth + 1);
                }

                PropertyPlan propertyPlan = new(property.Name, addNullWhenMissing, child);
                plan.Properties.Add(propertyPlan);
                plan.PropertiesByName[property.Name] = propertyPlan;
            }
        }

        return rootPlan;

        PlanNode GetOrCreatePlan(Type currentType, JsonElement currentSchema, JsonElement root, int depth)
        {
            PlanNode plan = new();
            if (depth >= maxDepth || currentSchema.ValueKind != JsonValueKind.Object)
            {
                return plan;
            }

            if (!TryResolveSchema(ref currentSchema, ref root) ||
                currentSchema.ValueKind != JsonValueKind.Object || HasComposition(currentSchema))
            {
                return plan;
            }

            JsonTypeInfo declaredTypeInfo = options.GetTypeInfo(currentType);
            if (declaredTypeInfo.Converter.GetType().Assembly != typeof(JsonSerializer).Assembly)
            {
                return plan;
            }

            currentType = Nullable.GetUnderlyingType(currentType) ?? currentType;
            if (nodes.TryGetValue((currentType, currentSchema, root), out PlanNode? existing))
            {
                return existing;
            }

            nodes.Add((currentType, currentSchema, root), plan);
            JsonTypeInfo typeInfo = currentType == declaredTypeInfo.Type ? declaredTypeInfo : options.GetTypeInfo(currentType);
            if (typeInfo.Converter.GetType().Assembly == typeof(JsonSerializer).Assembly)
            {
                pending.Enqueue((plan, typeInfo, currentSchema, root, depth));
            }

            return plan;
        }
    }

    private static bool HasRequiredNulls(PlanNode root)
    {
        List<PlanNode> plans = [];
        CollectPlans(root, new(), plans);
        Dictionary<PlanNode, List<PlanNode>> parents = new();
        Queue<PlanNode> pending = new();

        foreach (PlanNode plan in plans)
        {
            plan.HasRequiredNulls = plan.Properties.Any(static property => property.AddNullWhenMissing);
            if (plan.HasRequiredNulls)
            {
                pending.Enqueue(plan);
            }

            if (plan.Element is { } element)
            {
                AddParent(parents, element, plan);
            }

            foreach (PropertyPlan property in plan.Properties)
            {
                if (property.Child is { } child)
                {
                    AddParent(parents, child, plan);
                }
            }
        }

        while (pending.Count > 0)
        {
            PlanNode child = pending.Dequeue();
            if (parents.TryGetValue(child, out List<PlanNode>? dependents))
            {
                foreach (PlanNode parent in dependents)
                {
                    if (!parent.HasRequiredNulls)
                    {
                        parent.HasRequiredNulls = true;
                        pending.Enqueue(parent);
                    }
                }
            }
        }

        return root.HasRequiredNulls;
    }

    private static void AddParent(Dictionary<PlanNode, List<PlanNode>> parents, PlanNode child, PlanNode parent)
    {
        if (!parents.TryGetValue(child, out List<PlanNode>? dependents))
        {
            parents.Add(child, dependents = []);
        }

        dependents.Add(parent);
    }

    private static void CollectPlans(PlanNode plan, HashSet<PlanNode> visited, List<PlanNode> plans)
    {
        Stack<PlanNode> pending = new();
        pending.Push(plan);
        while (pending.Count > 0)
        {
            PlanNode current = pending.Pop();
            if (!visited.Add(current))
            {
                continue;
            }

            plans.Add(current);
            if (current.Element is { } element)
            {
                pending.Push(element);
            }

            foreach (PropertyPlan property in current.Properties)
            {
                if (property.Child is { } child)
                {
                    pending.Push(child);
                }
            }
        }
    }

    private bool ContainsMissing(PlanNode plan, JsonElement value, int depth)
    {
        Stack<TraversalFrame> pending = new();
        pending.Push(new(plan, value, depth));
        while (pending.Count > 0)
        {
            TraversalFrame current = pending.Pop();
            if (current.Depth >= _maxRecoveryDepth || !current.Plan.HasRequiredNulls)
            {
                continue;
            }

            if (current.Plan.Kind == PlanKind.Object && current.Value.ValueKind == JsonValueKind.Object)
            {
                Dictionary<string, SerializedProperty> values = GetProperties(current.Value);
                foreach (PropertyPlan property in current.Plan.Properties)
                {
                    if (!values.TryGetValue(property.Name, out SerializedProperty childValue))
                    {
                        if (property.AddNullWhenMissing)
                        {
                            return true;
                        }
                    }
                    else if (!childValue.IsDuplicate &&
                        property.Child is { } child &&
                        childValue.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    {
                        pending.Push(new(child, childValue.Value, current.Depth + 1));
                    }
                }
            }
            else if (current.Plan.Kind == PlanKind.Array && current.Plan.Element is { } element &&
                current.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in current.Value.EnumerateArray())
                {
                    if (item.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    {
                        pending.Push(new(element, item, current.Depth + 1));
                    }
                }
            }
            else if (current.Plan.Kind == PlanKind.Dictionary && current.Plan.Element is { } dictionaryElement &&
                current.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty item in current.Value.EnumerateObject())
                {
                    if (item.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    {
                        pending.Push(new(dictionaryElement, item.Value, current.Depth + 1));
                    }
                }
            }
        }

        return false;
    }

    private void WritePatched(PlanNode plan, JsonElement value, Utf8JsonWriter writer, int depth)
    {
        Stack<WriteAction> pending = new();
        pending.Push(new(WriteActionKind.Value, plan, value, depth, null, default));
        while (pending.Count > 0)
        {
            WriteAction action = pending.Pop();
            switch (action.Kind)
            {
                case WriteActionKind.EndObject:
                    writer.WriteEndObject();
                    continue;
                case WriteActionKind.EndArray:
                    writer.WriteEndArray();
                    continue;
                case WriteActionKind.NullProperty:
                    writer.WriteNull(action.PropertyName!);
                    continue;
                case WriteActionKind.Property:
                    writer.WritePropertyName(action.Property.Name);
                    action.Property.Value.WriteTo(writer);
                    continue;
            }

            if (action.PropertyName is not null)
            {
                writer.WritePropertyName(action.PropertyName);
            }

            PlanNode currentPlan = action.Plan!;
            if (action.Depth >= _maxRecoveryDepth || !currentPlan.HasRequiredNulls)
            {
                action.Value.WriteTo(writer);
            }
            else if (currentPlan.Kind == PlanKind.Object && action.Value.ValueKind == JsonValueKind.Object)
            {
                Dictionary<string, SerializedProperty> values = GetProperties(action.Value);
                writer.WriteStartObject();
                pending.Push(new(WriteActionKind.EndObject, null, default, 0, null, default));

                for (int i = currentPlan.Properties.Count - 1; i >= 0; i--)
                {
                    PropertyPlan property = currentPlan.Properties[i];
                    if (property.AddNullWhenMissing && !values.ContainsKey(property.Name))
                    {
                        pending.Push(new(WriteActionKind.NullProperty, null, default, 0, property.Name, default));
                    }
                }

                JsonProperty[] properties = action.Value.EnumerateObject().ToArray();
                for (int i = properties.Length - 1; i >= 0; i--)
                {
                    JsonProperty property = properties[i];
                    if (currentPlan.PropertiesByName.TryGetValue(property.Name, out PropertyPlan? propertyPlan) &&
                        values.TryGetValue(property.Name, out SerializedProperty childValue) &&
                        !childValue.IsDuplicate &&
                        propertyPlan.Child is { } child &&
                        property.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    {
                        pending.Push(new(WriteActionKind.Value, child, property.Value, action.Depth + 1, property.Name, default));
                    }
                    else
                    {
                        pending.Push(new(WriteActionKind.Property, null, default, 0, null, property));
                    }
                }
            }
            else if (currentPlan.Kind == PlanKind.Array && currentPlan.Element is { } element &&
                action.Value.ValueKind == JsonValueKind.Array)
            {
                JsonElement[] items = action.Value.EnumerateArray().ToArray();
                writer.WriteStartArray();
                pending.Push(new(WriteActionKind.EndArray, null, default, 0, null, default));
                for (int i = items.Length - 1; i >= 0; i--)
                {
                    pending.Push(new(WriteActionKind.Value, element, items[i], action.Depth + 1, null, default));
                }
            }
            else if (currentPlan.Kind == PlanKind.Dictionary && currentPlan.Element is { } dictionaryElement &&
                action.Value.ValueKind == JsonValueKind.Object)
            {
                JsonProperty[] properties = action.Value.EnumerateObject().ToArray();
                writer.WriteStartObject();
                pending.Push(new(WriteActionKind.EndObject, null, default, 0, null, default));
                for (int i = properties.Length - 1; i >= 0; i--)
                {
                    JsonProperty property = properties[i];
                    pending.Push(new(WriteActionKind.Value, dictionaryElement, property.Value, action.Depth + 1, property.Name, default));
                }
            }
            else
            {
                action.Value.WriteTo(writer);
            }
        }
    }

    private static Dictionary<string, SerializedProperty> GetProperties(JsonElement value)
    {
        Dictionary<string, SerializedProperty> properties = new(StringComparer.Ordinal);
        foreach (JsonProperty property in value.EnumerateObject())
        {
            if (properties.TryGetValue(property.Name, out SerializedProperty existing))
            {
                properties[property.Name] = existing with { IsDuplicate = true };
            }
            else
            {
                properties.Add(property.Name, new(property.Value, IsDuplicate: false));
            }
        }

        return properties;
    }

    private static bool CanOverrideNullOmission(JsonPropertyInfo property, JsonSerializerOptions options)
    {
        return HasDefaultSerializationBehavior(property, options) &&
            options.GetTypeInfo(property.PropertyType).Converter.GetType().Assembly == typeof(JsonSerializer).Assembly;
    }

    private static bool HasDefaultSerializationBehavior(JsonPropertyInfo property, JsonSerializerOptions options)
    {
        bool ignoreReadOnly = false;
        if (property.Set is null)
        {
            bool ignoreReadOnlyMember = property.AttributeProvider switch
            {
                FieldInfo => options.IgnoreReadOnlyFields,
                PropertyInfo => options.IgnoreReadOnlyProperties,
                // Custom or source-generated metadata may not identify the member.
                _ => options.IgnoreReadOnlyFields || options.IgnoreReadOnlyProperties,
            };
            if (ignoreReadOnlyMember)
            {
                JsonTypeInfoKind propertyKind = options.GetTypeInfo(property.PropertyType).Kind;
                ignoreReadOnly = propertyKind is not (JsonTypeInfoKind.Enumerable or JsonTypeInfoKind.Dictionary);
            }
        }

        return !(property.Get is null || property.ShouldSerialize is not null || property.CustomConverter is not null ||
            property.IsExtensionData ||
            ignoreReadOnly ||
            (options.RespectNullableAnnotations && !property.IsGetNullable) ||
            (property.AttributeProvider is ICustomAttributeProvider attributes &&
                (attributes.IsDefined(typeof(JsonIgnoreAttribute), true) ||
                 attributes.IsDefined(typeof(JsonConverterAttribute), true))));
    }

    private static bool AllowsNull(JsonElement schema, JsonElement root)
    {
        if (!TryResolveSchema(ref schema, ref root))
        {
            return false;
        }

        if (schema.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return schema.ValueKind == JsonValueKind.True;
        }

        if (HasComposition(schema) || schema.TryGetProperty("const", out JsonElement constant) &&
            constant.ValueKind != JsonValueKind.Null)
        {
            return false;
        }

        bool typeAllowsNull = !schema.TryGetProperty("type", out JsonElement type) ||
            type.ValueKind == JsonValueKind.Array && type.EnumerateArray().Any(static value => value.ValueKind == JsonValueKind.String && value.ValueEquals("null")) ||
            type.ValueKind == JsonValueKind.String && type.ValueEquals("null");
        if (!typeAllowsNull)
        {
            return false;
        }

        if (constant.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (!schema.TryGetProperty("enum", out JsonElement enumValues))
        {
            return true;
        }

        return enumValues.ValueKind == JsonValueKind.Array &&
            enumValues.EnumerateArray().Any(static value => value.ValueKind == JsonValueKind.Null);
    }

    private static bool TryResolveSchema(ref JsonElement schema, ref JsonElement root)
    {
        HashSet<(JsonElement Schema, JsonElement Root)>? visited = null;
        while (true)
        {
            if (schema.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return true;
            }

            if (schema.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (schema.TryGetProperty("$id", out _))
            {
                root = schema;
            }

            if (!schema.TryGetProperty("$ref", out JsonElement reference))
            {
                return true;
            }

            foreach (JsonProperty property in schema.EnumerateObject())
            {
                if (property.Name is not ("$ref" or "$id" or "description" or "title" or "default"))
                {
                    return false;
                }
            }

            visited ??= [];
            if (!visited.Add((schema, root)) ||
                reference.ValueKind != JsonValueKind.String ||
                !TryResolveReference(root, reference.GetString(), out schema))
            {
                return false;
            }
        }
    }

    private static bool HasComposition(JsonElement schema) =>
        schema.TryGetProperty("not", out _) || schema.TryGetProperty("allOf", out _) ||
        schema.TryGetProperty("anyOf", out _) || schema.TryGetProperty("oneOf", out _) ||
        schema.TryGetProperty("if", out _) || schema.TryGetProperty("dependentSchemas", out _) ||
        schema.TryGetProperty("patternProperties", out _) || schema.TryGetProperty("$dynamicRef", out _) ||
        schema.TryGetProperty("$recursiveRef", out _);

    private static bool TryResolveReference(JsonElement root, string? reference, out JsonElement resolved)
    {
        resolved = root;
        if (reference is null)
        {
            return false;
        }

        if (reference is "" or "#")
        {
            return true;
        }

        if (!reference.StartsWith("#", StringComparison.Ordinal))
        {
            return false;
        }

        string pointer;
        try
        {
            pointer = Uri.UnescapeDataString(reference.Substring(1));
        }
        catch (UriFormatException)
        {
            return false;
        }

        if (pointer.Length == 0)
        {
            return true;
        }

        if (!pointer.StartsWith("/", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (string part in pointer.Substring(1).Split('/'))
        {
            string name = part.Replace("~1", "/").Replace("~0", "~");
            if (resolved.ValueKind != JsonValueKind.Object || !resolved.TryGetProperty(name, out resolved))
            {
                return false;
            }
        }

        return true;
    }

    private enum PlanKind
    {
        None,
        Object,
        Array,
        Dictionary,
    }

    private enum WriteActionKind
    {
        Value,
        Property,
        EndObject,
        EndArray,
        NullProperty,
    }

    private sealed class PlanNode
    {
        internal PlanKind Kind { get; set; }
        internal bool HasRequiredNulls { get; set; }
        internal List<PropertyPlan> Properties { get; } = [];
        internal Dictionary<string, PropertyPlan> PropertiesByName { get; } = new(StringComparer.Ordinal);
        internal PlanNode? Element { get; set; }
    }

    private sealed record PropertyPlan(string Name, bool AddNullWhenMissing, PlanNode? Child);
    private readonly record struct TraversalFrame(PlanNode Plan, JsonElement Value, int Depth);
    private readonly record struct WriteAction(
        WriteActionKind Kind, PlanNode? Plan, JsonElement Value, int Depth, string? PropertyName, JsonProperty Property);
    private readonly record struct SerializedProperty(JsonElement Value, bool IsDuplicate);
}
