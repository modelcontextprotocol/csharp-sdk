#if NET
using EverythingServer.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ModelContextProtocol.Tests.Utils;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace ModelContextProtocol.Tests.Samples;

/// <summary>
/// The EverythingServer stdio host registers <see cref="EverythingServerExtensions.WithholdListenResourceSubscriptions"/>
/// so that the SDK's built-in <c>subscriptions/listen</c> handler doesn't acknowledge resource subscriptions the sample
/// can't update on 2026-07-28 (#1930). These tests run the sample's handlers with that filter over an in-memory stream.
/// </summary>
public class EverythingServerListenFilterTests : ClientServerTestBase
{
    private const string ResourceUri = "test://direct/text/resource";

    private readonly ConcurrentDictionary<string, byte> _stdioSubscriptions = new();
    private readonly TaskCompletionSource _listenHandled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public EverythingServerListenFilterTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper, startServer: false)
    {
        // The sample's tools rely on reflection-based serialization, which the net11.0 test build disables.
        Assert.SkipUnless(JsonSerializer.IsReflectionEnabledByDefault, "The EverythingServer sample requires reflection-based serialization.");

        McpServerBuilder
            .AddEverythingMcpHandlers(new() { ["stdio"] = _stdioSubscriptions })
            .WithholdListenResourceSubscriptions()
            // Registered after the sample's filter, so it runs inside it: next completes once the server has
            // finished handling the request, which for subscriptions/listen means the subscription has ended.
            .WithMessageFilters(filters => filters.AddIncomingFilter(next => async (context, cancellationToken) =>
            {
                try
                {
                    await next(context, cancellationToken);
                }
                finally
                {
                    if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.SubscriptionsListen })
                    {
                        _listenHandled.TrySetResult();
                    }
                }
            }));
        StartServer();
    }

    [Fact]
    public async Task Listen_WithholdsResourceSubscriptions_AndStillGrantsListChanged()
    {
        await using McpClient client = await CreateJuly2026ClientAsync();
        using var listenCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var (listenTask, granted) = await ListenAsync(client, ToolsAndResourceRequest(), listenCts.Token);

        Assert.False(granted.ContainsKey("resourceSubscriptions"), granted.ToJsonString());
        Assert.True((bool?)granted["toolsListChanged"], granted.ToJsonString());

        await CancelListenAsync(listenCts, listenTask);
    }

    [Fact]
    public async Task Listen_StillDeliversListChanged_AndEndsWhenCancelled()
    {
        await using McpClient client = await CreateJuly2026ClientAsync();
        var toolsChannel = Channel.CreateUnbounded<JsonRpcNotification>();
        await using var toolsReg = client.RegisterNotificationHandler(NotificationMethods.ToolListChangedNotification,
            (notification, _) => { toolsChannel.Writer.TryWrite(notification); return default; });

        // An explicit id lets the test cancel the request the way a stdio client does: with notifications/cancelled.
        var listenId = new RequestId("everything-listen");
        using var listenCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var (listenTask, _) = await ListenAsync(client, ToolsAndResourceRequest(), listenCts.Token, listenId);

        var tools = ServiceProvider.GetRequiredService<IOptions<McpServerOptions>>().Value.ToolCollection!;
        tools.Add(McpServerTool.Create([McpServerTool(Name = "added_while_listening")] () => "1"));
        await toolsChannel.Reader.ReadAsync(TestContext.Current.CancellationToken);

        await client.SendMessageAsync(new JsonRpcNotification
        {
            Method = NotificationMethods.CancelledNotification,
            Params = JsonSerializer.SerializeToNode(
                new CancelledNotificationParams { RequestId = listenId },
                McpJsonUtilities.DefaultOptions),
        }, TestContext.Current.CancellationToken);
        await _listenHandled.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);

        // With the subscription gone, a 2026-07-28 client gets no list-changed notification. The change notification is
        // sent synchronously during Add, so any erroneous one is buffered before the ListTools round-trip returns.
        tools.Add(McpServerTool.Create([McpServerTool(Name = "added_after_cancel")] () => "2"));
        await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        toolsChannel.Writer.Complete();
        Assert.False(await toolsChannel.Reader.WaitToReadAsync(TestContext.Current.CancellationToken));

        // A cancelled request gets no response, so unblock the client side.
        await CancelListenAsync(listenCts, listenTask);
    }

    [Theory]
    [InlineData("\"test://direct/text/resource\"")]
    [InlineData("[42]")]
    public async Task Listen_WithMalformedResourceSubscriptions_IsStillRejected(string resourceSubscriptions)
    {
        await using McpClient client = await CreateJuly2026ClientAsync();

        // The filter passes these through untouched, so the SDK's own deserialization rejects them. The error code is
        // the SDK's choice, so it isn't asserted here. If the request were accepted instead, the subscription would stay
        // open, so the timeout turns that into a failure rather than a hang.
        var notifications = new JsonObject { ["resourceSubscriptions"] = JsonNode.Parse(resourceSubscriptions) };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TestConstants.DefaultTimeout);
        await Assert.ThrowsAsync<McpProtocolException>(() => SendListenAsync(client, notifications, cts.Token));
    }

    [Theory]
    [InlineData("[null, \"test://direct/text/resource\"]")]
    [InlineData("[null]")]
    public async Task Listen_WithNullResourceSubscription_IsRejectedByFilter(string resourceSubscriptions)
    {
        await using McpClient client = await CreateJuly2026ClientAsync();

        // The SDK accepts null entries, so the filter rejects these itself. As above, an accepted request would stay
        // open, so the timeout turns that into a failure rather than a hang.
        var notifications = new JsonObject { ["resourceSubscriptions"] = JsonNode.Parse(resourceSubscriptions) };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TestConstants.DefaultTimeout);
        var exception = await Assert.ThrowsAsync<McpProtocolException>(() => SendListenAsync(client, notifications, cts.Token));
        Assert.Equal(McpErrorCode.InvalidParams, exception.ErrorCode);
    }

    [Fact]
    public async Task LegacySubscribe_StillReceivesResourceUpdates()
    {
        await using McpClient client = await CreateMcpClientForServer(new McpClientOptions
        {
            ProtocolVersion = McpProtocolVersions.November2025ProtocolVersion,
        });

        var updated = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var subscription = await client.SubscribeToResourceAsync(ResourceUri,
            (notification, _) => { updated.TrySetResult(notification.Uri); return default; },
            cancellationToken: TestContext.Current.CancellationToken);

        // The stdio host runs this sender as a hosted service; its first pass sends an update for every subscribed URI.
        using var sender = new SubscriptionMessageSender(Server, _stdioSubscriptions);
        await sender.StartAsync(TestContext.Current.CancellationToken);

        Assert.Equal(ResourceUri, await updated.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken));

        await sender.StopAsync(TestContext.Current.CancellationToken);
    }

    private Task<McpClient> CreateJuly2026ClientAsync() =>
        CreateMcpClientForServer(new McpClientOptions { ProtocolVersion = McpProtocolVersions.July2026ProtocolVersion });

    private static JsonObject ToolsAndResourceRequest() => new()
    {
        ["toolsListChanged"] = true,
        ["resourceSubscriptions"] = new JsonArray(ResourceUri),
    };

    private static async Task<(Task ListenTask, JsonObject Granted)> ListenAsync(
        McpClient client, JsonObject notifications, CancellationToken cancellationToken, RequestId requestId = default)
    {
        var ack = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var ackReg = client.RegisterNotificationHandler(NotificationMethods.SubscriptionsAcknowledgedNotification,
            (notification, _) => { ack.TrySetResult((JsonObject)notification.Params!["notifications"]!); return default; });

        var listenTask = SendListenAsync(client, notifications, cancellationToken, requestId);
        return (listenTask, await ack.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken));
    }

    private static Task SendListenAsync(
        McpClient client, JsonObject notifications, CancellationToken cancellationToken, RequestId requestId = default)
    {
        var request = new JsonRpcRequest
        {
            Method = RequestMethods.SubscriptionsListen,
            Params = new JsonObject { ["notifications"] = notifications },
        };

        if (requestId.Id is not null)
        {
            request.Id = requestId;
        }

        return client.SendRequestAsync(request, cancellationToken);
    }

    private static async Task CancelListenAsync(CancellationTokenSource listenCts, Task listenTask)
    {
        await listenCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listenTask);
    }
}
#endif
