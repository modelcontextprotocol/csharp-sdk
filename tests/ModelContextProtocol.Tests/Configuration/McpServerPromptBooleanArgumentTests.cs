using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Server;

namespace ModelContextProtocol.Tests.Configuration;

public class McpServerPromptBooleanArgumentTests : ClientServerTestBase
{
    public McpServerPromptBooleanArgumentTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    protected override void ConfigureServices(ServiceCollection services, IMcpServerBuilder mcpServerBuilder)
    {
        mcpServerBuilder.WithPrompts([McpServerPrompt.Create((bool formal) => $"formal={formal}", new() { Name = "greeting" })]);
    }

    [Fact]
    public async Task Binds_Boolean_Argument_Sent_As_String()
    {
        await using McpClient client = await CreateMcpClientForServer();

        var result = await client.GetPromptAsync(
            "greeting",
            new Dictionary<string, object?> { ["formal"] = "TRUE" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("formal=True", Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(Assert.Single(result.Messages).Content).Text);
    }

    [Fact]
    public async Task Returns_Invalid_Params_For_Invalid_Boolean_Argument()
    {
        await using McpClient client = await CreateMcpClientForServer();

        var e = await Assert.ThrowsAsync<McpProtocolException>(async () => await client.GetPromptAsync(
            "greeting",
            new Dictionary<string, object?> { ["formal"] = "yes" },
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(McpErrorCode.InvalidParams, e.ErrorCode);
        Assert.Contains("'formal'", e.Message);
    }

    [Fact]
    public async Task Returns_Invalid_Params_For_Missing_Boolean_Argument()
    {
        await using McpClient client = await CreateMcpClientForServer();

        var e = await Assert.ThrowsAsync<McpProtocolException>(async () => await client.GetPromptAsync(
            "greeting",
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(McpErrorCode.InvalidParams, e.ErrorCode);
        Assert.Contains("'formal'", e.Message);
    }
}
