using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ModelContextProtocol.Tests.Utils;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ModelContextProtocol.Tests.Client;

public class McpClientMessageFilterTests(ITestOutputHelper outputHelper) : ClientServerTestBase(outputHelper, startServer: false)
{
    private const string LegacyProtocolVersion = "2025-11-25";
    private const string ModernProtocolVersion = "2026-07-28";

    [Fact]
    public async Task OutgoingFilters_ExecuteInRegistrationOrder_BeforeAndAfter()
    {
        McpServerBuilder.WithTools<EchoTools>();
        StartServer();

        List<string> events = [];
        var options = new McpClientOptions();
        options.Filters.Message.OutgoingFilters.Add(next => async (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall })
            {
                events.Add("Filter1.Before");
                await next(context, cancellationToken);
                events.Add("Filter1.After");
            }
            else
            {
                await next(context, cancellationToken);
            }
        });
        options.Filters.Message.OutgoingFilters.Add(next => async (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall })
            {
                events.Add("Filter2.Before");
                await next(context, cancellationToken);
                events.Add("Filter2.After");
            }
            else
            {
                await next(context, cancellationToken);
            }
        });

        await using var client = await CreateMcpClientForServer(options);
        await client.CallToolAsync(
            "echo",
            new Dictionary<string, object?> { ["message"] = "hello" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["Filter1.Before", "Filter2.Before", "Filter2.After", "Filter1.After"], events);
    }

    [Fact]
    public async Task IncomingFilters_ExecuteInRegistrationOrder_BeforeAndAfter()
    {
        McpServerBuilder.WithTools<EchoTools>();
        StartServer();

        List<string> events = [];
        var filter1Completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        RequestId? callToolRequestId = null;

        var options = new McpClientOptions();
        options.Filters.Message.OutgoingFilters.Add(next => (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall } req)
            {
                callToolRequestId = req.Id;
            }

            return next(context, cancellationToken);
        });
        options.Filters.Message.IncomingFilters.Add(next => async (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcResponse resp && resp.Id == callToolRequestId)
            {
                events.Add("Filter1.Before");
                await next(context, cancellationToken);
                events.Add("Filter1.After");
                filter1Completed.TrySetResult(true);
            }
            else
            {
                await next(context, cancellationToken);
            }
        });
        options.Filters.Message.IncomingFilters.Add(next => async (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcResponse resp && resp.Id == callToolRequestId)
            {
                events.Add("Filter2.Before");
                await next(context, cancellationToken);
                events.Add("Filter2.After");
            }
            else
            {
                await next(context, cancellationToken);
            }
        });

        await using var client = await CreateMcpClientForServer(options);
        await client.CallToolAsync(
            "echo",
            new Dictionary<string, object?> { ["message"] = "hello" },
            cancellationToken: TestContext.Current.CancellationToken);

        await filter1Completed.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(["Filter1.Before", "Filter2.Before", "Filter2.After", "Filter1.After"], events);
    }

    [Theory]
    [InlineData(ModernProtocolVersion)]
    [InlineData(LegacyProtocolVersion)]
    public async Task OutgoingFilter_CanAddUpdateRemoveMeta_AndPreservesUnknownMeta(string protocolVersion)
    {
        var serverReceivedMeta = new TaskCompletionSource<JsonObject?>(TaskCreationOptions.RunContinuationsAsynchronously);

        McpServerBuilder
            .WithTools<EchoTools>()
            .WithMessageFilters(filters =>
            {
                filters.AddIncomingFilter(next => (context, cancellationToken) =>
                {
                    if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall } req)
                    {
                        serverReceivedMeta.TrySetResult(req.Params?["_meta"]?.AsObject().DeepClone().AsObject());
                    }

                    return next(context, cancellationToken);
                });
            });
        StartServer();

        var options = new McpClientOptions { ProtocolVersion = protocolVersion };
        options.Filters.Message.OutgoingFilters.Add(next => (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall } req &&
                req.Params is JsonObject paramsObj)
            {
                var meta = paramsObj["_meta"] as JsonObject ?? new JsonObject();
                paramsObj["_meta"] = meta;

                meta["com.example/added"] = "from-filter";
                meta["com.example/updated"] = "new-value";
                meta.Remove("com.example/removed");
            }

            return next(context, cancellationToken);
        });

        await using var client = await CreateMcpClientForServer(options);

        var requestParams = new CallToolRequestParams
        {
            Name = "echo",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["message"] = JsonSerializer.SerializeToElement("hi", McpJsonUtilities.DefaultOptions),
            },
            Meta = new JsonObject
            {
                ["com.example/updated"] = "old-value",
                ["com.example/removed"] = "should-be-removed",
                ["com.example/unknown"] = "preserved",
            },
        };
        await client.CallToolAsync(requestParams, TestContext.Current.CancellationToken);

        var meta = await serverReceivedMeta.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);
        Assert.NotNull(meta);
        Assert.Equal("from-filter", meta["com.example/added"]?.GetValue<string>());
        Assert.Equal("new-value", meta["com.example/updated"]?.GetValue<string>());
        Assert.False(meta.ContainsKey("com.example/removed"));
        Assert.Equal("preserved", meta["com.example/unknown"]?.GetValue<string>());

        if (protocolVersion == ModernProtocolVersion)
        {
            Assert.Equal(ModernProtocolVersion, meta[MetaKeys.ProtocolVersion]?.GetValue<string>());
        }
    }

    [Fact]
    public async Task IncomingFilter_CanModifyResponsePayload()
    {
        McpServerBuilder.WithTools<EchoTools>();
        StartServer();

        RequestId? callToolRequestId = null;
        var options = new McpClientOptions();
        options.Filters.Message.OutgoingFilters.Add(next => (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall } req)
            {
                callToolRequestId = req.Id;
            }

            return next(context, cancellationToken);
        });
        options.Filters.Message.IncomingFilters.Add(next => (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcResponse resp &&
                resp.Id == callToolRequestId &&
                resp.Result is JsonObject resultObj &&
                resultObj["content"] is JsonArray content &&
                content[0] is JsonObject firstBlock)
            {
                firstBlock["text"] = "modified-by-filter";
            }

            return next(context, cancellationToken);
        });

        await using var client = await CreateMcpClientForServer(options);
        var result = await client.CallToolAsync(
            "echo",
            new Dictionary<string, object?> { ["message"] = "original" },
            cancellationToken: TestContext.Current.CancellationToken);

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
        Assert.Equal("modified-by-filter", text.Text);
    }

    [Fact]
    public async Task IncomingFilter_CanReplaceResponseWithError()
    {
        McpServerBuilder.WithTools<EchoTools>();
        StartServer();

        RequestId? callToolRequestId = null;
        var options = new McpClientOptions();
        options.Filters.Message.OutgoingFilters.Add(next => (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall } req)
            {
                callToolRequestId = req.Id;
            }

            return next(context, cancellationToken);
        });
        options.Filters.Message.IncomingFilters.Add(next => (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcResponse resp && resp.Id == callToolRequestId)
            {
                context.JsonRpcMessage = new JsonRpcError
                {
                    Id = resp.Id,
                    Error = new JsonRpcErrorDetail
                    {
                        Code = -31050,
                        Message = "Rejected by client filter",
                    },
                };
            }

            return next(context, cancellationToken);
        });

        await using var client = await CreateMcpClientForServer(options);
        var ex = await Assert.ThrowsAsync<McpProtocolException>(() =>
            client.CallToolAsync(
                "echo",
                new Dictionary<string, object?> { ["message"] = "hello" },
                cancellationToken: TestContext.Current.CancellationToken).AsTask());

        Assert.Equal((McpErrorCode)(-31050), ex.ErrorCode);
        Assert.Contains("Rejected by client filter", ex.Message);
    }

    [Fact]
    public async Task Filters_CanSuppressIncomingAndOutgoingNotifications_WithoutBreakingOperations()
    {
        ConcurrentQueue<string> serverReceivedNotifications = new();
        var serverSawAllowed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        McpServerBuilder
            .WithTools<EchoTools>()
            .WithMessageFilters(filters =>
            {
                filters.AddIncomingFilter(next => (context, cancellationToken) =>
                {
                    if (context.JsonRpcMessage is JsonRpcNotification n &&
                        n.Method.StartsWith("com.example/", StringComparison.Ordinal))
                    {
                        serverReceivedNotifications.Enqueue(n.Method);
                        if (n.Method == "com.example/allowed")
                        {
                            serverSawAllowed.TrySetResult(true);
                        }
                    }

                    return next(context, cancellationToken);
                });
            });
        StartServer();

        var options = new McpClientOptions();
        options.Filters.Message.OutgoingFilters.Add(next => (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcNotification { Method: "com.example/suppressed-out" })
            {
                return Task.CompletedTask;
            }

            return next(context, cancellationToken);
        });
        options.Filters.Message.IncomingFilters.Add(next => (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcNotification { Method: "com.example/suppressed-in" })
            {
                return Task.CompletedTask;
            }

            return next(context, cancellationToken);
        });

        await using var client = await CreateMcpClientForServer(options);

        ConcurrentQueue<string> clientReceivedNotifications = new();
        var clientSawAllowed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var reg1 = client.RegisterNotificationHandler("com.example/suppressed-in", (n, _) =>
        {
            clientReceivedNotifications.Enqueue(n.Method);
            return default;
        });
        await using var reg2 = client.RegisterNotificationHandler("com.example/allowed-in", (n, _) =>
        {
            clientReceivedNotifications.Enqueue(n.Method);
            clientSawAllowed.TrySetResult(true);
            return default;
        });

        await client.SendNotificationAsync("com.example/suppressed-out", TestContext.Current.CancellationToken);
        await client.SendNotificationAsync("com.example/allowed", TestContext.Current.CancellationToken);
        await serverSawAllowed.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);

        await Server.SendNotificationAsync("com.example/suppressed-in", TestContext.Current.CancellationToken);
        await Server.SendNotificationAsync("com.example/allowed-in", TestContext.Current.CancellationToken);
        await clientSawAllowed.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);

        // Subsequent normal request still works cleanly.
        var result = await client.CallToolAsync(
            "echo",
            new Dictionary<string, object?> { ["message"] = "still-works" },
            cancellationToken: TestContext.Current.CancellationToken);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
        Assert.Equal("echo: still-works", text.Text);

        Assert.Equal(["com.example/allowed"], serverReceivedNotifications.ToArray());
        Assert.Equal(["com.example/allowed-in"], clientReceivedNotifications.ToArray());
    }

    [Fact]
    public async Task IncomingFilter_StreamingNotifications_ArriveIndividuallyInOrder()
    {
        var firstNotificationSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondNotificationSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSecondNotification = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        List<int> filterObservedSteps = [];

        McpServerBuilder.WithTools([
            McpServerTool.Create(
                async (McpServer server, CancellationToken ct) =>
                {
                    await server.SendMessageAsync(
                        new JsonRpcNotification { Method = "com.example/step", Params = new JsonObject { ["step"] = 1 } },
                        ct);
                    await allowSecondNotification.Task.WaitAsync(TestConstants.DefaultTimeout, ct);
                    await server.SendMessageAsync(
                        new JsonRpcNotification { Method = "com.example/step", Params = new JsonObject { ["step"] = 2 } },
                        ct);
                    return "done";
                },
                new McpServerToolCreateOptions { Name = "stream_steps" }),
        ]);
        StartServer();

        var options = new McpClientOptions();
        options.Filters.Message.IncomingFilters.Add(next => (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcNotification { Method: "com.example/step" } n &&
                n.Params?["step"]?.GetValue<int>() is int step)
            {
                lock (filterObservedSteps)
                {
                    filterObservedSteps.Add(step);
                }

                if (step == 1)
                {
                    firstNotificationSeen.TrySetResult(true);
                }
                else if (step == 2)
                {
                    secondNotificationSeen.TrySetResult(true);
                }
            }

            return next(context, cancellationToken);
        });

        await using var client = await CreateMcpClientForServer(options);

        var callTask = client.CallToolAsync("stream_steps", cancellationToken: TestContext.Current.CancellationToken).AsTask();

        // First notification must arrive at the filter BEFORE the tool finishes or sends the second notification.
        await firstNotificationSeen.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);
        Assert.False(callTask.IsCompleted);

        allowSecondNotification.TrySetResult(true);
        var result = await callTask;
        await secondNotificationSeen.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
        Assert.Equal("done", text.Text);
        Assert.Equal([1, 2], filterObservedSteps);
    }

    [Fact]
    public async Task IncomingFilter_ThrowingOnResponse_FailsPendingRequestAndRunsOuterCleanup()
    {
        McpServerBuilder.WithTools<EchoTools>();
        StartServer();

        RequestId? callToolRequestId = null;
        var outerCleanupRan = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var options = new McpClientOptions();
        options.Filters.Message.OutgoingFilters.Add(next => (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall } req)
            {
                callToolRequestId = req.Id;
            }

            return next(context, cancellationToken);
        });
        options.Filters.Message.IncomingFilters.Add(next => async (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcResponse resp && resp.Id == callToolRequestId)
            {
                try
                {
                    await next(context, cancellationToken);
                }
                finally
                {
                    outerCleanupRan.TrySetResult(true);
                }
            }
            else
            {
                await next(context, cancellationToken);
            }
        });
        options.Filters.Message.IncomingFilters.Add(next => (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcResponse resp && resp.Id == callToolRequestId)
            {
                throw new InvalidOperationException("Signature check failed");
            }

            return next(context, cancellationToken);
        });

        await using var client = await CreateMcpClientForServer(options);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.CallToolAsync(
                "echo",
                new Dictionary<string, object?> { ["message"] = "hello" },
                cancellationToken: TestContext.Current.CancellationToken).AsTask());

        Assert.Equal("Signature check failed", ex.Message);
        Assert.True(await outerCleanupRan.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task OutgoingFilter_ThrowingOnRequest_PropagatesExceptionAndRunsOuterCleanup()
    {
        McpServerBuilder.WithTools<EchoTools>();
        StartServer();

        bool outerCleanupRan = false;
        var options = new McpClientOptions();
        options.Filters.Message.OutgoingFilters.Add(next => async (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall })
            {
                try
                {
                    await next(context, cancellationToken);
                }
                finally
                {
                    outerCleanupRan = true;
                }
            }
            else
            {
                await next(context, cancellationToken);
            }
        });
        options.Filters.Message.OutgoingFilters.Add(next => (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall })
            {
                throw new InvalidOperationException("Blocked outgoing request");
            }

            return next(context, cancellationToken);
        });

        await using var client = await CreateMcpClientForServer(options);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.CallToolAsync(
                "echo",
                new Dictionary<string, object?> { ["message"] = "hello" },
                cancellationToken: TestContext.Current.CancellationToken).AsTask());

        Assert.Equal("Blocked outgoing request", ex.Message);
        Assert.True(outerCleanupRan);
    }

    [Fact]
    public async Task Filters_SnapshotAtClientCreation_PostCreationMutationDoesNotAffectRunningClient()
    {
        McpServerBuilder.WithTools<EchoTools>();
        StartServer();

        int originalFilterCalls = 0;
        int mutatedFilterCalls = 0;

        var options = new McpClientOptions();
        options.Filters.Message.OutgoingFilters.Add(next => (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall })
            {
                Interlocked.Increment(ref originalFilterCalls);
            }

            return next(context, cancellationToken);
        });

        await using var client = await CreateMcpClientForServer(options);

        // Mutate the options list after client construction.
        options.Filters.Message.OutgoingFilters.Clear();
        options.Filters.Message.OutgoingFilters.Add(next => (context, cancellationToken) =>
        {
            Interlocked.Increment(ref mutatedFilterCalls);
            return next(context, cancellationToken);
        });

        await client.CallToolAsync(
            "echo",
            new Dictionary<string, object?> { ["message"] = "snapshot" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, originalFilterCalls);
        Assert.Equal(0, mutatedFilterCalls);
    }

    [Fact]
    public async Task Filters_ShareStateViaContextItems()
    {
        McpServerBuilder.WithTools<EchoTools>();
        StartServer();

        string? innerSaw = null;
        string? outerSawAfter = null;

        var options = new McpClientOptions();
        options.Filters.Message.OutgoingFilters.Add(next => async (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall })
            {
                context.Items["trace"] = "outer-value";
                await next(context, cancellationToken);
                outerSawAfter = context.Items["trace"] as string;
            }
            else
            {
                await next(context, cancellationToken);
            }
        });
        options.Filters.Message.OutgoingFilters.Add(next => (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall })
            {
                innerSaw = context.Items["trace"] as string;
                context.Items["trace"] = "inner-updated";
            }

            return next(context, cancellationToken);
        });

        await using var client = await CreateMcpClientForServer(options);
        await client.CallToolAsync(
            "echo",
            new Dictionary<string, object?> { ["message"] = "items" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("outer-value", innerSaw);
        Assert.Equal("inner-updated", outerSawAfter);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FilterReturningNullHandler_ThrowsInvalidOperationExceptionDuringCreation(bool incoming)
    {
        McpServerBuilder.WithTools<EchoTools>();
        StartServer();

        var options = new McpClientOptions();
        if (incoming)
        {
            options.Filters.Message.IncomingFilters.Add(_ => null!);
        }
        else
        {
            options.Filters.Message.OutgoingFilters.Add(_ => null!);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateMcpClientForServer(options));
    }

    [Fact]
    public async Task FilterFactories_InvokedOncePerClient_ClosureStatePersistsAcrossMessages()
    {
        McpServerBuilder.WithTools<EchoTools>();
        StartServer();

        int outgoingFactoryCalls = 0;
        int incomingFactoryCalls = 0;
        int capturedOutgoingCount = 0;
        int capturedIncomingCount = 0;

        var options = new McpClientOptions();
        options.Filters.Message.OutgoingFilters.Add(next =>
        {
            Interlocked.Increment(ref outgoingFactoryCalls);
            int localCounter = 0;
            return (context, cancellationToken) =>
            {
                if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall })
                {
                    capturedOutgoingCount = Interlocked.Increment(ref localCounter);
                }

                return next(context, cancellationToken);
            };
        });
        options.Filters.Message.IncomingFilters.Add(next =>
        {
            Interlocked.Increment(ref incomingFactoryCalls);
            int localCounter = 0;
            return (context, cancellationToken) =>
            {
                if (context.JsonRpcMessage is JsonRpcResponse)
                {
                    capturedIncomingCount = Interlocked.Increment(ref localCounter);
                }

                return next(context, cancellationToken);
            };
        });

        await using var client = await CreateMcpClientForServer(options);

        await client.CallToolAsync("echo", new Dictionary<string, object?> { ["message"] = "1" }, cancellationToken: TestContext.Current.CancellationToken);
        await client.CallToolAsync("echo", new Dictionary<string, object?> { ["message"] = "2" }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, outgoingFactoryCalls);
        Assert.Equal(1, incomingFactoryCalls);
        Assert.Equal(2, capturedOutgoingCount);
        Assert.True(capturedIncomingCount >= 2);
    }

    [Fact]
    public async Task OutgoingFilter_SuppressingRequest_FailsPendingRequestInsteadOfHanging()
    {
        McpServerBuilder.WithTools<EchoTools>();
        StartServer();

        var options = new McpClientOptions();
        options.Filters.Message.OutgoingFilters.Add(next => async (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall })
            {
                // Even if the filter emits an unrelated notification, suppressing the request itself must fail the caller.
                await next(
                    new McpClientMessageContext(context.Client, new JsonRpcNotification { Method = "com.example/side-effect" }),
                    cancellationToken);
                return;
            }

            await next(context, cancellationToken);
        });

        await using var client = await CreateMcpClientForServer(options);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.CallToolAsync(
                "echo",
                new Dictionary<string, object?> { ["message"] = "suppressed" },
                cancellationToken: TestContext.Current.CancellationToken).AsTask());
        Assert.Contains(RequestMethods.ToolsCall, ex.Message);
    }

    [Fact]
    public async Task IncomingFilter_SuppressingResponse_FailsPendingRequestInsteadOfHanging()
    {
        McpServerBuilder.WithTools<EchoTools>();
        StartServer();

        RequestId? callToolRequestId = null;

        var options = new McpClientOptions();
        options.Filters.Message.OutgoingFilters.Add(next => (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall } req)
            {
                callToolRequestId = req.Id;
            }

            return next(context, cancellationToken);
        });
        options.Filters.Message.IncomingFilters.Add(next => (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcResponse resp && resp.Id == callToolRequestId)
            {
                return Task.CompletedTask;
            }

            return next(context, cancellationToken);
        });

        await using var client = await CreateMcpClientForServer(options);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.CallToolAsync(
                "echo",
                new Dictionary<string, object?> { ["message"] = "suppressed-response" },
                cancellationToken: TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task Filters_ReplacingJsonRpcMessage_PreservesItemsAndContext()
    {
        McpServerBuilder.WithTools<EchoTools>();
        StartServer();

        string? innerObservedItem = null;
        string? innerObservedRoutingName = null;

        var options = new McpClientOptions();
        options.Filters.Message.OutgoingFilters.Add(next => (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall } req)
            {
                context.Items["correlation"] = "preserved-value";
#pragma warning disable MCPEXP002
                req.Context!.RoutingName = "custom-route";
#pragma warning restore MCPEXP002
            }

            return next(context, cancellationToken);
        });
        options.Filters.Message.OutgoingFilters.Add(next => (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall } req)
            {
                // Replace JsonRpcMessage without setting Context explicitly.
                context.JsonRpcMessage = new JsonRpcRequest
                {
                    Id = req.Id,
                    Method = req.Method,
                    Params = new JsonObject
                    {
                        ["name"] = "echo",
                        ["arguments"] = new JsonObject { ["message"] = "replaced-with-context" },
                    },
                };
            }

            return next(context, cancellationToken);
        });
        options.Filters.Message.OutgoingFilters.Add(next => (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall } req)
            {
                innerObservedItem = context.Items.TryGetValue("correlation", out var val) ? val as string : null;
#pragma warning disable MCPEXP002
                innerObservedRoutingName = req.Context?.RoutingName;
#pragma warning restore MCPEXP002
            }

            return next(context, cancellationToken);
        });

        await using var client = await CreateMcpClientForServer(options);
        var result = await client.CallToolAsync(
            "echo",
            new Dictionary<string, object?> { ["message"] = "original" },
            cancellationToken: TestContext.Current.CancellationToken);

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
        Assert.Equal("echo: replaced-with-context", text.Text);
        Assert.Equal("preserved-value", innerObservedItem);
        Assert.Equal("custom-route", innerObservedRoutingName);
    }

    [Fact]
    public async Task IncomingFilter_ThrowingAfterNextOnServerRequest_DoesNotSendDuplicateReply()
    {
        McpServerBuilder.WithTools<EchoTools>();
        StartServer();

        int outgoingReplies = 0;
        var postThrowReached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var options = new McpClientOptions
        {
#pragma warning disable MCPEXP002
            RequestHandlers =
            [
                new McpClientRequestHandler
                {
                    Method = "com.example/check",
                    Handler = (_, _) => new ValueTask<JsonNode?>(new JsonObject { ["ok"] = true }),
                },
            ],
#pragma warning restore MCPEXP002
        };
        options.Filters.Message.OutgoingFilters.Add(next => (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcResponse or JsonRpcError)
            {
                Interlocked.Increment(ref outgoingReplies);
            }

            return next(context, cancellationToken);
        });
        options.Filters.Message.IncomingFilters.Add(next => async (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: "com.example/check" })
            {
                await next(context, cancellationToken);
                postThrowReached.TrySetResult(true);
                throw new InvalidOperationException("Post-processing failure after reply already sent");
            }

            await next(context, cancellationToken);
        });

        await using var client = await CreateMcpClientForServer(options);

        // Server invokes client request; handler sends JsonRpcResponse, then filter throws after next.
        var response = await Server.SendRequestAsync(
            new JsonRpcRequest { Method = "com.example/check" },
            TestContext.Current.CancellationToken);
        Assert.True(response.Result?["ok"]?.GetValue<bool>());
        await postThrowReached.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);

        // Make another request to ensure any erroneous second reply would have been flushed through OutgoingFilters.
        await client.CallToolAsync(
            "echo",
            new Dictionary<string, object?> { ["message"] = "after-throw" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, outgoingReplies);
    }

    [Fact]
    public async Task OutgoingFilter_MrtrInputRequiredRetry_GetsFreshItemsPerAttempt()
    {
        ServiceCollection.Configure<McpServerOptions>(o => o.ProtocolVersion = "2026-07-28");
        McpServerBuilder.WithTools([
            McpServerTool.Create(
                async (McpServer server, CancellationToken ct) =>
                {
                    var elicitResult = await server.ElicitAsync(
                        new ElicitRequestParams { Message = "Confirm", RequestedSchema = new() },
                        ct);
                    return $"action:{elicitResult.Action}";
                },
                new McpServerToolCreateOptions { Name = "elicit_tool" }),
        ]);
        StartServer();

        int attemptCount = 0;

        var options = new McpClientOptions
        {
            ProtocolVersion = "2026-07-28",
            Handlers = new McpClientHandlers
            {
                ElicitationHandler = (_, _) => new ValueTask<ElicitResult>(new ElicitResult { Action = "accept" }),
            },
        };
        options.Filters.Message.OutgoingFilters.Add(next => (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall })
            {
                int attempt = Interlocked.Increment(ref attemptCount);
                // Using Items.Add (rather than indexer) would throw ArgumentException if retry reused prior attempt's Items.
                context.Items.Add("attempt", attempt);
            }

            return next(context, cancellationToken);
        });

        await using var client = await CreateMcpClientForServer(options);
        var result = await client.CallToolAsync("elicit_tool", cancellationToken: TestContext.Current.CancellationToken);

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
        Assert.Equal("action:accept", text.Text);
        Assert.Equal(2, attemptCount);
    }

    private sealed class EchoTools
    {
        [McpServerTool(Name = "echo"), Description("Echoes the input message.")]
        public static string Echo(string message) => $"echo: {message}";
    }
}

public class McpClientMessageFilterValidationTests(ITestOutputHelper outputHelper) : LoggedTest(outputHelper)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NullFilter_FailsFastBeforeTransportConnect(bool incoming)
    {
        var transport = new TrackingClientTransport();
        var options = new McpClientOptions();
        if (incoming)
        {
            options.Filters.Message.IncomingFilters.Add(null!);
        }
        else
        {
            options.Filters.Message.OutgoingFilters.Add(null!);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            McpClient.CreateAsync(transport, options, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, transport.ConnectCount);

        var resumeOptions = new ResumeClientSessionOptions
        {
            ServerCapabilities = new(),
            ServerInfo = new() { Name = "test", Version = "1.0" },
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            McpClient.ResumeSessionAsync(transport, resumeOptions, options, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, transport.ConnectCount);
    }

    [Fact]
    public void FilterContainers_RejectNullValues()
    {
        var options = new McpClientOptions();
        Assert.Throws<ArgumentNullException>(() => options.Filters = null!);
        Assert.Throws<ArgumentNullException>(() => options.Filters.Message = null!);
        Assert.Throws<ArgumentNullException>(() => options.Filters.Message.IncomingFilters = null!);
        Assert.Throws<ArgumentNullException>(() => options.Filters.Message.OutgoingFilters = null!);
    }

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
