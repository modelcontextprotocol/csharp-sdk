using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>Source-generated JSON metadata for the MCP Files extension types.</summary>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FileInput))]
[JsonSerializable(typeof(FileInput[]))]
[JsonSerializable(typeof(List<FileInput>))]
[JsonSerializable(typeof(IList<FileInput>))]
[JsonSerializable(typeof(IReadOnlyList<FileInput>))]
[JsonSerializable(typeof(IMcpFile))]
[JsonSerializable(typeof(IMcpFile[]))]
[JsonSerializable(typeof(List<IMcpFile>))]
[JsonSerializable(typeof(IList<IMcpFile>))]
[JsonSerializable(typeof(IReadOnlyList<IMcpFile>))]
[JsonSerializable(typeof(UploadRequestMeta))]
[JsonSerializable(typeof(ResultFilesMeta))]
[JsonSerializable(typeof(DownloadTarget))]
[JsonSerializable(typeof(IDictionary<string, string>))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonElement))]
public sealed partial class McpFilesJsonContext : JsonSerializerContext;

/// <summary>
/// Reads a file size, a JSON Schema integer, into a <see cref="long"/>: <c>3</c> and <c>3.0</c> are the same value.
/// </summary>
/// <remarks>
/// Public because the <see cref="JsonConverterAttribute"/> on <see cref="FileInput.Size"/> and
/// <see cref="DownloadTarget.Size"/> is honored by an application's own source-generated serializer context only
/// when the converter type is accessible to it; an internal converter would be silently ignored there.
/// </remarks>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public sealed class FileSizeJsonConverter : JsonConverter<long>
{
    /// <inheritdoc/>
    public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetDecimal(out var value) &&
            value == decimal.Truncate(value) && value is >= long.MinValue and <= long.MaxValue)
        {
            return (long)value;
        }

        throw new JsonException("Expected an integer.");
    }

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options) => writer.WriteNumberValue(value);
}
