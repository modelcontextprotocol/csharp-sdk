#pragma warning disable MCPEXP002

using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ModelContextProtocol.Tests.Utils;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ModelContextProtocol.Tests.Client;

public partial class McpClientRequestHandlerTests(ITestOutputHelper outputHelper) : ClientServerTestBase(outputHelper)
{
    protected override void ConfigureServices(ServiceCollection services, IMcpServerBuilder mcpServerBuilder)
    {
        services.Configure<McpServerOptions>(o =>
        {
            o.ServerInfo = new Implementation
            {
                Name = "custom-client-handler-server",
                Version = "1.0.0",
            };
        });
    }

    [Fact]
    public async Task CustomRequestHandler_RawJsonNode_HandlesServerInitiatedRequest()
    {
        string? observedServerName = null;
        string? observedMethod = null;

        var options = new McpClientOptions
        {
            RequestHandlers =
            [
                new McpClientRequestHandler
                {
                    Method = "com.example/echo",
                    Handler = (context, _) =>
                    {
                        observedServerName = context.Client.ServerInfo?.Name;
                        observedMethod = context.JsonRpcRequest.Method;
                        string? text = context.Params?["text"]?.GetValue<string>();
                        return new ValueTask<JsonNode?>(new JsonObject { ["echoed"] = $"client:{text}" });
                    },
                },
            ],
        };

        await using var client = await CreateMcpClientForServer(options);

        var response = await Server.SendRequestAsync(
            new JsonRpcRequest
            {
                Method = "com.example/echo",
                Params = new JsonObject { ["text"] = "hello" },
            },
            TestContext.Current.CancellationToken);

        Assert.Equal("client:hello", response.Result?["echoed"]?.GetValue<string>());
        Assert.Equal("custom-client-handler-server", observedServerName);
        Assert.Equal("com.example/echo", observedMethod);
    }

    [Fact]
    public async Task CustomRequestHandler_TypedCreate_WithSerializerOptions_DeserializesAndSerializes()
    {
        var serializerOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            TypeInfoResolver = TestJsonContext.Default,
        };

        var options = new McpClientOptions
        {
            RequestHandlers =
            [
                McpClientRequestHandler.Create<SearchParams, SearchResult>(
                    "com.example/search",
                    (context, _) =>
                    {
                        Assert.NotNull(context.Params);
                        return new ValueTask<SearchResult>(new SearchResult([$"match:{context.Params.Query}"]));
                    },
                    serializerOptions),
            ],
        };

        await using var client = await CreateMcpClientForServer(options);

        var result = await Server.SendRequestAsync<SearchParams, SearchResult>(
            "com.example/search",
            new SearchParams("invoices"),
            serializerOptions,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["match:invoices"], result.Matches);
    }

    [Fact]
    public async Task CustomRequestHandler_TypedCreate_WithJsonTypeInfo_DeserializesAndSerializes()
    {
        var options = new McpClientOptions
        {
            RequestHandlers =
            [
                McpClientRequestHandler.Create(
                    "com.example/search-aot",
                    (McpClientRequestContext<SearchParams?> context, CancellationToken _) =>
                        new ValueTask<SearchResult>(new SearchResult([$"aot:{context.Params?.Query ?? "none"}"])),
                    TestJsonContext.Default.SearchParams,
                    TestJsonContext.Default.SearchResult),
            ],
        };

        await using var client = await CreateMcpClientForServer(options);

        var serializerOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            TypeInfoResolver = TestJsonContext.Default,
        };

        // With params
        var result = await Server.SendRequestAsync<SearchParams, SearchResult>(
            "com.example/search-aot",
            new SearchParams("docs"),
            serializerOptions,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(["aot:docs"], result.Matches);

        // With null/missing params
        var emptyResponse = await Server.SendRequestAsync(
            new JsonRpcRequest { Method = "com.example/search-aot", Params = null },
            TestContext.Current.CancellationToken);
        var emptyResult = emptyResponse.Result.Deserialize(TestJsonContext.Default.SearchResult);
        Assert.NotNull(emptyResult);
        Assert.Equal(["aot:none"], emptyResult.Matches);
    }

    [Fact]
    public async Task CustomRequestHandler_TypedCreate_InvalidParams_ReturnsInvalidParamsError()
    {
        var options = new McpClientOptions
        {
            RequestHandlers =
            [
                McpClientRequestHandler.Create(
                    "com.example/strict",
                    (McpClientRequestContext<SearchParams?> _, CancellationToken _) =>
                        new ValueTask<SearchResult>(new SearchResult([])),
                    TestJsonContext.Default.SearchParams,
                    TestJsonContext.Default.SearchResult),
            ],
        };

        await using var client = await CreateMcpClientForServer(options);

        var ex = await Assert.ThrowsAsync<McpProtocolException>(() =>
            Server.SendRequestAsync(
                new JsonRpcRequest
                {
                    Method = "com.example/strict",
                    Params = JsonValue.Create("not-an-object"),
                },
                TestContext.Current.CancellationToken));

        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
    }

    [Fact]
    public async Task CustomRequestHandler_ThrowsMcpProtocolException_PropagatesErrorCodeToServer()
    {
        var options = new McpClientOptions
        {
            RequestHandlers =
            [
                new McpClientRequestHandler
                {
                    Method = "com.example/fail",
                    Handler = (_, _) => throw new McpProtocolException("Extension failure", (McpErrorCode)(-31001)),
                },
            ],
        };

        await using var client = await CreateMcpClientForServer(options);

        var ex = await Assert.ThrowsAsync<McpProtocolException>(() =>
            Server.SendRequestAsync(
                new JsonRpcRequest { Method = "com.example/fail" },
                TestContext.Current.CancellationToken));

        Assert.Equal((McpErrorCode)(-31001), ex.ErrorCode);
        Assert.Contains("Extension failure", ex.Message);
    }

    [Fact]
    public async Task CustomRequestHandler_Cancellation_CancelsHandlerToken()
    {
        var handlerStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerCanceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var options = new McpClientOptions
        {
            RequestHandlers =
            [
                new McpClientRequestHandler
                {
                    Method = "com.example/slow",
                    Handler = async (_, cancellationToken) =>
                    {
                        handlerStarted.TrySetResult(true);
                        try
                        {
                            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                        }
                        catch (OperationCanceledException)
                        {
                            handlerCanceled.TrySetResult(true);
                            throw;
                        }

                        return null;
                    },
                },
            ],
        };

        await using var client = await CreateMcpClientForServer(options);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var requestTask = Server.SendRequestAsync(
            new JsonRpcRequest { Method = "com.example/slow" },
            cts.Token);

        await handlerStarted.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => requestTask);
        Assert.True(await handlerCanceled.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CustomRequestHandler_ReceivesContextItemsFromIncomingMessageFilter()
    {
        string? observedItem = null;

        var options = new McpClientOptions
        {
            RequestHandlers =
            [
                new McpClientRequestHandler
                {
                    Method = "com.example/with-items",
                    Handler = (context, _) =>
                    {
                        observedItem = context.Items["correlation"] as string;
                        return new ValueTask<JsonNode?>(new JsonObject { ["ok"] = true });
                    },
                },
            ],
        };
        options.Filters.Message.IncomingFilters.Add(next => (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: "com.example/with-items" })
            {
                context.Items["correlation"] = "trace-123";
            }

            return next(context, cancellationToken);
        });

        await using var client = await CreateMcpClientForServer(options);

        var response = await Server.SendRequestAsync(
            new JsonRpcRequest { Method = "com.example/with-items" },
            TestContext.Current.CancellationToken);

        Assert.True(response.Result?["ok"]?.GetValue<bool>());
        Assert.Equal("trace-123", observedItem);
    }

    [Fact]
    public async Task CustomRequestHandler_IncomingFilterCanShortCircuitServerRequest()
    {
        bool handlerInvoked = false;

        var options = new McpClientOptions
        {
            RequestHandlers =
            [
                new McpClientRequestHandler
                {
                    Method = "com.example/shortcircuit",
                    Handler = (_, _) =>
                    {
                        handlerInvoked = true;
                        return new ValueTask<JsonNode?>(new JsonObject { ["source"] = "handler" });
                    },
                },
            ],
        };
        options.Filters.Message.IncomingFilters.Add(next => async (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: "com.example/shortcircuit" } req)
            {
                await context.Client.SendMessageAsync(
                    new JsonRpcResponse
                    {
                        Id = req.Id,
                        Result = new JsonObject { ["source"] = "filter" },
                    },
                    cancellationToken);
                return;
            }

            await next(context, cancellationToken);
        });

        await using var client = await CreateMcpClientForServer(options);

        var response = await Server.SendRequestAsync(
            new JsonRpcRequest { Method = "com.example/shortcircuit" },
            TestContext.Current.CancellationToken);

        Assert.Equal("filter", response.Result?["source"]?.GetValue<string>());
        Assert.False(handlerInvoked);
    }

    [Theory]
    [InlineData(RequestMethods.Ping)]
#pragma warning disable MCP9005
    [InlineData(RequestMethods.SamplingCreateMessage)]
    [InlineData(RequestMethods.RootsList)]
#pragma warning restore MCP9005
    [InlineData(RequestMethods.ElicitationCreate)]
    [InlineData(RequestMethods.Initialize)]
    [InlineData(RequestMethods.ToolsCall)]
    [InlineData(RequestMethods.SubscriptionsListen)]
    public async Task Validation_RejectsCoreMethodsBeforeTransportConnect(string coreMethod)
    {
        var transport = new TrackingClientTransport();
        var options = new McpClientOptions
        {
            RequestHandlers =
            [
                new McpClientRequestHandler
                {
                    Method = coreMethod,
                    Handler = (_, _) => new ValueTask<JsonNode?>((JsonNode?)null),
                },
            ],
        };

        var createEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            McpClient.CreateAsync(transport, options, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains(coreMethod, createEx.Message);
        Assert.Equal(0, transport.ConnectCount);

        var resumeOptions = new ResumeClientSessionOptions
        {
            ServerCapabilities = new(),
            ServerInfo = new() { Name = "test", Version = "1.0" },
        };
        var resumeEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            McpClient.ResumeSessionAsync(transport, resumeOptions, options, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains(coreMethod, resumeEx.Message);
        Assert.Equal(0, transport.ConnectCount);
    }

    [Fact]
    public async Task Validation_RejectsDuplicateAndMalformedHandlersBeforeTransportConnect()
    {
        var transport = new TrackingClientTransport();

        // Duplicate method
        var duplicateOptions = new McpClientOptions
        {
            RequestHandlers =
            [
                new McpClientRequestHandler { Method = "com.example/dup", Handler = (_, _) => default },
                new McpClientRequestHandler { Method = "com.example/dup", Handler = (_, _) => default },
            ],
        };
        var dupEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            McpClient.CreateAsync(transport, duplicateOptions, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("com.example/dup", dupEx.Message);
        Assert.Equal(0, transport.ConnectCount);

        // Null entry
        var nullEntryOptions = new McpClientOptions { RequestHandlers = [null!] };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            McpClient.CreateAsync(transport, nullEntryOptions, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, transport.ConnectCount);

        // Whitespace method
        var blankMethodOptions = new McpClientOptions
        {
            RequestHandlers = [new McpClientRequestHandler { Method = "   ", Handler = (_, _) => default }],
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            McpClient.CreateAsync(transport, blankMethodOptions, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, transport.ConnectCount);

        // Null handler delegate
        var nullDelegateOptions = new McpClientOptions
        {
            RequestHandlers = [new McpClientRequestHandler { Method = "com.example/null", Handler = null! }],
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            McpClient.CreateAsync(transport, nullDelegateOptions, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, transport.ConnectCount);
    }

    [Fact]
    public async Task RequestContext_SettingNonRequestJsonRpcMessage_ThrowsArgumentException()
    {
        await using var client = await CreateMcpClientForServer();

        var request = new JsonRpcRequest { Id = new RequestId(1), Method = "com.example/test" };
        var context = new McpClientRequestContext<JsonNode?>(client, request, null);

        Assert.Throws<ArgumentException>(() => context.JsonRpcMessage = new JsonRpcNotification { Method = "com.example/notify" });
        Assert.Throws<ArgumentNullException>(() => context.JsonRpcMessage = null!);
        Assert.Same(request, context.JsonRpcRequest);
    }

    private sealed record SearchParams(string Query);
    private sealed record SearchResult(string[] Matches);

    [JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
    [JsonSerializable(typeof(SearchParams))]
    [JsonSerializable(typeof(SearchResult))]
    private sealed partial class TestJsonContext : JsonSerializerContext;

    private sealed class TrackingClientTransport : IClientTransport
    {
        public int ConnectCount { get; private set; }
        public string Name => "tracking";

        public Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default)
        {
            ConnectCount++;
            throw new InvalidOperationException("ConnectAsync should not have been called.");
        }
    }
}
