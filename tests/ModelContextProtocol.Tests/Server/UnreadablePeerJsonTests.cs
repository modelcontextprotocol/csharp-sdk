using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ModelContextProtocol.Tests.Utils;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

#pragma warning disable MCPEXP001

namespace ModelContextProtocol.Tests.Server;

[Collection(nameof(DisableParallelization))]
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
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"echo\",\"arguments\":{},\"_meta\":{\"traceparent\":\"00-", "\"}}}")]
    public async Task ToolsCall_WithInvalidUtf8_AndDiagnosticsEnabled_DoesNotReturnInternalError(string before, string after)
    {
        using var listener = CreateAllDataActivityListener();
        await using var transport = new TestServerTransport();
        var options = new McpServerOptions
        {
            Handlers = new McpServerHandlers
            {
                CallToolHandler = (_, _) => new ValueTask<CallToolResult>(new CallToolResult()),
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
    public async Task ResourcesRead_WithInvalidUtf8Uri_AndDiagnosticsEnabled_DoesNotReturnInternalError()
    {
        using var listener = CreateAllDataActivityListener();
        await using var transport = new TestServerTransport();
        var options = new McpServerOptions
        {
            Handlers = new McpServerHandlers
            {
                ReadResourceHandler = (_, _) => new ValueTask<ReadResourceResult>(new ReadResourceResult()),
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
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\",\"params\":{\"bad", "\":1," + Tasks2026Meta + "}}")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\",\"params\":{\"_meta\":{\"io.modelcontextprotocol/protocolVersion\":\"2026-07-28\",\"bad", "\":1}}}")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\",\"params\":{\"_meta\":{\"io.modelcontextprotocol/protocolVersion\":\"2026-07-", "\"}}}")]
    public async Task ReadRequestMetadata_WithInvalidUtf8_TreatsMetadataAsMissingOnLegacyFallback(string before, string after)
    {
        await using var transport = new TestServerTransport();
        var options = new McpServerOptions
        {
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (_, _) => new ValueTask<ListToolsResult>(new ListToolsResult()),
            },
        };

        await using var server = McpServer.Create(transport, options, LoggerFactory);
        var serverTask = server.RunAsync(TestContext.Current.CancellationToken);

        var response = await SendInvalidUtf8RequestAsync(transport, before, after);
        Assert.IsType<JsonRpcResponse>(response);

        await server.DisposeAsync();
        await serverTask;
    }

    [Theory]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\",\"params\":{\"bad", "\":1," + Tasks2026Meta + "}}")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\",\"params\":{\"_meta\":{\"io.modelcontextprotocol/protocolVersion\":\"2026-07-28\",\"bad", "\":1}}}")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\",\"params\":{\"_meta\":{\"io.modelcontextprotocol/protocolVersion\":\"2026-07-", "\"}}}")]
    public async Task ReadRequestMetadata_WithInvalidUtf8_ReturnsInvalidParamsOnModernPath(string before, string after)
    {
        await using var transport = new TestServerTransport();
        var options = new McpServerOptions
        {
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (_, _) => new ValueTask<ListToolsResult>(new ListToolsResult()),
            },
        };

        await using var server = McpServer.Create(transport, options, LoggerFactory);
        var serverTask = server.RunAsync(TestContext.Current.CancellationToken);

        var error = Assert.IsType<JsonRpcError>(await SendInvalidUtf8RequestAsync(transport, before, after, protocolVersionHeader: "2026-07-28"));
        Assert.Equal((int)McpErrorCode.InvalidParams, error.Error.Code);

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
                CallToolHandler = (_, _) => new ValueTask<CallToolResult>(new CallToolResult()),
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

        var error = Assert.IsType<JsonRpcError>(await SendInvalidUtf8RequestAsync(transport, before, after, protocolVersionHeader: "2026-07-28"));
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

        var initResponse = await initResponseTcs.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);
        Assert.IsType<JsonRpcResponse>(initResponse);

        await transport.SendClientMessageAsync(new JsonRpcNotification
        {
            Method = NotificationMethods.InitializedNotification,
        }, TestContext.Current.CancellationToken);
    }

    private static ActivityListener CreateAllDataActivityListener()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Experimental.ModelContextProtocol",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private static Task<JsonRpcMessageWithId> SendInvalidUtf8RequestAsync(
        TestServerTransport transport,
        string before,
        string after,
        string? protocolVersionHeader = null)
    {
        byte[] bytes = [.. Encoding.UTF8.GetBytes(before), 0xFF, .. Encoding.UTF8.GetBytes(after)];
        return SendRequestAsync(transport, bytes, protocolVersionHeader);
    }

    private static async Task<JsonRpcMessageWithId> SendRequestAsync(
        TestServerTransport transport,
        byte[] jsonRpcBytes,
        string? protocolVersionHeader = null)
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

        if (protocolVersionHeader is not null)
        {
            request.Context = new JsonRpcMessageContext { ProtocolVersion = protocolVersionHeader };
        }

        await transport.SendClientMessageAsync(request, TestContext.Current.CancellationToken);

        return await responseTcs.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);
    }
}
