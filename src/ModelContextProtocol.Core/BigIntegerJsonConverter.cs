using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ModelContextProtocol;

internal sealed class BigIntegerJsonConverter : JsonConverter<BigInteger>
{
    public override BigInteger Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string? text;
        if (reader.TokenType == JsonTokenType.Number)
        {
            using JsonDocument number = JsonDocument.ParseValue(ref reader);
            text = number.RootElement.GetRawText();
        }
        else if (reader.TokenType == JsonTokenType.String &&
            (options.NumberHandling & JsonNumberHandling.AllowReadingFromString) != 0)
        {
            text = reader.GetString();
        }
        else
        {
            throw new JsonException("Expected a JSON integer.");
        }

        return BigInteger.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out BigInteger value)
            ? value
            : throw new JsonException("Expected a JSON integer.");
    }

    public override void Write(Utf8JsonWriter writer, BigInteger value, JsonSerializerOptions options)
    {
        writer.WriteRawValue(value.ToString(CultureInfo.InvariantCulture));
    }
}
