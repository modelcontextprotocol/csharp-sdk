#if NET
using EverythingServer.Core;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Tests.Utils;
using System.Collections.Concurrent;
using System.Text.Json;

namespace ModelContextProtocol.Tests.Samples;

/// <summary>
/// The EverythingServer sample's <c>resources/subscribe</c> handler, shared by its HTTP and stdio hosts, samples the client
/// only when the client supports sampling, and records the subscription only after sampling succeeds. These tests run the
/// sample's handlers over an in-memory stream, with the subscription tracking the stdio host uses.
/// </summary>
public class EverythingServerSubscriptionTests : ClientServerTestBase
{
    private const string ResourceUri = "test://direct/text/resource";

    private readonly ConcurrentDictionary<string, byte> _stdioSubscriptions = new();

    public EverythingServerSubscriptionTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper, startServer: false)
    {
        // The sample's tools rely on reflection-based serialization, which the net11.0 test build disables.
        Assert.SkipUnless(JsonSerializer.IsReflectionEnabledByDefault, "The EverythingServer sample requires reflection-based serialization.");

        McpServerBuilder.AddEverythingMcpHandlers(new() { ["stdio"] = _stdioSubscriptions });
        StartServer();
    }

    [Theory]
    [InlineData(McpProtocolVersions.November2024ProtocolVersion)]
    [InlineData(McpProtocolVersions.March2025ProtocolVersion)]
    [InlineData(McpProtocolVersions.June2025ProtocolVersion)]
    [InlineData(McpProtocolVersions.November2025ProtocolVersion)]
    public async Task Subscribe_WithoutSampling_DeliversUpdates(string protocolVersion)
    {
        // No sampling handler, so the client doesn't advertise sampling and the server must not ask for it.
        await using McpClient client = await CreateMcpClientForServer(new McpClientOptions { ProtocolVersion = protocolVersion });

        var updated = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var subscription = await client.SubscribeToResourceAsync(ResourceUri,
            (notification, _) => { updated.TrySetResult(notification.Uri); return default; },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(_stdioSubscriptions.ContainsKey(ResourceUri));

        // The stdio host runs this sender as a hosted service; its first pass sends an update for every subscribed URI.
        using var sender = new SubscriptionMessageSender(Server, _stdioSubscriptions);
        await sender.StartAsync(TestContext.Current.CancellationToken);

        Assert.Equal(ResourceUri, await updated.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken));

        await sender.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Subscribe_OnJuly2026_IsRejected_AndRecordsNothing()
    {
        // 2026-07-28 removed resources/subscribe; resource subscriptions go through subscriptions/listen instead, which
        // the stdio host doesn't grant (see EverythingServerListenFilterTests).
        await using McpClient client = await CreateMcpClientForServer(new McpClientOptions
        {
            ProtocolVersion = McpProtocolVersions.July2026ProtocolVersion,
        });

        var ex = await Assert.ThrowsAsync<McpProtocolException>(() =>
            client.SubscribeToResourceAsync(ResourceUri, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(McpErrorCode.MethodNotFound, ex.ErrorCode);
        Assert.Empty(_stdioSubscriptions);
    }

    [Fact]
    public async Task Subscribe_WithSampling_SamplesOnce_ThenRecords()
    {
        var samplingRequests = new ConcurrentQueue<CreateMessageRequestParams?>();
        var options = new McpClientOptions { ProtocolVersion = McpProtocolVersions.November2025ProtocolVersion };
        options.Handlers.SamplingHandler = (request, _, _) =>
        {
            samplingRequests.Enqueue(request);
            return ValueTask.FromResult(new CreateMessageResult
            {
                Model = "test-model",
                Role = Role.Assistant,
                Content = [new TextContentBlock { Text = "ok" }],
            });
        };
        await using McpClient client = await CreateMcpClientForServer(options);

        await client.SubscribeToResourceAsync(ResourceUri, cancellationToken: TestContext.Current.CancellationToken);

        var request = Assert.Single(samplingRequests);
        Assert.Contains(ResourceUri, JsonSerializer.Serialize(request, McpJsonUtilities.DefaultOptions));
        Assert.True(_stdioSubscriptions.ContainsKey(ResourceUri));
    }

    [Fact]
    public async Task Subscribe_WhenSamplingFails_LeavesNoSubscription()
    {
        var options = new McpClientOptions { ProtocolVersion = McpProtocolVersions.November2025ProtocolVersion };
        options.Handlers.SamplingHandler = (_, _, _) => throw new InvalidOperationException("Sampling refused by the test client.");
        await using McpClient client = await CreateMcpClientForServer(options);

        await Assert.ThrowsAsync<McpProtocolException>(() =>
            client.SubscribeToResourceAsync(ResourceUri, cancellationToken: TestContext.Current.CancellationToken));

        // The handler has finished before the error response is sent, so nothing can be recorded after this point,
        // and with no subscribed URI the sender has nothing to update.
        Assert.Empty(_stdioSubscriptions);
    }
}
#endif
