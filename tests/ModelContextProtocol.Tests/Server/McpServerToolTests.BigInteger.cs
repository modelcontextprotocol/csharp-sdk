using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Moq;
using System.Numerics;
using System.Text.Json;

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
}
