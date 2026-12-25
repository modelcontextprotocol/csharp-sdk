using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ModelContextProtocol.Tests.Utils;

namespace ModelContextProtocol.AspNetCore.Tests;

/// <summary>
/// Runs the StdioToHttpBridge sample as a child process between a stdio client and a Streamable HTTP server.
/// The server listens on a real port because the bridge can't reach an in-memory transport.
/// </summary>
public class StdioToHttpBridgeTests(ITestOutputHelper testOutputHelper) : LoggedTest(testOutputHelper)
{
    private const string ApiKey = "test-key";

    [Theory]
    [InlineData(HttpServerSessionMode.Stateful)]
    [InlineData(HttpServerSessionMode.Stateless)]
    public async Task ToolCall_IsForwardedWithApiKey(HttpServerSessionMode sessionMode)
    {
        await using var app = await StartServerAsync(sessionMode, McpServerTool.Create(
            (string message) => $"Echo: {message}", new() { Name = "echo" }));
        await using var client = await ConnectThroughBridgeAsync(app);

        var tool = Assert.Single(await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("echo", tool.Name);

        var result = await client.CallToolAsync(
            "echo",
            new Dictionary<string, object?> { ["message"] = "čćž 🎉" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("Echo: čćž 🎉", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    [Theory]
    [InlineData(HttpServerSessionMode.Stateful)]
    [InlineData(HttpServerSessionMode.Stateless)]
    public async Task Cancellation_ReachesServerWhileToolCallIsInProgress(HttpServerSessionMode sessionMode)
    {
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var app = await StartServerAsync(sessionMode, McpServerTool.Create(
            async (CancellationToken cancellationToken) =>
            {
                using var registration = cancellationToken.Register(() => canceled.TrySetResult());
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }, new() { Name = "wait" }));
        await using var client = await ConnectThroughBridgeAsync(app);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var call = client.CallToolAsync("wait", cancellationToken: cts.Token).AsTask();
        await started.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        await canceled.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Elicitation_CompletesWhileToolCallIsInProgress()
    {
        await using var app = await StartServerAsync(HttpServerSessionMode.Stateful, McpServerTool.Create(
            async (McpServer server, CancellationToken cancellationToken) =>
            {
                var result = await server.ElicitAsync(
                    new ElicitRequestParams { Message = "Continue?", RequestedSchema = new() }, cancellationToken);
                return result.Action;
            }, new() { Name = "confirm" }));

        var options = TestMcpClient.CreateOptions();
        options.Handlers.ElicitationHandler = (request, _) =>
        {
            Assert.Equal("Continue?", request?.Message);
            return new(new ElicitResult { Action = "accept" });
        };
        await using var client = await ConnectThroughBridgeAsync(app, options);

        var result = await client.CallToolAsync("confirm", cancellationToken: TestContext.Current.CancellationToken)
            .AsTask().WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);

        Assert.Equal("accept", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    [Fact]
    public async Task HttpFailure_IsReportedToClient()
    {
        await using var app = await StartServerAsync(HttpServerSessionMode.Stateful);

        var exception = await Assert.ThrowsAnyAsync<McpException>(
            () => ConnectThroughBridgeAsync(app, apiKey: "wrong-key"));

        Assert.Contains("401", exception.Message);
    }

    private async Task<WebApplication> StartServerAsync(HttpServerSessionMode sessionMode, params McpServerTool[] tools)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(XunitLoggerProvider);
        builder.Services.AddMcpServer()
            .WithHttpTransport(options => options.SessionMode = sessionMode)
            .WithTools(tools);

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (context.Request.Headers["X-API-Key"] != ApiKey)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            await next(context);
        });
        app.MapMcp();

        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private Task<McpClient> ConnectThroughBridgeAsync(
        WebApplication app, McpClientOptions? clientOptions = null, string apiKey = ApiKey)
    {
        StdioClientTransport transport = new(new()
        {
            Name = "StdioToHttpBridge",
            Command = "dotnet",
            Arguments = [Path.Combine(AppContext.BaseDirectory, "StdioToHttpBridge.dll"), Assert.Single(app.Urls)],
            EnvironmentVariables = new Dictionary<string, string?> { ["MCP_API_KEY"] = apiKey },
        }, LoggerFactory);

        return TestMcpClient.CreateAsync(
            transport, clientOptions, LoggerFactory, TestContext.Current.CancellationToken);
    }
}
