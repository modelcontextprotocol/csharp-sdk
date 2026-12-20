using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// Finds the objects in a tool call's arguments at <c>x-mcp-file</c> positions: a top-level property whose schema has
/// the keyword, or the items of a top-level array property whose <c>items</c> schema has it. Any other placement, such
/// as a union branch, a nested object or a <c>$ref</c>, is not a file position.
/// </summary>
internal static class FileSchemaPositions
{
    /// <summary>Returns the argument objects at <c>x-mcp-file</c> positions, compared by reference.</summary>
    public static HashSet<JsonObject> Find(JsonObject schema, JsonObject arguments)
    {
        var result = new HashSet<JsonObject>(ReferenceComparer.Instance);
        if (schema["properties"] is not JsonObject properties)
        {
            return result;
        }

        foreach (var argument in arguments)
        {
            if (properties[argument.Key] is not JsonObject property)
            {
                continue;
            }

            if (IsFileSchema(property))
            {
                if (argument.Value is JsonObject file)
                {
                    result.Add(file);
                }
            }
            else if (property["items"] is JsonObject items && IsFileSchema(items) && argument.Value is JsonArray array)
            {
                foreach (var item in array)
                {
                    if (item is JsonObject file)
                    {
                        result.Add(file);
                    }
                }
            }
        }

        return result;
    }

    private static bool IsFileSchema(JsonObject schema) => schema[McpFiles.SchemaKeyword] is JsonObject;

    private sealed class ReferenceComparer : IEqualityComparer<JsonObject>
    {
        public static ReferenceComparer Instance { get; } = new();

        public bool Equals(JsonObject? x, JsonObject? y) => ReferenceEquals(x, y);

        public int GetHashCode(JsonObject obj) => RuntimeHelpers.GetHashCode(obj);
    }
}
