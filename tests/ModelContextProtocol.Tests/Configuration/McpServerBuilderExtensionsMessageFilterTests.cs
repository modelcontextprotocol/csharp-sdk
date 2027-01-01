using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ModelContextProtocol.Tests.Utils;
using System.Security.Claims;
using System.Text.Json.Nodes;

namespace ModelContextProtocol.Tests.Configuration;

public class McpServerBuilderExtensionsMessageFilterTests(ITestOutputHelper testOutputHelper) : ClientServerTestBase(testOutputHelper, startServer: false)
{
    private const string LatestStableVersion = "2025-11-25";

    private static ILogger GetLogger(IServiceProvider? services, string categoryName)
    {
        var loggerFactory = services?.GetRequiredService<ILoggerFactory>() ?? throw new InvalidOperationException("LoggerFactory not available");
        return loggerFactory.CreateLogger(categoryName);
    }

    [Fact]
    public async Task AddIncomingMessageFilter_Logs_For_Request()
    {
        List<string> messageTypes = [];

        McpServerBuilder
            .WithMessageFilters(filters =>
            {
                filters.AddIncomingFilter((next) => async (context, cancellationToken) =>
                {
                    var logger = GetLogger(context.Services, "MessageFilter1");
                    logger.LogInformation("MessageFilter1 before");

                    var messageTypeName = context.JsonRpcMessage.GetType().Name;
                    messageTypes.Add(messageTypeName);

                    await next(context, cancellationToken);

                    logger.LogInformation("MessageFilter1 after");
                });

                filters.AddIncomingFilter((next) => async (context, cancellationToken) =>
                {
                    var logger = GetLogger(context.Services, "MessageFilter2");
                    logger.LogInformation("MessageFilter2 before");
                    await next(context, cancellationToken);
                    logger.LogInformation("MessageFilter2 after");
                });
            })
            .WithTools<TestTool>()
            .WithPrompts<TestPrompt>()
            .WithResources<TestResource>();

        StartServer();

        await using McpClient client = await CreateMcpClientForServer();

        await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        var beforeMessages = MockLoggerProvider.LogMessages.Where(m => m.Message == "MessageFilter1 before").ToList();
        Assert.True(beforeMessages.Count > 0);
        Assert.Equal(LogLevel.Information, beforeMessages[0].LogLevel);
        Assert.Equal("MessageFilter1", beforeMessages[0].Category);

        var afterMessages = MockLoggerProvider.LogMessages.Where(m => m.Message == "MessageFilter1 after").ToList();
        Assert.True(afterMessages.Count > 0);
        Assert.Equal(LogLevel.Information, afterMessages[0].LogLevel);
        Assert.Equal("MessageFilter1", afterMessages[0].Category);
    }

    [Fact]
    public async Task AddIncomingMessageFilter_Intercepts_Request_Messages()
    {
        List<string> messageTypes = [];

        // Under the 2026-07-28 protocol the client performs a server/discover + tools/list exchange (no
        // fire-and-forget initialized notification), so the tools/list request is a deterministic
        // synchronization point. Gate recording to it and signal once the filter finishes so a
        // regression that invokes the filter pipeline more than once per message surfaces as an extra entry.
        var toolsListProcessed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        McpServerBuilder
            .WithMessageFilters(filters => filters.AddIncomingFilter((next) => async (context, cancellationToken) =>
            {
                if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsList })
                {
                    messageTypes.Add(context.JsonRpcMessage.GetType().Name);
                }

                await next(context, cancellationToken);

                if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsList })
                {
                    toolsListProcessed.TrySetResult(true);
                }
            }))
            .WithTools<TestTool>();

        StartServer();

        await using McpClient client = await CreateMcpClientForServer();

        await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        await toolsListProcessed.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);

        // The message filter should intercept the tools/list JsonRpcRequest exactly once.
        Assert.Collection(messageTypes, m => Assert.Equal(nameof(JsonRpcRequest), m));
    }

    [Fact]
    public async Task AddIncomingMessageFilter_Multiple_Filters_Execute_In_Order()
    {
        // Under the 2026-07-28 protocol the client performs a server/discover + tools/list exchange (no
        // fire-and-forget initialized notification), so the tools/list request is a deterministic
        // synchronization point. Gate the filter logging to it and signal once the outermost filter
        // finishes so the assertions observe a complete, stable log.
        var toolsListProcessed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        McpServerBuilder
            .WithMessageFilters(filters =>
            {
                filters.AddIncomingFilter((next) => async (context, cancellationToken) =>
                {
                    var isToolsList = context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsList };
                    var logger = GetLogger(context.Services, "MessageFilter1");
                    if (isToolsList)
                    {
                        logger.LogInformation("MessageFilter1 before");
                    }

                    await next(context, cancellationToken);

                    if (isToolsList)
                    {
                        logger.LogInformation("MessageFilter1 after");
                        toolsListProcessed.TrySetResult(true);
                    }
                });

                filters.AddIncomingFilter((next) => async (context, cancellationToken) =>
                {
                    var isToolsList = context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsList };
                    var logger = GetLogger(context.Services, "MessageFilter2");
                    if (isToolsList)
                    {
                        logger.LogInformation("MessageFilter2 before");
                    }

                    await next(context, cancellationToken);

                    if (isToolsList)
                    {
                        logger.LogInformation("MessageFilter2 after");
                    }
                });
            })
            .WithTools<TestTool>();

        StartServer();

        await using McpClient client = await CreateMcpClientForServer();

        await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        // Wait for the outermost filter to finish processing the tools/list request before
        // snapshotting the log; otherwise the assertions can race the still-in-flight "after" logs.
        await toolsListProcessed.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);

        var logMessages = MockLoggerProvider.LogMessages
            .Where(m => m.Category.StartsWith("MessageFilter"))
            .Select(m => m.Message)
            .ToList();

        // First filter registered is outermost. For the single gated tools/list request we expect the
        // strict nested order. Assert.Collection also catches any regression that invokes the incoming
        // filter pipeline more than once per message (which would add extra entries).
        Assert.Collection(logMessages,
            m => Assert.Equal("MessageFilter1 before", m),
            m => Assert.Equal("MessageFilter2 before", m),
            m => Assert.Equal("MessageFilter2 after", m),
            m => Assert.Equal("MessageFilter1 after", m));
    }

    [Fact]
    public async Task AddIncomingMessageFilter_Has_Access_To_Server()
    {
        McpServer? capturedServer = null;

        McpServerBuilder
            .WithMessageFilters(filters => filters.AddIncomingFilter((next) => async (context, cancellationToken) =>
            {
                capturedServer = context.Server;
                await next(context, cancellationToken);
            }))
            .WithTools<TestTool>();

        StartServer();

        await using McpClient client = await CreateMcpClientForServer();

        await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        // The captured server is a per-destination wrapper that provides the same functionality
        Assert.NotNull(capturedServer);
        Assert.NotNull(capturedServer.ServerOptions);
    }

    [Fact]
    public async Task AddIncomingMessageFilter_Items_Dictionary_Can_Be_Used()
    {
        string? capturedValue = null;

        McpServerBuilder
            .WithMessageFilters(filters =>
            {
                filters.AddIncomingFilter((next) => async (context, cancellationToken) =>
                {
                    context.Items["testKey"] = "testValue";
                    await next(context, cancellationToken);
                });

                filters.AddIncomingFilter((next) => async (context, cancellationToken) =>
                {
                    if (context.Items.TryGetValue("testKey", out var value))
                    {
                        capturedValue = value as string;
                    }
                    await next(context, cancellationToken);
                });
            })
            .WithTools<TestTool>();

        StartServer();

        await using McpClient client = await CreateMcpClientForServer();

        await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("testValue", capturedValue);
    }

    [Fact]
    public async Task AddIncomingMessageFilter_Can_Access_JsonRpcMessage_Details()
    {
        string? capturedMethod = null;

        McpServerBuilder
            .WithMessageFilters(filters => filters.AddIncomingFilter((next) => async (context, cancellationToken) =>
            {
                if (context.JsonRpcMessage is JsonRpcRequest request && request.Method == RequestMethods.ToolsList)
                {
                    capturedMethod = request.Method;
                }
                await next(context, cancellationToken);
            }))
            .WithTools<TestTool>();

        StartServer();

        await using McpClient client = await CreateMcpClientForServer();

        await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(RequestMethods.ToolsList, capturedMethod);
    }

    [Fact]
    public async Task AddIncomingMessageFilter_Exception_Propagates_Properly()
    {
        McpServerBuilder
            .WithMessageFilters(filters => filters.AddIncomingFilter((next) => async (context, cancellationToken) =>
            {
                // Only throw for tools/list, not for initialize/initialized
                if (context.JsonRpcMessage is JsonRpcRequest request && request.Method == RequestMethods.ToolsList)
                {
                    throw new InvalidOperationException("Filter exception");
                }
                await next(context, cancellationToken);
            }))
            .WithTools<TestTool>();

        StartServer();

        await using McpClient client = await CreateMcpClientForServer();

        var exception = await Assert.ThrowsAsync<McpProtocolException>(async () =>
        {
            await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        });

        Assert.Contains("error", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AddIncomingMessageFilter_Runs_Before_Request_Specific_Filters()
    {
        var executionOrder = new List<string>();

        McpServerBuilder
            .WithMessageFilters(filters => filters.AddIncomingFilter((next) => async (context, cancellationToken) =>
            {
                if (context.JsonRpcMessage is JsonRpcRequest request && request.Method == RequestMethods.ToolsList)
                {
                    executionOrder.Add("MessageFilter");
                }
                await next(context, cancellationToken);
            }))
            .WithRequestFilters(filters => filters.AddListToolsFilter((next) => async (request, cancellationToken) =>
            {
                executionOrder.Add("ListToolsFilter");
                return await next(request, cancellationToken);
            }))
            .WithTools<TestTool>();

        StartServer();

        await using McpClient client = await CreateMcpClientForServer();

        await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        // Message filter should run before the request-specific filter
        Assert.Equal(2, executionOrder.Count);
        Assert.Equal("MessageFilter", executionOrder[0]);
        Assert.Equal("ListToolsFilter", executionOrder[1]);
    }

    [Fact]
    public async Task AddIncomingMessageFilter_Can_Skip_Default_Handlers()
    {
        McpServerBuilder
            .WithMessageFilters(filters => filters.AddIncomingFilter((next) => async (context, cancellationToken) =>
            {
                // Skip calling next for tools/list
                if (context.JsonRpcMessage is JsonRpcRequest request && request.Method == RequestMethods.ToolsList)
                {
                    // Don't call next - this will skip the default handler
                    return;
                }
                await next(context, cancellationToken);
            }))
            .WithTools<TestTool>();

        StartServer();

        await using McpClient client = await CreateMcpClientForServer();

        // When default handlers are skipped, the request should time out
        // because no response will be sent
        using var requestCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await client.ListToolsAsync(cancellationToken: requestCts.Token);
        });
    }

    [Fact]
    public async Task AddOutgoingMessageFilter_Sees_Responses_Notifications_And_Requests()
    {
        var observedMessages = new List<string>();

        McpServerBuilder
            .WithMessageFilters(filters => filters.AddOutgoingFilter((next) => async (context, cancellationToken) =>
            {
                switch (context.JsonRpcMessage)
                {
                    case JsonRpcRequest request:
                        observedMessages.Add($"request:{request.Method}");
                        break;
                    case JsonRpcResponse response when response.Result is JsonObject result:
                        if (result.ContainsKey("protocolVersion"))
                        {
                            observedMessages.Add("initialize");
                        }
                        else if (result.ContainsKey("content"))
                        {
                            observedMessages.Add("response");
                        }
                        break;
                    case JsonRpcNotification notification when notification.Method == NotificationMethods.ProgressNotification:
                        observedMessages.Add("progress");
                        break;
                }

                await next(context, cancellationToken);
            }))
            .WithTools<ProgressTool>()
            .WithTools<SamplingTool>();

        StartServer();

        var clientOptions = new McpClientOptions
        {
            // This test observes the legacy outgoing flow on the server side: the initialize response and
            // the server->client sampling/createMessage request. Under the 2026-07-28 protocol those are replaced
            // by server/discover and implicit MRTR (InputRequiredResult), which is covered by MrtrIntegrationTests.
            // Pin to the latest stable version to keep exercising the legacy server->client request path here.
            ProtocolVersion = LatestStableVersion,
            Capabilities = new() { Sampling = new() },
            Handlers = new()
            {
                SamplingHandler = (_, _, _) => new(new CreateMessageResult
                {
                    Content = [new TextContentBlock { Text = "sampled" }],
                    Model = "test-model",
                }),
            },
        };

        await using McpClient client = await CreateMcpClientForServer(clientOptions);

        IProgress<ProgressNotificationValue> progress = new Progress<ProgressNotificationValue>(_ => { });
        await client.CallToolAsync("progress-tool", progress: progress, cancellationToken: TestContext.Current.CancellationToken);

        await client.CallToolAsync("sampling-tool", new Dictionary<string, object?> { ["prompt"] = "Hello" },
            cancellationToken: TestContext.Current.CancellationToken);

        // Exact counts catch regressions where the outgoing filter pipeline gets applied more than once
        // per outbound message (e.g., SendRequestAsync double-wrapping SendToRelatedTransportAsync).
        Assert.Equal(1, observedMessages.Count(m => m == "initialize"));
        Assert.Equal(2, observedMessages.Count(m => m == "progress")); // ProgressTool sends two NotifyProgressAsync calls
        Assert.Equal(2, observedMessages.Count(m => m == "response")); // one tool-call response per CallToolAsync
        Assert.Equal(1, observedMessages.Count(m => m == $"request:{RequestMethods.SamplingCreateMessage}"));

        // Preserve the original ordering intent: initialize first, then progress, then the final response.
        int initializeIndex = observedMessages.IndexOf("initialize");
        int progressIndex = observedMessages.IndexOf("progress");
        int responseIndex = observedMessages.LastIndexOf("response");

        Assert.True(progressIndex > initializeIndex);
        Assert.True(responseIndex > progressIndex);
    }

    [Fact]
    public async Task AddOutgoingMessageFilter_Can_Skip_Sending_Messages()
    {
        McpServerBuilder
            .WithMessageFilters(filters => filters.AddOutgoingFilter((next) => async (context, cancellationToken) =>
            {
                if (context.JsonRpcMessage is JsonRpcResponse response && response.Result is JsonObject result && result.ContainsKey("tools"))
                {
                    return;
                }

                await next(context, cancellationToken);
            }))
            .WithTools<TestTool>();

        StartServer();

        await using McpClient client = await CreateMcpClientForServer();

        using var requestCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await client.ListToolsAsync(cancellationToken: requestCts.Token);
        });
    }

    [Fact]
    public async Task AddOutgoingMessageFilter_Can_Send_Additional_Messages()
    {
        McpServerBuilder
            .WithMessageFilters(filters => filters.AddOutgoingFilter((next) => async (context, cancellationToken) =>
            {
                if (context.JsonRpcMessage is JsonRpcResponse response && response.Result is JsonObject result && result.ContainsKey("tools"))
                {
                    var extraNotification = new JsonRpcNotification
                    {
                        Method = "test/extra",
                        Params = new JsonObject { ["message"] = "extra" },
                        Context = new JsonRpcMessageContext { RelatedTransport = context.JsonRpcMessage.Context?.RelatedTransport },
                    };

                    await next(new MessageContext(context.Server, extraNotification), cancellationToken);
                }

                await next(context, cancellationToken);
            }))
            .WithTools<TestTool>();

        StartServer();

        await using McpClient client = await CreateMcpClientForServer();

        var extraNotificationReceived = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var registration = client.RegisterNotificationHandler("test/extra", (notification, _) =>
        {
            extraNotificationReceived.TrySetResult(notification.Params?["message"]?.GetValue<string>());
            return default;
        });

        await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        var extraMessage = await extraNotificationReceived.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);

        Assert.Equal("extra", extraMessage);
    }

    [Fact]
    public async Task AddOutgoingMessageFilter_SkipNext_DoesNotLogSending()
    {
        ServiceCollection.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Debug));

        McpServerBuilder
            .WithMessageFilters(filters => filters.AddOutgoingFilter((next) => (context, cancellationToken) =>
            {
                // Skip sending tool list responses
                if (context.JsonRpcMessage is JsonRpcResponse response && response.Result is JsonObject result && result.ContainsKey("tools"))
                {
                    return Task.CompletedTask;
                }

                return next(context, cancellationToken);
            }))
            .WithTools<TestTool>();

        StartServer();

        await using McpClient client = await CreateMcpClientForServer();

        // Clear any logs from initialization
        while (MockLoggerProvider.LogMessages.TryDequeue(out _)) { }

        using var requestCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await client.ListToolsAsync(cancellationToken: requestCts.Token);
        });

        // Since the filter skipped next, no "sending message" log should appear for the skipped response
        Assert.DoesNotContain(MockLoggerProvider.LogMessages, m =>
            m.Category.Contains("McpServer") && m.Message.Contains("sending message", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AddOutgoingMessageFilter_CallsNext_LogsSending()
    {
        ServiceCollection.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Debug));

        McpServerBuilder
            .WithTools<TestTool>();

        StartServer();

        await using McpClient client = await CreateMcpClientForServer();

        // Clear any logs from initialization
        while (MockLoggerProvider.LogMessages.TryDequeue(out _)) { }

        await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        // The response should have been sent, producing a "sending message" log from the server
        Assert.Contains(MockLoggerProvider.LogMessages, m =>
            m.Category.Contains("McpServer") && m.Message.Contains("sending message", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AddIncomingMessageFilter_SkipNext_DoesNotLogSendingResponse()
    {
        ServiceCollection.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Debug));

        McpServerBuilder
            .WithMessageFilters(filters => filters.AddIncomingFilter((next) => (context, cancellationToken) =>
            {
                // Skip processing tools/list requests - handler never runs, no response sent
                if (context.JsonRpcMessage is JsonRpcRequest request && request.Method == RequestMethods.ToolsList)
                {
                    return Task.CompletedTask;
                }

                return next(context, cancellationToken);
            }))
            .WithTools<TestTool>();

        StartServer();

        await using McpClient client = await CreateMcpClientForServer();

        // Clear any logs from initialization
        while (MockLoggerProvider.LogMessages.TryDequeue(out _)) { }

        using var requestCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await client.ListToolsAsync(cancellationToken: requestCts.Token);
        });

        // Since the incoming filter skipped next, no handler ran, so no response was sent
        Assert.DoesNotContain(MockLoggerProvider.LogMessages, m =>
            m.Category.Contains("McpServer") && m.Message.Contains("sending message", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AddIncomingMessageFilter_CallsNext_LogsSendingResponse()
    {
        ServiceCollection.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Debug));

        McpServerBuilder
            .WithMessageFilters(filters => filters.AddIncomingFilter((next) => (context, cancellationToken) =>
            {
                // Pass through - handler runs, response is sent
                return next(context, cancellationToken);
            }))
            .WithTools<TestTool>();

        StartServer();

        await using McpClient client = await CreateMcpClientForServer();

        // Clear any logs from initialization
        while (MockLoggerProvider.LogMessages.TryDequeue(out _)) { }

        await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        // The handler ran and sent a response, producing a "sending message" log from the server
        Assert.Contains(MockLoggerProvider.LogMessages, m =>
            m.Category.Contains("McpServer") && m.Message.Contains("sending message", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AddIncomingMessageFilter_Items_Flow_To_Request_Filters()
    {
        string? capturedValue = null;

        McpServerBuilder
            .WithMessageFilters(filters => filters.AddIncomingFilter((next) => async (context, cancellationToken) =>
            {
                // Set an item in the message filter
                if (context.JsonRpcMessage is JsonRpcRequest request && request.Method == RequestMethods.ToolsList)
                {
                    context.Items["messageFilterKey"] = "messageFilterValue";
                }
                await next(context, cancellationToken);
            }))
            .WithRequestFilters(filters => filters.AddListToolsFilter((next) => async (request, cancellationToken) =>
            {
                // Read the item in the request-specific filter
                if (request.Items.TryGetValue("messageFilterKey", out var value))
                {
                    capturedValue = value as string;
                }
                return await next(request, cancellationToken);
            }))
            .WithTools<TestTool>();

        StartServer();

        await using McpClient client = await CreateMcpClientForServer();

        await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("messageFilterValue", capturedValue);
    }

    [Fact]
    public async Task AddIncomingMessageFilter_Items_Flow_To_CallTool_Handler()
    {
        object? capturedValue = null;

        McpServerBuilder
            .WithMessageFilters(filters => filters.AddIncomingFilter((next) => async (context, cancellationToken) =>
            {
                // Set an item in the message filter for CallTool requests
                if (context.JsonRpcMessage is JsonRpcRequest request && request.Method == RequestMethods.ToolsCall)
                {
                    context.Items["toolContextKey"] = 42;
                }
                await next(context, cancellationToken);
            }))
            .WithRequestFilters(filters => filters.AddCallToolFilter((next) => async (request, cancellationToken) =>
            {
                // Read the item in the call tool filter
                if (request.Items.TryGetValue("toolContextKey", out var value))
                {
                    capturedValue = value;
                }
                return await next(request, cancellationToken);
            }))
            .WithTools<SimpleTool>();

        StartServer();

        await using McpClient client = await CreateMcpClientForServer();

        await client.CallToolAsync("simple-tool", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(42, capturedValue);
    }

    [Fact]
    public async Task AddIncomingMessageFilter_User_Flows_To_CallTool_Handler()
    {
        ClaimsPrincipal? capturedUser = null;

        McpServerBuilder
            .WithMessageFilters(filters => filters.AddIncomingFilter((next) => async (context, cancellationToken) =>
            {
                // Set a custom user in the message filter for CallTool requests
                if (context.JsonRpcMessage is JsonRpcRequest request && request.Method == RequestMethods.ToolsCall)
                {
                    var claims = new[] { new Claim(ClaimTypes.Name, "TestUser"), new Claim(ClaimTypes.Role, "Admin") };
                    var identity = new ClaimsIdentity(claims, "TestAuth");
                    context.User = new ClaimsPrincipal(identity);
                }
                await next(context, cancellationToken);
            }))
            .WithRequestFilters(filters => filters.AddCallToolFilter((next) => async (request, cancellationToken) =>
            {
                // Read the user in the call tool filter
                capturedUser = request.User;
                return await next(request, cancellationToken);
            }))
            .WithTools<SimpleTool>();

        StartServer();

        await using McpClient client = await CreateMcpClientForServer();

        await client.CallToolAsync("simple-tool", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(capturedUser);
        Assert.Equal("TestUser", capturedUser.Identity?.Name);
        Assert.True(capturedUser.IsInRole("Admin"));
    }

    [Fact]
    public async Task AddIncomingMessageFilter_Items_Preserved_When_Context_Replaced()
    {
        object? firstFilterValue = null;
        object? secondFilterValue = null;

        McpServerBuilder
            .WithMessageFilters(filters =>
            {
                filters.AddIncomingFilter((next) => async (context, cancellationToken) =>
                {
                    // First filter sets an item
                    if (context.JsonRpcMessage is JsonRpcRequest request && request.Method == RequestMethods.ToolsList)
                    {
                        context.Items["firstFilterKey"] = "firstFilterValue";
                    }
                    await next(context, cancellationToken);
                });

                filters.AddIncomingFilter((next) => async (context, cancellationToken) =>
                {
                    // Second filter creates a new context with a new JsonRpcRequest and adds an item
                    if (context.JsonRpcMessage is JsonRpcRequest request && request.Method == RequestMethods.ToolsList)
                    {
                        var newRequest = new JsonRpcRequest
                        {
                            Id = request.Id,
                            Method = RequestMethods.ToolsList,
                            Params = request.Params,
                            Context = new JsonRpcMessageContext { RelatedTransport = request.Context?.RelatedTransport },
                        };

                        var newContext = new MessageContext(context.Server, newRequest);
                        newContext.Items["secondFilterKey"] = "secondFilterValue";

                        await next(newContext, cancellationToken);
                        return;
                    }
                    await next(context, cancellationToken);
                });
            })
            .WithRequestFilters(filters => filters.AddListToolsFilter((next) => async (request, cancellationToken) =>
            {
                // Request filter should see items from message filters
                request.Items.TryGetValue("firstFilterKey", out firstFilterValue);
                request.Items.TryGetValue("secondFilterKey", out secondFilterValue);
                return await next(request, cancellationToken);
            }))
            .WithTools<TestTool>();

        StartServer();

        await using McpClient client = await CreateMcpClientForServer();

        await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Null(firstFilterValue);
        Assert.Equal("secondFilterValue", secondFilterValue);
    }

    [Fact]
    public async Task AddIncomingMessageFilter_Items_Flow_Through_Multiple_Request_Filters()
    {
        var observedValues = new List<string>();

        McpServerBuilder
            .WithMessageFilters(filters => filters.AddIncomingFilter((next) => async (context, cancellationToken) =>
            {
                if (context.JsonRpcMessage is JsonRpcRequest request && request.Method == RequestMethods.ToolsList)
                {
                    context.Items["sharedKey"] = "fromMessageFilter";
                }
                await next(context, cancellationToken);
            }))
            .WithRequestFilters(filters =>
            {
                filters.AddListToolsFilter((next) => async (request, cancellationToken) =>
                {
                    // First request filter reads and modifies
                    if (request.Items.TryGetValue("sharedKey", out var value))
                    {
                        observedValues.Add((string)value!);
                        request.Items["sharedKey"] = "modifiedByFilter1";
                    }
                    return await next(request, cancellationToken);
                });

                filters.AddListToolsFilter((next) => async (request, cancellationToken) =>
                {
                    // Second request filter should see modified value
                    if (request.Items.TryGetValue("sharedKey", out var value))
                    {
                        observedValues.Add((string)value!);
                    }
                    return await next(request, cancellationToken);
                });
            })
            .WithTools<TestTool>();

        StartServer();

        await using McpClient client = await CreateMcpClientForServer();

        await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, observedValues.Count);
        Assert.Equal("fromMessageFilter", observedValues[0]);
        Assert.Equal("modifiedByFilter1", observedValues[1]);
    }

    [Fact]
    public async Task AddIncomingMessageFilter_ThrowingOnClientResponse_FailsPendingServerRequest()
    {
        RequestId? serverPingId = null;

        McpServerBuilder
            .WithMessageFilters(filters =>
            {
                filters.AddOutgoingFilter(next => (context, cancellationToken) =>
                {
                    if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.Ping } req)
                    {
                        serverPingId = req.Id;
                    }

                    return next(context, cancellationToken);
                });
                filters.AddIncomingFilter(next => (context, cancellationToken) =>
                {
                    if (context.JsonRpcMessage is JsonRpcResponse resp && resp.Id == serverPingId)
                    {
                        throw new InvalidOperationException("Rejected client response");
                    }

                    return next(context, cancellationToken);
                });
            })
            .WithTools<TestTool>();

        StartServer();

        await using McpClient client = await CreateMcpClientForServer(new McpClientOptions
        {
            ProtocolVersion = "2025-11-25",
        });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Server.SendRequestAsync(
                new JsonRpcRequest { Method = RequestMethods.Ping },
                TestContext.Current.CancellationToken));
        Assert.Equal("Rejected client response", ex.Message);
    }

    [Fact]
    public async Task AddIncomingMessageFilter_ThrowingAfterNext_DoesNotSendDuplicateErrorResponse()
    {
        int repliesSentForListTools = 0;
        RequestId? listToolsId = null;
        var postThrowReached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        McpServerBuilder
            .WithMessageFilters(filters =>
            {
                filters.AddIncomingFilter(next => async (context, cancellationToken) =>
                {
                    if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsList } req)
                    {
                        listToolsId = req.Id;
                        await next(context, cancellationToken);
                        postThrowReached.TrySetResult(true);
                        throw new InvalidOperationException("Post-response failure");
                    }

                    await next(context, cancellationToken);
                });
                filters.AddOutgoingFilter(next => (context, cancellationToken) =>
                {
                    if (context.JsonRpcMessage is JsonRpcMessageWithId msg && msg.Id == listToolsId)
                    {
                        Interlocked.Increment(ref repliesSentForListTools);
                    }

                    return next(context, cancellationToken);
                });
            })
            .WithTools<TestTool>();

        StartServer();

        await using McpClient client = await CreateMcpClientForServer();

        var tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Single(tools);

        await postThrowReached.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);

        // Follow-up round-trip ensures any erroneous duplicate error would have been flushed.
        await client.CallToolAsync("test_tool_method", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, repliesSentForListTools);
    }

    public sealed class TestTool
    {
        [McpServerTool]
        public static string TestToolMethod()
        {
            return "test result";
        }
    }

    public sealed class TestPrompt
    {
        [McpServerPrompt]
        public static Task<GetPromptResult> TestPromptMethod()
        {
            return Task.FromResult(new GetPromptResult
            {
                Description = "Test prompt",
                Messages = [new() { Role = Role.User, Content = new TextContentBlock { Text = "Test" } }]
            });
        }
    }

    public sealed class TestResource
    {
        [McpServerResource(UriTemplate = "test://resource/{id}")]
        public static string TestResourceMethod(string id)
        {
            return $"Test resource for ID: {id}";
        }
    }

    public sealed class ProgressTool
    {
        [McpServerTool(Name = "progress-tool")]
        public static async Task<string> ReportProgress(
            McpServer server,
            RequestContext<CallToolRequestParams> context,
            CancellationToken cancellationToken)
        {
            if (context.Params.ProgressToken is { } token)
            {
                await server.NotifyProgressAsync(token, new ProgressNotificationValue
                {
                    Progress = 0,
                    Total = 2,
                    Message = "starting",
                }, cancellationToken: cancellationToken);

                await server.NotifyProgressAsync(token, new ProgressNotificationValue
                {
                    Progress = 1,
                    Total = 2,
                    Message = "running",
                }, cancellationToken: cancellationToken);
            }

            return "done";
        }
    }

    public sealed class SimpleTool
    {
        [McpServerTool(Name = "simple-tool")]
        public static string Execute()
        {
            return "success";
        }
    }

    public sealed class SamplingTool
    {
        [McpServerTool(Name = "sampling-tool")]
        public static async Task<string> SampleAsync(McpServer server, string prompt, CancellationToken cancellationToken)
        {
            var result = await server.SampleAsync(new CreateMessageRequestParams
            {
                Messages = [new SamplingMessage { Role = Role.User, Content = [new TextContentBlock { Text = prompt }] }],
                MaxTokens = 100,
            }, cancellationToken);

            return $"Sampled: {Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text}";
        }
    }
}
