using System.Text;
using System.Text.Json;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// Hashes tool arguments so that values equal under JSON Schema instance equality hash the same: object members are
/// sorted by name, strings are compared after unescaping, and numbers by value (<c>1</c>, <c>1.0</c> and <c>10e-1</c>
/// are one value) at any precision.
/// </summary>
/// <remarks>
/// The hashed form is a tagged, length-prefixed encoding, not JSON, so that no two different values share it. A value
/// that cannot be unescaped (for example a lone surrogate) is hashed in its raw spelling instead; the retry then has
/// to repeat that spelling, which a client that echoes its arguments does.
/// </remarks>
internal static class CanonicalJson
{
    public static string Hash(IDictionary<string, JsonElement>? arguments)
    {
        using var buffer = new MemoryStream();
        var entries = (arguments ?? new Dictionary<string, JsonElement>()).OrderBy(a => a.Key, StringComparer.Ordinal).ToList();
        WriteTag(buffer, 'o', entries.Count);
        foreach (var argument in entries)
        {
            WriteString(buffer, argument.Key);
            Write(buffer, argument.Value);
        }

        return McpFiles.Base64Url(CryptoHelpers.Sha256(buffer.ToArray()));
    }

    private static void Write(MemoryStream buffer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                List<(string Name, JsonElement Value)> members;
                try
                {
                    members = [.. value.EnumerateObject().Select(p => (p.Name, p.Value)).OrderBy(p => p.Name, StringComparer.Ordinal)];
                }
                catch (InvalidOperationException)
                {
                    WriteRaw(buffer, value);
                    break;
                }

                WriteTag(buffer, 'o', members.Count);
                foreach (var (name, member) in members)
                {
                    WriteString(buffer, name);
                    Write(buffer, member);
                }

                break;
            case JsonValueKind.Array:
                WriteTag(buffer, 'a', value.GetArrayLength());
                foreach (var item in value.EnumerateArray())
                {
                    Write(buffer, item);
                }

                break;
            case JsonValueKind.String:
                string text;
                try
                {
                    text = value.GetString()!;
                }
                catch (InvalidOperationException)
                {
                    WriteRaw(buffer, value);
                    break;
                }

                WriteString(buffer, text);
                break;
            case JsonValueKind.Number when NormalizeNumber(value.GetRawText()) is { } number:
                WriteAscii(buffer, 'n', number);
                break;
            case JsonValueKind.Number:
                WriteRaw(buffer, value);
                break;
            case JsonValueKind.True:
                buffer.WriteByte((byte)'t');
                break;
            case JsonValueKind.False:
                buffer.WriteByte((byte)'f');
                break;
            default:
                buffer.WriteByte((byte)'z');
                break;
        }
    }

    /// <summary>
    /// Writes a JSON number as <c>[-]digits e exponent</c> with no leading or trailing zeros; zero is <c>0</c>.
    /// Returns <see langword="null"/> for an exponent of more than 15 digits, whose raw spelling is hashed instead.
    /// </summary>
    internal static string? NormalizeNumber(string raw)
    {
        var negative = raw.StartsWith("-", StringComparison.Ordinal);
        var body = negative ? raw.Substring(1) : raw;
        var e = body.IndexOfAny(['e', 'E']);
        var mantissa = e < 0 ? body : body.Substring(0, e);
        var exponentText = e < 0 ? "0" : body.Substring(e + 1);
        var dot = mantissa.IndexOf('.');
        var fraction = dot < 0 ? string.Empty : mantissa.Substring(dot + 1);
        var digits = (dot < 0 ? mantissa : mantissa.Substring(0, dot)) + fraction;

        // shift = exponent - fraction length + trailing zeros.
        var trimmed = digits.TrimStart('0');
        if (trimmed.Length == 0)
        {
            return "0";
        }

        // Bounded, so that a long exponent cannot make hashing expensive; the digit counts fit a long as well.
        var exponentDigits = exponentText.TrimStart('+', '-');
        if (exponentDigits.Length > 15)
        {
            return null;
        }

        var significant = trimmed.TrimEnd('0');
        var shift = long.Parse(exponentText.TrimStart('+'), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture)
            - fraction.Length + (trimmed.Length - significant.Length);
        return $"{(negative ? "-" : string.Empty)}{significant}e{shift.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
    }

    private static void WriteString(MemoryStream buffer, string text)
    {
        WriteTag(buffer, 's', text.Length);
        foreach (var c in text)
        {
            // UTF-16 code units, so that even unpaired surrogates stay distinct.
            buffer.WriteByte((byte)(c >> 8));
            buffer.WriteByte((byte)c);
        }
    }

    private static void WriteRaw(MemoryStream buffer, JsonElement value) => WriteAscii(buffer, 'r', value.GetRawText());

    private static void WriteAscii(MemoryStream buffer, char tag, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        WriteTag(buffer, tag, bytes.Length);
        buffer.Write(bytes, 0, bytes.Length);
    }

    private static void WriteTag(MemoryStream buffer, char tag, int length)
    {
        var bytes = Encoding.ASCII.GetBytes($"{tag}{length.ToString(System.Globalization.CultureInfo.InvariantCulture)}:");
        buffer.Write(bytes, 0, bytes.Length);
    }
}
