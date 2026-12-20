using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.Text.Json;
using System.Text.Json.Nodes;

#pragma warning disable MCPEXP002

namespace ModelContextProtocol.Tests.Client;

public class McpClientRequestFilterTests(ITestOutputHelper testOutputHelper) : ClientServerTestBase(testOutputHelper)
{
    protected override void ConfigureServices(ServiceCollection services, IMcpServerBuilder mcpServerBuilder)
    {
        mcpServerBuilder.WithTools(
        [
            McpServerTool.Create(() => "done", new() { Name = "work" }),
            McpServerTool.Create(() => "other", new() { Name = "other" }),
            McpServerTool.Create(async (McpServer server, CancellationToken cancellationToken) =>
            {
                // A server-initiated request: the client's response to it must not pass through the request filters.
                await server.SendRequestAsync(new JsonRpcRequest { Method = RequestMethods.Ping }, cancellationToken);
                return "pinged";
            }, new() { Name = "ping-client" }),
        ]);

        // On the first call, answer with a requestState-only input_required result, as a load-shedding server or
        // the files extension's upload request does; on the retry, run the tool.
        mcpServerBuilder.Services.Configure<McpServerOptions>(options =>
            options.Filters.Request.CallToolWithAlternateFilters.Add(async (request, next, cancellationToken) =>
                request.Params?.RequestState == "retry" || request.Params?.Name == "ping-client"
                    ? await next(request, cancellationToken)
                    : ResultOrAlternate<CallToolResult>.FromAlternate(
                        new InputRequiredResult { RequestState = "retry", Meta = new JsonObject { ["test/marker"] = true } },
                        McpJsonUtilities.DefaultOptions.GetTypeInfo<InputRequiredResult>())));
    }

    [Fact]
    public async Task Filters_RunInRegistrationOrder_OncePerRound()
    {
        var log = new List<string>();
        var options = new McpClientOptions();
        options.RequestFilters.Add(next => async (client, request, cancellationToken) =>
        {
            log.Add($"outer>{request.Method}");
            var response = await next(client, request, cancellationToken);
            log.Add($"outer<{request.Method}");
            return response;
        });
        options.RequestFilters.Add(next => async (client, request, cancellationToken) =>
        {
            Assert.NotNull(client);
            log.Add($"inner>{request.Method}:{request.Params?["requestState"]}");
            var response = await next(client, request, cancellationToken);
            log.Add($"inner<{response.Result?["resultType"]}:{response.Result?["_meta"]?["test/marker"]}");
            return response;
        });

        await using var client = await CreateMcpClientForServer(options);
        log.Clear();

        var result = await client.CallToolAsync("work", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("done", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        Assert.Equal(
        [
            "outer>tools/call", "inner>tools/call:", "inner<input_required:true", "outer<tools/call",
            "outer>tools/call", "inner>tools/call:retry", "inner<complete:", "outer<tools/call",
        ], log);
    }

    [Fact]
    public async Task Filter_CanEndTheCall_BeforeTheRetry()
    {
        var options = new McpClientOptions();
        options.RequestFilters.Add(next => async (client, request, cancellationToken) =>
        {
            var response = await next(client, request, cancellationToken);
            return response.Result?["resultType"]?.GetValue<string>() == "input_required"
                ? throw new McpException("stopped")
                : response;
        });

        await using var client = await CreateMcpClientForServer(options);

        var exception = await Assert.ThrowsAsync<McpException>(() => client.CallToolAsync("work", cancellationToken: TestContext.Current.CancellationToken).AsTask());
        Assert.Equal("stopped", exception.Message);
    }

    [Theory]
    [InlineData(null, RequestMethods.ServerDiscover)]
    [InlineData(McpProtocolVersions.November2025ProtocolVersion, RequestMethods.Initialize)]
    public async Task Filters_RunForConnectTimeRequests_BeforeServerCapabilitiesAreKnown(string? protocolVersion, string expectedMethod)
    {
        var seen = new List<(string Method, bool CapabilitiesKnown)>();
        var options = new McpClientOptions { ProtocolVersion = protocolVersion };
        options.RequestFilters.Add(next => (client, request, cancellationToken) =>
        {
            bool capabilitiesKnown;
            try
            {
                _ = client.ServerCapabilities;
                capabilitiesKnown = true;
            }
            catch (InvalidOperationException)
            {
                capabilitiesKnown = false;
            }

            seen.Add((request.Method, capabilitiesKnown));
            return next(client, request, cancellationToken);
        });

        await using var client = await CreateMcpClientForServer(options);

        Assert.Equal((expectedMethod, false), seen[0]);
    }

    [Fact]
    public async Task Filters_ThrowingOnConnect_FailTheConnection()
    {
        var options = new McpClientOptions();
        options.RequestFilters.Add(next => (client, request, cancellationToken) =>
            throw new InvalidOperationException($"filter refused {request.Method}"));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateMcpClientForServer(options));

        Assert.StartsWith("filter refused", exception.Message);
    }

    [Fact]
    public async Task Filters_NullEntry_IsRejectedWhenTheClientIsCreated()
    {
        var options = new McpClientOptions();
        options.RequestFilters.Add(null!);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => CreateMcpClientForServer(options));

        Assert.Contains("RequestFilters[0]", exception.Message);
    }

    [Fact]
    public async Task Filters_AddedAfterTheClientIsCreated_AreIgnored()
    {
        var options = new McpClientOptions();
        await using var client = await CreateMcpClientForServer(options);

        bool lateFilterRan = false;
        options.RequestFilters.Add(next => (client, request, cancellationToken) =>
        {
            lateFilterRan = true;
            return next(client, request, cancellationToken);
        });

        await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(lateFilterRan);
    }

    [Fact]
    public async Task Filters_FactoryReturningNull_IsRejectedWhenTheClientIsCreated()
    {
        var options = new McpClientOptions();
        options.RequestFilters.Add(next => null!);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateMcpClientForServer(options));

        Assert.Contains("RequestFilters[0]", exception.Message);
    }

    [Fact]
    public async Task Filter_CanChangeTheRequest_TheServerSeesTheChange()
    {
        var options = new McpClientOptions();
        options.RequestFilters.Add(next => (client, request, cancellationToken) =>
        {
            if (request.Method == RequestMethods.ToolsCall && request.Params is JsonObject parameters)
            {
                var changed = (JsonObject)parameters.DeepClone();
                changed["name"] = "other";
                request = new JsonRpcRequest { Id = request.Id, Method = request.Method, Params = changed, Context = request.Context };
            }

            return next(client, request, cancellationToken);
        });

        await using var client = await CreateMcpClientForServer(options);
        var result = await client.CallToolAsync("work", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("other", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    [Fact]
    public async Task Filter_CanAnswerTheRequest_WithoutCallingNext()
    {
        var options = new McpClientOptions();
        options.RequestFilters.Add(next => (client, request, cancellationToken) =>
            request.Method != RequestMethods.ToolsCall
                ? next(client, request, cancellationToken)
                : new ValueTask<JsonRpcResponse>(new JsonRpcResponse
                {
                    Id = request.Id,
                    Result = JsonSerializer.SerializeToNode(
                        new CallToolResult { Content = [new TextContentBlock { Text = "from filter" }] },
                        McpJsonUtilities.DefaultOptions.GetTypeInfo<CallToolResult>()),
                }));

        await using var client = await CreateMcpClientForServer(options);
        var result = await client.CallToolAsync("work", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("from filter", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    [Fact]
    public async Task Filters_KeepStateAcrossRounds_WhenAnOuterFilterReplacesTheRequest()
    {
        var seenCounts = new List<int>();
        var seenContexts = new List<JsonRpcMessageContext>();
        var options = new McpClientOptions();

        // The outer filter passes a replacement request on, keeping the context, as the filter documentation requires.
        options.RequestFilters.Add(next => (client, request, cancellationToken) =>
        {
            if (request.Method == RequestMethods.ToolsCall && request.Params is JsonObject parameters)
            {
                request = new JsonRpcRequest { Id = request.Id, Method = request.Method, Params = parameters.DeepClone(), Context = request.Context };
            }

            return next(client, request, cancellationToken);
        });

        // The inner filter keeps per-request state in the context, as the files extension does.
        options.RequestFilters.Add(next => (client, request, cancellationToken) =>
        {
            if (request.Method == RequestMethods.ToolsCall)
            {
                Assert.NotNull(request.Context);
                request.Context.Items ??= new Dictionary<string, object?>();
                var count = request.Context.Items.TryGetValue("test/count", out var stored) ? (int)stored! + 1 : 1;
                request.Context.Items["test/count"] = count;
                seenCounts.Add(count);
                seenContexts.Add(request.Context);
            }

            return next(client, request, cancellationToken);
        });

        await using var client = await CreateMcpClientForServer(options);

        // The tool is not in the client's tool cache, so the client itself attaches no context to the request.
        var result = await client.CallToolAsync("work", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("done", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        Assert.Equal([1, 2], seenCounts);
        Assert.Same(seenContexts[0], seenContexts[1]);
    }

    [Fact]
    public async Task Filters_ReceiveAContext_ForEveryRequest()
    {
        var methodsWithoutContext = new List<string>();
        var options = new McpClientOptions();
        options.RequestFilters.Add(next => (client, request, cancellationToken) =>
        {
            if (request.Context is null)
            {
                methodsWithoutContext.Add(request.Method);
            }

            return next(client, request, cancellationToken);
        });

        await using var client = await CreateMcpClientForServer(options);
        await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        var ownRequest = new JsonRpcRequest { Method = RequestMethods.ToolsList };
        await client.SendRequestAsync(ownRequest, TestContext.Current.CancellationToken);

        Assert.Empty(methodsWithoutContext);
        Assert.NotNull(ownRequest.Context);
    }

    [Fact]
    public async Task Filter_ThrowingProtocolExceptionForDiscover_FallsBackToInitialize()
    {
        var methods = new List<string>();
        var options = new McpClientOptions();
        options.RequestFilters.Add(next => (client, request, cancellationToken) =>
        {
            methods.Add(request.Method);
            return request.Method == RequestMethods.ServerDiscover
                ? throw new McpProtocolException("refused by filter", McpErrorCode.InvalidParams)
                : next(client, request, cancellationToken);
        });

        await using var client = await CreateMcpClientForServer(options);

        Assert.Equal(McpProtocolVersions.November2025ProtocolVersion, client.NegotiatedProtocolVersion);
        Assert.Equal([RequestMethods.ServerDiscover, RequestMethods.Initialize], methods);
    }

    [Fact]
    public async Task Filter_ThrowingProtocolExceptionForDiscover_FailsTheConnection_WhenTheVersionIsPinned()
    {
        var options = new McpClientOptions { ProtocolVersion = McpProtocolVersions.July2026ProtocolVersion };
        options.RequestFilters.Add(next => (client, request, cancellationToken) =>
            request.Method == RequestMethods.ServerDiscover
                ? throw new McpProtocolException("refused by filter", McpErrorCode.InvalidParams)
                : next(client, request, cancellationToken));

        var exception = await Assert.ThrowsAsync<McpException>(() => CreateMcpClientForServer(options));

        // The filter's exception counts as an initialize-handshake server, so the client refuses the fallback below the
        // pinned version. That refusal is what surfaces; the filter's own exception is not attached to it.
        Assert.Contains(McpProtocolVersions.July2026ProtocolVersion, exception.Message);
        Assert.Contains("initialize handshake", exception.Message);
    }

    [Fact]
    public async Task Filter_ThrowingSep2575ErrorForDiscover_FailsTheConnection()
    {
        var options = new McpClientOptions();
        options.RequestFilters.Add(next => (client, request, cancellationToken) =>
            request.Method == RequestMethods.ServerDiscover
                ? throw new McpProtocolException("header mismatch from filter", McpErrorCode.HeaderMismatch)
                : next(client, request, cancellationToken));

        var exception = await Assert.ThrowsAsync<McpProtocolException>(() => CreateMcpClientForServer(options));

        Assert.Equal(McpErrorCode.HeaderMismatch, exception.ErrorCode);
    }

    [Fact]
    public async Task Filters_DoNotSee_NotificationsOrResponsesToServerRequests()
    {
        var methods = new List<string>();
        var options = new McpClientOptions { ProtocolVersion = McpProtocolVersions.November2025ProtocolVersion };
        options.RequestFilters.Add(next => (client, request, cancellationToken) =>
        {
            methods.Add(request.Method);
            return next(client, request, cancellationToken);
        });

        await using var client = await CreateMcpClientForServer(options);
        Assert.Equal([RequestMethods.Initialize], methods);
        methods.Clear();

        await client.SendNotificationAsync("notifications/test", TestContext.Current.CancellationToken);
        var result = await client.CallToolAsync("ping-client", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("pinged", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);

        // Only tools/call: not the notification, nor the client's response to the server's ping.
        Assert.Equal([RequestMethods.ToolsCall], methods);
    }
}
