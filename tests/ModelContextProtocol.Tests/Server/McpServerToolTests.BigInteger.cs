using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Moq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace ModelContextProtocol.Tests.Server;

public partial class McpServerToolTests
{
    [Fact]
    public async Task BigIntegerResultPreservesItsNumericValue()
    {
        var value = BigInteger.Parse("354224848179261915075");
        var tool = McpServerTool.Create(() => value);
        var server = new Mock<McpServer>();
        var result = await tool.InvokeAsync(
            new RequestContext<CallToolRequestParams>(
                server.Object, CreateTestJsonRpcRequest(), new() { Name = tool.ProtocolTool.Name }),
            TestContext.Current.CancellationToken);

        Assert.Equal(value.ToString(), Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    [Theory]
    [InlineData("354224848179261915075")]
    [InlineData("\"-354224848179261915075\"")]
    public async Task BigIntegerToolBindsArgumentsAndReturnsAnInteger(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        var tool = McpServerTool.Create((BigInteger value) => value, new() { UseStructuredContent = true });
        var server = new Mock<McpServer>();

        Assert.Equal("integer", tool.ProtocolTool.InputSchema.GetProperty("properties").GetProperty("value").GetProperty("type").GetString());
        Assert.Equal("integer", tool.ProtocolTool.OutputSchema!.Value.GetProperty("type").GetString());
        var result = await tool.InvokeAsync(
            new RequestContext<CallToolRequestParams>(
                server.Object, CreateTestJsonRpcRequest(), new()
                {
                    Name = tool.ProtocolTool.Name,
                    Arguments = new Dictionary<string, JsonElement> { ["value"] = document.RootElement },
                }),
            TestContext.Current.CancellationToken);

        string expected = json.Trim('"');
        Assert.Equal(expected, Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        Assert.Equal(expected, result.StructuredContent!.Value.GetProperty("result").GetRawText());
    }

    [Theory]
    [InlineData("354224848179261915075", "354224848179261915075")]
    [InlineData("null", "was null")]
    public async Task NullableBigIntegerParameterGetsTheIntegerSchemaAndBindsNull(string json, string expected)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        var tool = McpServerTool.Create(
            (BigInteger? value) => value?.ToString() ?? "was null",
            new() { UseStructuredContent = true });
        var server = new Mock<McpServer>();

        var type = tool.ProtocolTool.InputSchema.GetProperty("properties").GetProperty("value").GetProperty("type");
        Assert.Collection(type.EnumerateArray(),
            item => Assert.Equal("integer", item.GetString()),
            item => Assert.Equal("null", item.GetString()));
        var result = await tool.InvokeAsync(
            new RequestContext<CallToolRequestParams>(
                server.Object, CreateTestJsonRpcRequest(), new()
                {
                    Name = tool.ProtocolTool.Name,
                    Arguments = new Dictionary<string, JsonElement> { ["value"] = document.RootElement },
                }),
            TestContext.Current.CancellationToken);

        Assert.Equal(expected, Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    [Fact]
    public async Task NullableBigIntegerRespectsACustomNullableConverter()
    {
        var options = new JsonSerializerOptions(McpJsonUtilities.DefaultOptions);
        options.Converters.Insert(0, new NullableStringConverter());
        var tool = McpServerTool.Create(
            (BigInteger? value) => value?.ToString() ?? "was null",
            new() { SerializerOptions = options });

        var parameter = tool.ProtocolTool.InputSchema.GetProperty("properties").GetProperty("value");
        Assert.Equal(JsonValueKind.True, parameter.ValueKind);

        using JsonDocument document = JsonDocument.Parse("\"42\"");
        var result = await tool.InvokeAsync(
            new RequestContext<CallToolRequestParams>(
                new Mock<McpServer>().Object, CreateTestJsonRpcRequest(), new()
                {
                    Name = tool.ProtocolTool.Name,
                    Arguments = new Dictionary<string, JsonElement> { ["value"] = document.RootElement },
                }),
            TestContext.Current.CancellationToken);
        Assert.Equal("42", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    private sealed class NullableStringConverter : JsonConverter<BigInteger?>
    {
        public override BigInteger? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            BigInteger.Parse(reader.GetString()!, System.Globalization.CultureInfo.InvariantCulture);

        public override void Write(Utf8JsonWriter writer, BigInteger? value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value?.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task BigIntegerKeepsTheIntegerSchemaWithTheCallersOwnSchemaOptions()
    {
        // A caller's transform runs first, so it sees the permissive `true` the exporter gives a
        // type a custom converter owns; the integer schema is then applied on top of its result.
        JsonNode? seenByCaller = null;
        Type? seenType = null;
        var tool = McpServerTool.Create(
            (BigInteger value) => value,
            new()
            {
                UseStructuredContent = true,
                SchemaCreateOptions = new()
                {
                    TransformSchemaNode = (context, schema) =>
                    {
                        seenType = context.TypeInfo.Type;
                        seenByCaller = schema;
                        return schema;
                    },
                },
            });

        var parameter = tool.ProtocolTool.InputSchema.GetProperty("properties").GetProperty("value");
        Assert.Equal(typeof(BigInteger), seenType);
        Assert.NotNull(seenByCaller);
        Assert.Equal("integer", parameter.GetProperty("type").GetString());
    }

    [Fact]
    public async Task BigIntegerLeavesTheSchemaAloneWhenTheSerializerHasNoBigIntegerConverter()
    {
        // A serializer without the converter does not write the wire format the integer schema
        // describes, so the schema must not claim it: the type keeps the shape the exporter gives
        // a struct it can introspect, which is an object of its properties.
        var tool = McpServerTool.Create(
            (BigInteger value) => value,
            new()
            {
                UseStructuredContent = true,
                SerializerOptions = new JsonSerializerOptions
                {
                    TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
                },
            });

        var parameter = tool.ProtocolTool.InputSchema.GetProperty("properties").GetProperty("value");
        Assert.Equal("object", parameter.GetProperty("type").GetString());
        Assert.True(parameter.GetProperty("properties").TryGetProperty("IsPowerOfTwo", out _));
    }
}
