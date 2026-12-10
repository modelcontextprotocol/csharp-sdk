using ModelContextProtocol.Protocol;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ModelContextProtocol.Tests.Protocol;

public class ConcreteBinaryContentSerializationTests
{
    private static readonly byte[] s_bytes = [0, 1, 2, 255];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConcreteTypes_UseSameWireFormatAsBaseTypes(bool sourceGenerated)
    {
        var options = sourceGenerated ? ConcreteBinaryJsonContext.Default.Options : McpJsonUtilities.DefaultOptions;

        var image = ImageContentBlock.FromBytes(s_bytes, "image/png");
        var audio = AudioContentBlock.FromBytes(s_bytes, "audio/wav");
        var blob = BlobResourceContents.FromBytes(s_bytes, "demo://file", "application/pdf");

        AssertData(JsonSerializer.Serialize(image, options), "data");
        AssertData(JsonSerializer.Serialize(audio, options), "data");
        AssertData(JsonSerializer.Serialize(blob, options), "blob");
    }

    // "AAEC/w==" plain, and with the slash escaped.
    [Theory]
    [InlineData("AAEC/w==", false)]
    [InlineData("AAEC\\/w==", false)]
    [InlineData("AAEC/w==", true)]
    [InlineData("AAEC\\/w==", true)]
    public void ConcreteTypes_DeserializeWireFormat(string wireData, bool sourceGenerated)
    {
        var options = sourceGenerated ? ConcreteBinaryJsonContext.Default.Options : McpJsonUtilities.DefaultOptions;

        var image = JsonSerializer.Deserialize<ImageContentBlock>($$"""{"type":"image","mimeType":"image/png","data":"{{wireData}}"}""", options)!;
        var audio = JsonSerializer.Deserialize<AudioContentBlock>($$"""{"type":"audio","mimeType":"audio/wav","data":"{{wireData}}"}""", options)!;
        var blob = JsonSerializer.Deserialize<BlobResourceContents>($$"""{"uri":"demo://file","blob":"{{wireData}}"}""", options)!;

        Assert.Equal(s_bytes, image.DecodedData.ToArray());
        Assert.Equal(s_bytes, audio.DecodedData.ToArray());
        Assert.Equal(s_bytes, blob.DecodedData.ToArray());
    }

    private static void AssertData(string json, string propertyName)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal("AAEC/w==", document.RootElement.GetProperty(propertyName).GetString());
    }
}

[JsonSerializable(typeof(ImageContentBlock))]
[JsonSerializable(typeof(AudioContentBlock))]
[JsonSerializable(typeof(BlobResourceContents))]
internal partial class ConcreteBinaryJsonContext : JsonSerializerContext;
