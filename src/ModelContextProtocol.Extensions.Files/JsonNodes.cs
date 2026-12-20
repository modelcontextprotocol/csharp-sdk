using System.Text.Json.Nodes;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>Reads values from untyped JSON, as targets and arguments arrive.</summary>
internal static class JsonNodes
{
    public static string? AsString(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    /// <summary>
    /// Whether no member name appears twice in <paramref name="obj"/> itself. A parsed <see cref="JsonObject"/> finds a
    /// duplicate only when it is first read, and then throws <see cref="ArgumentException"/>.
    /// </summary>
    public static bool HasUniqueMembers(JsonObject obj)
    {
        try
        {
            _ = obj.Count;
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Reads a JSON integer (<c>3</c> or <c>3.0</c>), whatever CLR type the node holds.</summary>
    public static bool TryGetInteger(JsonNode? node, out long value)
    {
        value = 0;
        if (node is not JsonValue number)
        {
            return false;
        }

        if (number.TryGetValue(out long l))
        {
            value = l;
            return true;
        }

        if (number.TryGetValue(out int i))
        {
            value = i;
            return true;
        }

        if (number.TryGetValue(out decimal d) && d == decimal.Truncate(d) && d is >= long.MinValue and <= long.MaxValue)
        {
            value = (long)d;
            return true;
        }

        if (number.TryGetValue(out double f) && f == Math.Floor(f) && f is >= -9.2e18 and <= 9.2e18)
        {
            value = (long)f;
            return true;
        }

        return false;
    }
}
