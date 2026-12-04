using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ModelContextProtocol.Tests.Utils;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

#pragma warning disable MCPEXP001

namespace ModelContextProtocol.Tests.Server;

public class UnreadablePeerJsonTests : LoggedTest
{
    private const string Tasks2026Meta =
        """
        "_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{"extensions":{"io.modelcontextprotocol/tasks":{}}}}
        """;

    public UnreadablePeerJsonTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
#if !NET
        Assert.SkipWhen(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "https://github.com/modelcontextprotocol/csharp-sdk/issues/587");
#endif
    }

    [Theory]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"echo", "\",\"arguments\":{}}}")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"bad", "\":1,\"name\":\"echo\",\"arguments\":{}}}")]
    public async Task ToolsCall_WithInvalidUtf8_DoesNotReturnInternalError(string before, string after)
    {
        await using var transport = new TestServerTransport();
        var options = new McpServerOptions
        {
            Handlers = new McpServerHandlers
            {
                CallToolHandler = (_, _) => ValueTask.FromResult(new CallToolResult()),
            },
        };

        await using var server = McpServer.Create(transport, options, LoggerFactory);
        var serverTask = server.RunAsync(TestContext.Current.CancellationToken);

        await InitializeAsync(transport, "2025-11-25");

        var response = await SendInvalidUtf8RequestAsync(transport, before, after);
        Assert.False(response is JsonRpcError { Error.Code: (int)McpErrorCode.InternalError });

        await server.DisposeAsync();
        await serverTask;
    }

    [Fact]
    public async Task ResourcesRead_WithInvalidUtf8Uri_DoesNotReturnInternalError()
    {
        await using var transport = new TestServerTransport();
        var options = new McpServerOptions
        {
            Handlers = new McpServerHandlers
            {
                ReadResourceHandler = (_, _) => ValueTask.FromResult(new ReadResourceResult()),
            },
        };

        await using var server = McpServer.Create(transport, options, LoggerFactory);
        var serverTask = server.RunAsync(TestContext.Current.CancellationToken);

        await InitializeAsync(transport, "2025-11-25");

        var response = await SendInvalidUtf8RequestAsync(
            transport,
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"resources/read\",\"params\":{\"uri\":\"test://",
            "\"}}");
        Assert.False(response is JsonRpcError { Error.Code: (int)McpErrorCode.InternalError });

        await server.DisposeAsync();
        await serverTask;
    }

    [Theory]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"requestState\":\"abc", "\",\"name\":\"echo\",\"arguments\":{}}}")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"bad", "\":1,\"name\":\"echo\",\"arguments\":{}}}")]
    public async Task ToolsCall_WithInvalidUtf8InMrtrWrapper_ReturnsInvalidParams(string before, string after)
    {
        await using var transport = new TestServerTransport();
        var options = new McpServerOptions
        {
            Handlers = new McpServerHandlers
            {
                CallToolHandler = (_, _) => ValueTask.FromResult(new CallToolResult()),
            },
        };

        await using var server = McpServer.Create(transport, options, LoggerFactory);
        var serverTask = server.RunAsync(TestContext.Current.CancellationToken);

        await InitializeAsync(transport, "2025-11-25");

        var error = Assert.IsType<JsonRpcError>(await SendInvalidUtf8RequestAsync(transport, before, after));
        Assert.Equal((int)McpErrorCode.InvalidParams, error.Error.Code);

        await server.DisposeAsync();
        await serverTask;
    }

    [Theory]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tasks/update\",\"params\":{\"taskId\":\"task-1", "\",\"inputResponses\":{}," + Tasks2026Meta + "}}")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tasks/update\",\"params\":{\"bad", "\":1,\"taskId\":\"task-1\",\"inputResponses\":{}," + Tasks2026Meta + "}}")]
    public async Task TasksUpdate_WithInvalidUtf8_ReturnsInvalidParams(string before, string after)
    {
        var services = new ServiceCollection();
        services.AddMcpServer()
            .WithTasks(new InMemoryMcpTaskStore());
        await using var serviceProvider = services.BuildServiceProvider();

        await using var transport = new TestServerTransport();
        var options = serviceProvider.GetRequiredService<IOptions<McpServerOptions>>().Value;
        await using var server = McpServer.Create(transport, options, LoggerFactory, serviceProvider);
        var serverTask = server.RunAsync(TestContext.Current.CancellationToken);

        var error = Assert.IsType<JsonRpcError>(await SendInvalidUtf8RequestAsync(transport, before, after));
        Assert.Equal((int)McpErrorCode.InvalidParams, error.Error.Code);

        await server.DisposeAsync();
        await serverTask;
    }

    [Fact]
    public async Task TasksUpdate_WithNonStringTaskId_ReturnsInvalidParams()
    {
        var services = new ServiceCollection();
        services.AddMcpServer()
            .WithTasks(new InMemoryMcpTaskStore());
        await using var serviceProvider = services.BuildServiceProvider();

        await using var transport = new TestServerTransport();
        var options = serviceProvider.GetRequiredService<IOptions<McpServerOptions>>().Value;
        await using var server = McpServer.Create(transport, options, LoggerFactory, serviceProvider);
        var serverTask = server.RunAsync(TestContext.Current.CancellationToken);

        var error = Assert.IsType<JsonRpcError>(await SendRequestAsync(
            transport,
            Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tasks/update\",\"params\":{\"taskId\":123,\"inputResponses\":{}," + Tasks2026Meta + "}}")));
        Assert.Equal((int)McpErrorCode.InvalidParams, error.Error.Code);

        await server.DisposeAsync();
        await serverTask;
    }

    private static async Task InitializeAsync(TestServerTransport transport, string protocolVersion)
    {
        var initResponseTcs = new TaskCompletionSource<JsonRpcMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.OnMessageSent = msg =>
        {
            if (msg is JsonRpcMessageWithId withId && withId.Id == new RequestId(1))
            {
                initResponseTcs.TrySetResult(msg);
            }
        };

        await transport.SendClientMessageAsync(new JsonRpcRequest
        {
            Id = new RequestId(1),
            Method = RequestMethods.Initialize,
            Params = JsonSerializer.SerializeToNode(new InitializeRequestParams
            {
                ProtocolVersion = protocolVersion,
                Capabilities = new ClientCapabilities(),
                ClientInfo = new Implementation { Name = "test-client", Version = "1.0" },
            }, McpJsonUtilities.DefaultOptions),
        }, TestContext.Current.CancellationToken);

        var initResponse = await initResponseTcs.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.IsType<JsonRpcResponse>(initResponse);

        await transport.SendClientMessageAsync(new JsonRpcNotification
        {
            Method = NotificationMethods.InitializedNotification,
        }, TestContext.Current.CancellationToken);
    }

    private static Task<JsonRpcMessageWithId> SendInvalidUtf8RequestAsync(
        TestServerTransport transport,
        string before,
        string after)
    {
        byte[] bytes = [.. Encoding.UTF8.GetBytes(before), 0xFF, .. Encoding.UTF8.GetBytes(after)];
        return SendRequestAsync(transport, bytes);
    }

    private static async Task<JsonRpcMessageWithId> SendRequestAsync(
        TestServerTransport transport,
        byte[] jsonRpcBytes)
    {
        var responseTcs = new TaskCompletionSource<JsonRpcMessageWithId>(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.OnMessageSent = msg =>
        {
            if (msg is JsonRpcMessageWithId withId && withId.Id == new RequestId(2))
            {
                responseTcs.TrySetResult(withId);
            }
        };

        var request = Assert.IsType<JsonRpcRequest>(
            JsonSerializer.Deserialize<JsonRpcMessage>(jsonRpcBytes, McpJsonUtilities.DefaultOptions));

        await transport.SendClientMessageAsync(request, TestContext.Current.CancellationToken);

        return await responseTcs.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }
}
