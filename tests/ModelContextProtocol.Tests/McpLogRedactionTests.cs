using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json.Nodes;

#pragma warning disable MCPEXP002

namespace ModelContextProtocol.Tests;

/// <summary>
/// Trace-level message logs must not contain the values the SDK or a registered redactor marks as sensitive. Redactors
/// are process-wide, so these tests do not run in parallel with others.
/// </summary>
[Collection(nameof(DisableParallelization))]
public class McpLogRedactionTests : ClientServerTestBase
{
    private const string SecretState = "secret-request-state-7f3a";
    private const string SecretUrl = "https://storage.example/signed?sig=secret-signature-91c2";
    private const string SecretMetaKey = "com.example/secret";

    public McpLogRedactionTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
        LoggerFactory = Microsoft.Extensions.Logging.LoggerFactory.Create(builder =>
        {
            builder.AddProvider(XunitLoggerProvider);
            builder.AddProvider(MockLoggerProvider);
            builder.SetMinimumLevel(LogLevel.Trace);
        });
    }

    protected override void ConfigureServices(ServiceCollection services, IMcpServerBuilder mcpServerBuilder)
    {
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace));

        mcpServerBuilder.WithTools(
        [
            McpServerTool.Create(() => new CallToolResult
            {
                Content = [new TextContentBlock { Text = "done" }],
                Meta = new JsonObject { [SecretMetaKey] = new JsonObject { ["url"] = SecretUrl } },
            }, new() { Name = "work" }),
        ]);

        // Answer the first call with a requestState-only input_required result; run the tool on the retry.
        mcpServerBuilder.Services.Configure<McpServerOptions>(options =>
            options.Filters.Request.CallToolWithAlternateFilters.Add(async (request, next, cancellationToken) =>
                request.Params?.RequestState == SecretState
                    ? await next(request, cancellationToken)
                    : ResultOrAlternate<CallToolResult>.FromAlternate(
                        new InputRequiredResult { RequestState = SecretState },
                        McpJsonUtilities.DefaultOptions.GetTypeInfo<InputRequiredResult>())));
    }

    [Fact]
    public async Task RequestState_IsRedacted_FromTraceLogs()
    {
        await using var client = await CreateMcpClientForServer();

        var result = await client.CallToolAsync("work", cancellationToken: TestContext.Current.CancellationToken);

        // The retry reached the tool, so redaction did not change the messages that were sent.
        Assert.Equal("done", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);

        var traceMessages = TraceMessages();
        Assert.Contains(traceMessages, m => m.Contains("requestState") && m.Contains(McpLogRedaction.RedactedValue));
        Assert.DoesNotContain(traceMessages, m => m.Contains(SecretState));

        // Values the SDK does not consider sensitive are still logged.
        Assert.Contains(traceMessages, m => m.Contains(SecretUrl));
    }

    [Fact]
    public async Task Redactor_RedactsExtensionValues_UntilItIsRemoved()
    {
        await using var client = await CreateMcpClientForServer();

        using (McpLogRedaction.AddRedactor(RedactSecretMeta))
        {
            var result = await client.CallToolAsync("work", cancellationToken: TestContext.Current.CancellationToken);

            // The client still receives the value: only the logged copy is redacted.
            Assert.Equal(SecretUrl, result.Meta?[SecretMetaKey]?["url"]?.GetValue<string>());
            var traceMessages = TraceMessages();
            Assert.Contains(traceMessages, m => m.Contains(SecretMetaKey) && m.Contains(McpLogRedaction.RedactedValue));
            Assert.DoesNotContain(traceMessages, m => m.Contains(SecretUrl));
        }

        while (MockLoggerProvider.LogMessages.TryDequeue(out _))
        {
        }

        await client.CallToolAsync("work", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(TraceMessages(), m => m.Contains(SecretUrl));
    }

    [Fact]
    public async Task ReceivedBatch_IsRedacted_PerMessage()
    {
        using (McpLogRedaction.AddRedactor(RedactSecretMeta))
        {
            var batch = new JsonArray
            {
                new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 1,
                    ["method"] = RequestMethods.ToolsCall,
                    ["params"] = new JsonObject { ["name"] = "work", ["requestState"] = SecretState },
                },
                new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 2,
                    ["result"] = new JsonObject { ["_meta"] = new JsonObject { [SecretMetaKey] = new JsonObject { ["url"] = SecretUrl } } },
                },
            };

            await ReceiveLinesAsync(batch.ToJsonString());
        }

        var traceMessages = TraceMessages();
        Assert.Contains(traceMessages, m =>
            m.Contains("received message") &&
            m.Contains($"\"requestState\":\"{McpLogRedaction.RedactedValue}\"") &&
            m.Contains($"\"{SecretMetaKey}\":\"{McpLogRedaction.RedactedValue}\""));
        Assert.DoesNotContain(traceMessages, m => m.Contains(SecretState) || m.Contains(SecretUrl));
    }

    [Theory]
    [InlineData("Listening on stdin...")]
    [InlineData("[12:00:01 INF] Loaded {count} plugins")]
    [InlineData("{")]
    [InlineData("""Loaded the "weather" plugin""")]
    public async Task TextThatIsNotJson_IsLogged_WhileARedactorIsRegistered(string text)
    {
        // How the author of a stdio server finds out that it wrote something else to stdout.
        using (McpLogRedaction.AddRedactor(RedactSecretMeta))
        {
            await ReceiveLinesAsync(text);
        }

        Assert.Contains(TraceMessages(), m => m.Contains(text));
        Assert.DoesNotContain(TraceMessages(), m => m.Contains("withheld"));
    }

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":1,"result":{"_meta":{"com.example/secret":{"url":"SECRET""")] // truncated
    [InlineData("""[ { "result": "SECRET""")]
    [InlineData("""DEBUG sent {"url":"SECRET"}""")]
    [InlineData("""  "requestState": "SECRET",""")]
    [InlineData("""      "url": "SECRET",""")] // one line of a pretty-printed message
    [InlineData("""DEBUG sent {\"url\":\"SECRET\"}""")] // escaped
    [InlineData("""DEBUG sent {\u0022url\u0022:\u0022SECRET\u0022}""")]
    public async Task UnparsableText_ThatMayHoldAMessage_IsWithheld_WhileARedactorIsRegistered(string format)
    {
        string text = format.Replace("SECRET", SecretUrl);

        using (McpLogRedaction.AddRedactor(RedactSecretMeta))
        {
            await ReceiveLinesAsync(text);
        }

        var traceMessages = TraceMessages();
        Assert.Contains(traceMessages, m => m.Contains($"[{text.Length} characters of unparsable message text withheld]"));
        Assert.DoesNotContain(traceMessages, m => m.Contains(SecretUrl));
    }

    [Fact]
    public async Task UnparsableText_WithARequestState_IsWithheld_WithoutARedactor()
    {
        await ReceiveLinesAsync($$"""DEBUG sent {"requestState":"{{SecretState}}"}""");

        var traceMessages = TraceMessages();
        Assert.Contains(traceMessages, m => m.Contains("characters of unparsable message text withheld]"));
        Assert.DoesNotContain(traceMessages, m => m.Contains(SecretState));
    }

    [Fact]
    public async Task Redactor_ThatThrows_WithholdsTheMessage()
    {
        await using var client = await CreateMcpClientForServer();

        using (McpLogRedaction.AddRedactor(message =>
        {
            if (message["result"]?["_meta"]?[SecretMetaKey] is not null)
            {
                throw new InvalidOperationException("redactor failure");
            }
        }))
        {
            await client.CallToolAsync("work", cancellationToken: TestContext.Current.CancellationToken);
        }

        var traceMessages = TraceMessages();
        Assert.Contains(traceMessages, m => m.Contains("a redactor failed"));
        Assert.DoesNotContain(traceMessages, m => m.Contains(SecretUrl));
    }

    [Fact]
    public void AddRedactor_RejectsNull()
    {
        Assert.Throws<ArgumentNullException>("redactor", () => McpLogRedaction.AddRedactor(null!));
    }

    private static void RedactSecretMeta(JsonObject message)
    {
        if (message["result"]?["_meta"] is JsonObject meta && meta.ContainsKey(SecretMetaKey))
        {
            meta[SecretMetaKey] = McpLogRedaction.RedactedValue;
        }
    }

    /// <summary>
    /// Feeds the lines to a stream transport, which logs each line it reads at <c>Trace</c> level, and returns once all
    /// of them have been read.
    /// </summary>
    private async Task ReceiveLinesAsync(params string[] lines)
    {
        var input = new Pipe();
        await using var transport = new StreamServerTransport(input.Reader.AsStream(), Stream.Null, loggerFactory: LoggerFactory);

        // A final, valid message: once the transport has read it, it has logged every line before it.
        string text = string.Join("\n", [.. lines, """{"jsonrpc":"2.0","method":"notifications/test/done"}"""]) + "\n";
        await input.Writer.WriteAsync(Encoding.UTF8.GetBytes(text), TestContext.Current.CancellationToken);

        JsonRpcMessage message;
        do
        {
            message = await transport.MessageReader.ReadAsync(TestContext.Current.CancellationToken);
        }
        while (message is not JsonRpcNotification { Method: "notifications/test/done" });
    }

    private List<string> TraceMessages() =>
        [.. MockLoggerProvider.LogMessages.Where(m => m.LogLevel == LogLevel.Trace).Select(m => m.Message)];
}
