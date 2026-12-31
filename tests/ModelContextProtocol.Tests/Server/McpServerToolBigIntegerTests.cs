using Microsoft.Extensions.AI;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace ModelContextProtocol.Tests.Server;

public partial class McpServerToolTests
{
    private static readonly BigInteger s_bigValue = BigInteger.Parse("123456789012345678901234567890");

    [Fact]
    public async Task BigIntegerReturn_ProducesIntegerSchemaAndExactValue()
    {
        McpServerTool tool = McpServerTool.Create(() => s_bigValue, CreateBigIntegerToolOptions());

        var result = await tool.InvokeAsync(CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        AssertJsonEqual("""{"type":"integer"}""", tool.ProtocolTool.OutputSchema);
        Assert.NotNull(result.StructuredContent);
        Assert.Equal("123456789012345678901234567890", result.StructuredContent.Value.GetRawText());
        Assert.Equal("123456789012345678901234567890", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema!.Value, result.StructuredContent);
    }

    [Fact]
    public async Task NullableBigIntegerReturn_ProducesNullableIntegerSchema()
    {
        McpServerTool tool = McpServerTool.Create(() => (BigInteger?)s_bigValue, CreateBigIntegerToolOptions());

        var result = await tool.InvokeAsync(CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        AssertJsonEqual("""{"type":["integer","null"]}""", tool.ProtocolTool.OutputSchema);
        Assert.Equal("123456789012345678901234567890", result.StructuredContent!.Value.GetRawText());
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema!.Value, result.StructuredContent);
    }

    [Fact]
    public void BigIntegerParameters_ProduceIntegerSchemas()
    {
        McpServerTool tool = McpServerTool.Create(
            (BigInteger value, BigInteger? maybe, BigInteger[] many, List<BigInteger?> sparse, Dictionary<string, BigInteger> byName) => value,
            CreateBigIntegerToolOptions());

        JsonElement properties = tool.ProtocolTool.InputSchema.GetProperty("properties");
        AssertJsonEqual("""{"type":"integer"}""", properties.GetProperty("value"));
        AssertJsonEqual("""{"type":["integer","null"]}""", properties.GetProperty("maybe"));
        AssertJsonEqual("""{"type":"array","items":{"type":"integer"}}""", properties.GetProperty("many"));
        AssertJsonEqual("""{"type":"array","items":{"type":["integer","null"]}}""", properties.GetProperty("sparse"));
        AssertJsonEqual("""{"type":"object","additionalProperties":{"type":"integer"}}""", properties.GetProperty("byName"));
    }

    [Fact]
    public async Task BigIntegerProperties_ProduceIntegerSchemasAndExactValues()
    {
        McpServerTool tool = McpServerTool.Create(
            () => new BigIntegerResult(s_bigValue, null, [1, s_bigValue]),
            CreateBigIntegerToolOptions());

        var result = await tool.InvokeAsync(CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        JsonElement properties = tool.ProtocolTool.OutputSchema!.Value.GetProperty("properties");
        AssertJsonEqual("""{"description":"The exact value.","type":"integer"}""", properties.GetProperty("value"));
        AssertJsonEqual("""{"type":["integer","null"]}""", properties.GetProperty("maybe"));
        AssertJsonEqual("""{"type":"array","items":{"type":"integer"}}""", properties.GetProperty("many"));
        AssertJsonEqual(
            """{"value":123456789012345678901234567890,"maybe":null,"many":[1,123456789012345678901234567890]}""",
            result.StructuredContent);
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema.Value, result.StructuredContent);
    }

    [Fact]
    public async Task BigIntegerArguments_AcceptNumbersAndNumericStrings()
    {
        McpServerTool tool = McpServerTool.Create(
            (BigInteger value, BigInteger? maybe, BigInteger[] many) => value + (maybe ?? 0) + many.Aggregate(BigInteger.Zero, BigInteger.Add),
            CreateBigIntegerToolOptions());

        var request = CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion);
        request.Params = new CallToolRequestParams
        {
            Name = "tool",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["value"] = JsonElement.Parse("123456789012345678901234567890"),
                ["maybe"] = JsonElement.Parse("\"-90\""),
                ["many"] = JsonElement.Parse("""[1, "2", 99999999999999999999]"""),
            },
        };

        var result = await tool.InvokeAsync(request, TestContext.Current.CancellationToken);

        Assert.NotEqual(true, result.IsError);
        Assert.Equal("123456789112345678901234567802", result.StructuredContent!.Value.GetRawText());
    }

    [Fact]
    public void BigIntegerSchema_PreservesCustomSchemaTransform()
    {
        var schemaCreateOptions = new AIJsonSchemaCreateOptions
        {
            TransformSchemaNode = (context, schema) =>
            {
                if (context.Path.IsEmpty && schema is JsonObject schemaObject)
                {
                    schemaObject["x-custom"] = true;
                }

                return schema;
            },
        };

        McpServerToolCreateOptions options = CreateBigIntegerToolOptions();
        options.SchemaCreateOptions = schemaCreateOptions;
        McpServerTool tool = McpServerTool.Create((BigInteger value) => value, options);

        AssertJsonEqual("""{"type":"integer","x-custom":true}""", tool.ProtocolTool.OutputSchema);
        AssertJsonEqual("""{"type":"integer","x-custom":true}""", tool.ProtocolTool.InputSchema.GetProperty("properties").GetProperty("value"));
    }

    // Reflection is disabled for this test project, so lambdas with BigInteger parameters need an explicit
    // reflection resolver layered over the SDK defaults, as an application with reflection enabled gets by default.
    private static McpServerToolCreateOptions CreateBigIntegerToolOptions()
    {
        JsonSerializerOptions serializerOptions = new(McpJsonUtilities.DefaultOptions);
        serializerOptions.TypeInfoResolverChain.Add(new DefaultJsonTypeInfoResolver());
        return new() { Name = "tool", UseStructuredContent = true, SerializerOptions = serializerOptions };
    }

    private static void AssertJsonEqual(string expected, JsonElement? actual)
    {
        Assert.NotNull(actual);
        Assert.True(
            JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual.Value.GetRawText())),
            $"Expected: {expected}{Environment.NewLine}Actual:   {actual.Value.GetRawText()}");
    }

    public sealed record BigIntegerResult(
        [property: Description("The exact value.")] BigInteger Value,
        BigInteger? Maybe,
        List<BigInteger> Many);
}
