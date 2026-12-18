using System.Buffers;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ModelContextProtocol.Protocol;

/// <summary>
/// Converts between a JSON base64 string and the UTF-8 bytes of that base64 text.
/// </summary>
/// <remarks>
/// The default converter for <see cref="ReadOnlyMemory{T}"/> of <see cref="byte"/> base64-encodes and decodes the bytes,
/// which is wrong for properties that already hold base64 text.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class Base64Utf8Converter : JsonConverter<ReadOnlyMemory<byte>>
{
    /// <inheritdoc/>
    public override ReadOnlyMemory<byte> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("Expected a base64 string.");
        }

        if (reader.ValueIsEscaped)
        {
            return EncodingUtilities.EncodeToBase64Utf8(reader.GetBytesFromBase64());
        }

        return reader.HasValueSequence ? reader.ValueSequence.ToArray() : reader.ValueSpan.ToArray();
    }

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, ReadOnlyMemory<byte> value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.Span);
}
