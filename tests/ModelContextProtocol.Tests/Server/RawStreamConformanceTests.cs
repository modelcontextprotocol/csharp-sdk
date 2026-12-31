#if !NET472
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ModelContextProtocol.Tests.Utils;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ModelContextProtocol.Tests.Server;

/// <summary>
/// Wire-format conformance tests for <see cref="McpServer"/> driven directly against the underlying
/// stream — without going through <see cref="ModelContextProtocol.Client.McpClient"/>. This exercises the
/// SEP-2575 (no initialize handshake) and SEP-2567 (server/discover, no session id) flows by hand-crafting JSON-RPC
/// messages and asserting on the exact responses the server emits.
/// </summary>
/// <remarks>
/// The tests use a paired <see cref="Pipe"/> the way <see cref="ClientServerTestBase"/> does, but instead
/// of constructing an <c>McpClient</c> we read and write JSON-RPC envelopes directly. This is the closest
/// approximation we have to a third-party / non-SDK client and is what conformance tooling will exercise.
/// </remarks>
public sealed class RawStreamConformanceTests : LoggedTest, IAsyncDisposable
{

    private readonly Pipe _clientToServer = new();
    private readonly Pipe _serverToClient = new();
    private readonly CancellationTokenSource _cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
    private readonly Task _serverTask;
    private readonly ServiceProvider _services;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;

    public RawStreamConformanceTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(XunitLoggerProvider));
        services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation { Name = "raw-conformance-server", Version = "1.0.0" };
            })
            .WithStreamServerTransport(_clientToServer.Reader.AsStream(), _serverToClient.Writer.AsStream())
            .WithTools([
                McpServerTool.Create((string text) => $"echo:{text}", new() { Name = "echo" }),
            ]);

        _services = services.BuildServiceProvider(validateScopes: true);
        var server = _services.GetRequiredService<McpServer>();
        _serverTask = server.RunAsync(_cts.Token);

        _writer = new StreamWriter(_clientToServer.Writer.AsStream(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        _reader = new StreamReader(_serverToClient.Reader.AsStream(), Encoding.UTF8);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _clientToServer.Writer.Complete();
        _serverToClient.Writer.Complete();
        try { await _serverTask; } catch { /* expected on cancellation */ }
        await _services.DisposeAsync();
        _cts.Dispose();
        Dispose();
    }

    private async Task SendAsync(string json) => await _writer.WriteLineAsync(json);

    private async Task<JsonNode> ReadAsync()
    {
        var line = await _reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
        Assert.NotNull(line);
        return JsonNode.Parse(line!)!;
    }

    private static string July2026ProtocolMetaFragment(string protocolVersion = McpProtocolVersions.July2026ProtocolVersion) =>
        @"""_meta"":{""io.modelcontextprotocol/protocolVersion"":""" + protocolVersion +
        @""",""io.modelcontextprotocol/clientInfo"":{""name"":""raw"",""version"":""1.0""}," +
        @"""io.modelcontextprotocol/clientCapabilities"":{}}";

    [Fact]
    public async Task ServerDiscover_ReturnsSupportedVersionsIncludingJuly2026Protocol()
    {
        await SendAsync(@"{""jsonrpc"":""2.0"",""id"":1,""method"":""server/discover"",""params"":{" + July2026ProtocolMetaFragment() + "}}");

        var response = await ReadAsync();
        Assert.Equal("2.0", response["jsonrpc"]!.GetValue<string>());
        Assert.Equal(1, response["id"]!.GetValue<int>());

        var result = response["result"];
        Assert.NotNull(result);

        var supportedVersions = result!["supportedVersions"]!.AsArray()
            .Select(n => n!.GetValue<string>())
            .ToList();
        Assert.Contains(McpProtocolVersions.July2026ProtocolVersion, supportedVersions);

        // Capabilities are mandatory in DiscoverResult; server identity is result metadata.
        Assert.NotNull(result["capabilities"]);
        Assert.Null(result["serverInfo"]);
        Assert.Equal("raw-conformance-server", result["_meta"]![MetaKeys.ServerInfo]!["name"]!.GetValue<string>());

        // Spec PR #2855 makes ttlMs and cacheScope required on DiscoverResult; the server emits the
        // safest defaults (immediately stale, not shareable) when the application hasn't customized.
        Assert.Equal(JsonValueKind.Number, result["ttlMs"]!.GetValueKind());
        Assert.Equal(0, result["ttlMs"]!.GetValue<long>());
        Assert.Equal("private", result["cacheScope"]!.GetValue<string>());
    }

    [Fact]
    public async Task July2026ProtocolToolsCall_WithoutInitialize_Succeeds_WhenFullMetaProvided()
    {
        // Spec: under SEP-2575 the client may skip server/discover and go straight to a normal RPC, as long
        // as every request carries the full _meta envelope with protocolVersion, clientInfo and capabilities.
        await SendAsync(
            @"{""jsonrpc"":""2.0"",""id"":42,""method"":""tools/call"",""params"":{""name"":""echo"",""arguments"":{""text"":""hello""}," +
            July2026ProtocolMetaFragment() + "}}");

        var response = await ReadAsync();
        Assert.Equal(42, response["id"]!.GetValue<int>());
        var result = response["result"];
        Assert.NotNull(result);
        var content = result!["content"]!.AsArray();
        Assert.Single(content);
        Assert.Equal("echo:hello", content[0]!["text"]!.GetValue<string>());
        Assert.Equal("raw-conformance-server", result["_meta"]![MetaKeys.ServerInfo]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task July2026ProtocolRequest_WithUnsupportedProtocolVersion_ReturnsMinus32022WithSupported()
    {
        // Server should respond with UnsupportedProtocolVersionError (-32022) and a data.supported[] list.
        await SendAsync(
            @"{""jsonrpc"":""2.0"",""id"":7,""method"":""tools/call"",""params"":{""name"":""echo"",""arguments"":{""text"":""x""}," +
            July2026ProtocolMetaFragment("9999-99-99") + "}}");

        var response = await ReadAsync();
        Assert.Equal(7, response["id"]!.GetValue<int>());
        var error = response["error"];
        Assert.NotNull(error);
        Assert.Equal((int)McpErrorCode.UnsupportedProtocolVersion, error!["code"]!.GetValue<int>());

        var data = error["data"];
        Assert.NotNull(data);
        Assert.Equal("9999-99-99", data!["requested"]!.GetValue<string>());
        var supported = data["supported"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Equal([McpProtocolVersions.July2026ProtocolVersion], supported);
    }

    [Fact]
    public async Task InitializeHandshake_StillWorks_OnJuly2026ProtocolDefaultServer()
    {
        // Dual-path: a default server must still accept the initialize handshake from clients that
        // don't speak the 2026-07-28 per-request metadata path.
        await SendAsync(@"{""jsonrpc"":""2.0"",""id"":1,""method"":""initialize"",""params"":{""protocolVersion"":""2025-11-25"",""capabilities"":{},""clientInfo"":{""name"":""initialize-handshake"",""version"":""1.0""}}}");

        var response = await ReadAsync();
        Assert.Equal(1, response["id"]!.GetValue<int>());
        var result = response["result"];
        Assert.NotNull(result);
        Assert.Equal("2025-11-25", result!["protocolVersion"]!.GetValue<string>());
        Assert.Null(result["_meta"]?[MetaKeys.ServerInfo]);
    }

    [Theory]
    [InlineData("9999-99-99")]
    [InlineData(McpProtocolVersions.July2026ProtocolVersion)]
    public async Task DiscoverProbe_Then_Initialize_Then_ToolsCall_AllSucceed(string probeVersion)
    {
        // A client can time out before receiving even a successful discovery response. Process the probe
        // first to deterministically exercise the ordering that used to reject its initialize fallback.
        await SendAsync(@"{""jsonrpc"":""2.0"",""id"":1,""method"":""server/discover"",""params"":{" + July2026ProtocolMetaFragment(probeVersion) + "}}");
        var discover = await ReadAsync();
        if (probeVersion == McpProtocolVersions.July2026ProtocolVersion)
        {
            Assert.NotNull(discover["result"]);
        }
        else
        {
            Assert.Equal((int)McpErrorCode.UnsupportedProtocolVersion, discover["error"]!["code"]!.GetValue<int>());
        }

        await SendAsync(@"{""jsonrpc"":""2.0"",""id"":2,""method"":""initialize"",""params"":{""protocolVersion"":""2025-11-25"",""capabilities"":{},""clientInfo"":{""name"":""initialize-handshake"",""version"":""1.0""}}}");
        var init = await ReadAsync();
        Assert.NotNull(init["result"]);
        Assert.Equal("2025-11-25", init["result"]!["protocolVersion"]!.GetValue<string>());

        await SendAsync(@"{""jsonrpc"":""2.0"",""method"":""notifications/initialized"",""params"":{}}");

        await SendAsync(@"{""jsonrpc"":""2.0"",""id"":3,""method"":""tools/call"",""params"":{""name"":""echo"",""arguments"":{""text"":""after-init""}}}");
        var call = await ReadAsync();
        Assert.Equal("echo:after-init", call["result"]!["content"]![0]!["text"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Initialize_AfterEstablishedModernRequest_IsRejected(bool discoverFirst)
    {
        if (discoverFirst)
        {
            await SendAsync(@"{""jsonrpc"":""2.0"",""id"":0,""method"":""server/discover"",""params"":{" + July2026ProtocolMetaFragment() + "}}");
            Assert.NotNull((await ReadAsync())["result"]);
        }

        // A modern request locks the session's protocol version. initialize declares nothing on stdio, so
        // without this gate it would force the session back to a handshake version and make the modern
        // _meta on in-flight requests opaque.
        await SendAsync(@"{""jsonrpc"":""2.0"",""id"":1,""method"":""tools/list"",""params"":{" + July2026ProtocolMetaFragment() + "}}");
        var established = await ReadAsync();
        Assert.NotNull(established["result"]);

        await SendAsync(@"{""jsonrpc"":""2.0"",""id"":2,""method"":""initialize"",""params"":{""protocolVersion"":""2025-11-25"",""capabilities"":{},""clientInfo"":{""name"":""initialize-handshake"",""version"":""1.0""}}}");
        var init = await ReadAsync();
        Assert.Equal((int)McpErrorCode.MethodNotFound, init["error"]!["code"]!.GetValue<int>());

        // The session is still modern: a request carrying full per-request metadata keeps working.
        await SendAsync(
            @"{""jsonrpc"":""2.0"",""id"":3,""method"":""tools/call"",""params"":{""name"":""echo"",""arguments"":{""text"":""still-modern""}," +
            July2026ProtocolMetaFragment() + "}}");
        var call = await ReadAsync();
        Assert.Equal("echo:still-modern", call["result"]!["content"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task InputEndOfStream_WithOpenSubscriptionsListen_CompletesRunAsync()
    {
        // Closing the server's input is the stdio shutdown signal. An open subscriptions/listen request,
        // whose handler only completes when cancelled, must not keep RunAsync alive after that (#1914).
        await SendAsync(@"{""jsonrpc"":""2.0"",""id"":1,""method"":""server/discover"",""params"":{" + July2026ProtocolMetaFragment() + "}}");
        Assert.NotNull((await ReadAsync())["result"]);

        await SendAsync(
            @"{""jsonrpc"":""2.0"",""id"":""listen:0"",""method"":""subscriptions/listen"",""params"":{""notifications"":{""toolsListChanged"":true}," +
            July2026ProtocolMetaFragment() + "}}");
        var acknowledgement = await ReadAsync();
        Assert.Equal(NotificationMethods.SubscriptionsAcknowledgedNotification, acknowledgement["method"]!.GetValue<string>());

        _clientToServer.Writer.Complete();

        await _serverTask.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);
        Assert.False(_cts.IsCancellationRequested);
    }

    [Fact]
    public async Task InputEndOfStream_WithOpenCustomSubscriptionsListen_CompletesRunAsync()
    {
        // Same as above, but the stream is owned by a custom SubscriptionsListenHandler that waits for its token.
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var handlerWaiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var transport = new StreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream(), loggerFactory: LoggerFactory);
        await using var server = McpServer.Create(transport, new McpServerOptions
        {
            Handlers = new()
            {
                SubscriptionsListenHandler = async (request, cancellationToken) =>
                {
                    handlerWaiting.TrySetResult(true);
                    var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var registration = cancellationToken.Register(
                        static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true), cancelled);
                    await cancelled.Task;
                    return new EmptyResult();
                },
            },
        }, LoggerFactory);

        var runTask = server.RunAsync(TestContext.Current.CancellationToken);

        using var writer = new StreamWriter(clientToServer.Writer.AsStream(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        await writer.WriteLineAsync(
            @"{""jsonrpc"":""2.0"",""id"":""listen:0"",""method"":""subscriptions/listen"",""params"":{""notifications"":{""toolsListChanged"":true}," +
            July2026ProtocolMetaFragment() + "}}");
        await handlerWaiting.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);

        clientToServer.Writer.Complete();

        await runTask.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(@"{""jsonrpc"":""2.0"",""id"":$id,""result"":{""roots"":[]}}")]
    [InlineData(@"{""jsonrpc"":""2.0"",""id"":$id,""error"":{""code"":-32603,""message"":""no roots""}}")]
    public async Task InputEndOfStream_WithToolAwaitingClientRequest_CompletesRunAsync(string? lastLine)
    {
        // A tool that sends a request to the client (here roots/list) can never get its response once the
        // server's input has ended. That pending request must fail so the handler and RunAsync can finish.
        // A response that arrived before the end of the input must still reach the tool.
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var toolOutcome = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var transport = new StreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream(), loggerFactory: LoggerFactory);
        var options = new McpServerOptions
        {
            ToolCollection =
            [
                McpServerTool.Create(async (McpServer s, CancellationToken ct) =>
                {
                    try
                    {
                        await s.RequestRootsAsync(new ListRootsRequestParams(), ct);
                        toolOutcome.TrySetResult(null);
                    }
                    catch (Exception e)
                    {
                        toolOutcome.TrySetResult(e);
                        throw;
                    }

                    return "done";
                }, new() { Name = "ask-roots" }),
            ],
        };

        // Keep the response in flight until after the input has ended.
        options.Filters.Message.IncomingFilters.Add(next => async (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcResponse or JsonRpcError)
            {
                await Task.Delay(100, cancellationToken);
            }

            await next(context, cancellationToken);
        });

        await using var server = McpServer.Create(transport, options, LoggerFactory);

        var runTask = server.RunAsync(TestContext.Current.CancellationToken);

        using var writer = new StreamWriter(clientToServer.Writer.AsStream(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        using var reader = new StreamReader(serverToClient.Reader.AsStream(), Encoding.UTF8);

        await writer.WriteLineAsync(@"{""jsonrpc"":""2.0"",""id"":1,""method"":""initialize"",""params"":{""protocolVersion"":""2025-11-25"",""capabilities"":{""roots"":{}},""clientInfo"":{""name"":""eof-client"",""version"":""1.0""}}}");
        Assert.NotNull(JsonNode.Parse((await reader.ReadLineAsync(TestContext.Current.CancellationToken))!)!["result"]);
        await writer.WriteLineAsync(@"{""jsonrpc"":""2.0"",""method"":""notifications/initialized"",""params"":{}}");
        await writer.WriteLineAsync(@"{""jsonrpc"":""2.0"",""id"":2,""method"":""tools/call"",""params"":{""name"":""ask-roots"",""arguments"":{}}}");

        // Wait until the server has sent roots/list to the client.
        JsonNode? rootsRequest;
        do
        {
            var line = await reader.ReadLineAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);
            Assert.NotNull(line);
            rootsRequest = JsonNode.Parse(line!);
        }
        while (rootsRequest?["method"]?.GetValue<string>() != RequestMethods.RootsList);

        // The client goes away, either without answering or right after its answer.
        if (lastLine is not null)
        {
            await writer.WriteLineAsync(lastLine.Replace("$id", rootsRequest!["id"]!.ToJsonString()));
        }
        clientToServer.Writer.Complete();

        var outcome = await toolOutcome.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);
        if (lastLine is null)
        {
            Assert.IsType<IOException>(outcome);
        }
        else if (lastLine.Contains("error"))
        {
            Assert.Contains("no roots", Assert.IsType<McpProtocolException>(outcome).Message);
        }
        else
        {
            Assert.Null(outcome);
        }

        await runTask.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DiscoverProbe_Then_ToolListChanged_IsNotBroadcast_BeforeProtocolCommits()
    {
        // An uncommitted discovery probe is not an initialized legacy client: the session-wide
        // notifications/tools/list_changed broadcast those clients get must not fire for a session that
        // has not yet negotiated any protocol version, even though the probe itself succeeded.
        await SendAsync(@"{""jsonrpc"":""2.0"",""id"":1,""method"":""server/discover"",""params"":{" + July2026ProtocolMetaFragment() + "}}");
        Assert.NotNull((await ReadAsync())["result"]);

        var toolCollection = _services.GetRequiredService<IOptions<McpServerOptions>>().Value.ToolCollection!;
        toolCollection.Add(McpServerTool.Create((string text) => $"added:{text}", new() { Name = "added" }));

        // The stream carries messages in order, so if the broadcast had fired it would be the next line
        // read, ahead of this request's own response.
        await SendAsync(
            @"{""jsonrpc"":""2.0"",""id"":2,""method"":""tools/call"",""params"":{""name"":""echo"",""arguments"":{""text"":""x""}," +
            July2026ProtocolMetaFragment() + "}}");
        var next = await ReadAsync();
        Assert.Equal(2, next["id"]!.GetValue<int>());
    }
}
#endif
