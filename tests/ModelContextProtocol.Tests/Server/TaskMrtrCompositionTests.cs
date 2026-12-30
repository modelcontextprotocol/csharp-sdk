using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace ModelContextProtocol.Tests.Server;

/// <summary>
/// Verifies that multi-round-trip requests (MRTR) raised by a tool running in a background task are surfaced as task
/// input requests and resolved through <c>tasks/update</c>, including composition with MRTR rounds that happen before
/// the task is created.
/// </summary>
public class TaskMrtrCompositionTests : ClientServerTestBase
{
    private static readonly JsonTypeInfo<InputRequiredResult> s_inputRequiredResultTypeInfo =
        (JsonTypeInfo<InputRequiredResult>)McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(InputRequiredResult));

    private readonly ConcurrentQueue<string> _elicitationMessages = new();

    public TaskMrtrCompositionTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
#if !NET
        Assert.SkipWhen(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "https://github.com/modelcontextprotocol/csharp-sdk/issues/587");
#endif
    }

    protected override void ConfigureServices(ServiceCollection services, IMcpServerBuilder mcpServerBuilder)
    {
#pragma warning disable MCPEXP002 // exercises the experimental CallToolWithAlternateFilters seam
        // Registered before Tasks: runs on the JSON-RPC request before any task exists, so its MRTR round is resolved
        // by the client's ordinary MRTR loop.
        mcpServerBuilder.Services.Configure<McpServerOptions>(options =>
            options.Filters.Request.CallToolWithAlternateFilters.Add((request, next, cancellationToken) =>
            {
                if (request.Params?.Name == "approve-then-task-tool" && GetAnswer(request.Params, "approve") is null)
                {
                    throw new InputRequiredException(
                        inputRequests: new Dictionary<string, InputRequest> { ["approve"] = Elicit("approve") },
                        requestState: null);
                }

                return next(request, cancellationToken);
            }));

        mcpServerBuilder
            .WithTools<MrtrTaskTools>()
            .WithTasks(new InMemoryMcpTaskStore { DefaultPollIntervalMs = 10 });

        // Registered after Tasks: runs in the background task, where returned InputRequiredResults must be resolved
        // through the task store.
        mcpServerBuilder.Services.Configure<McpServerOptions>(options =>
            options.Filters.Request.CallToolWithAlternateFilters.Add((request, next, cancellationToken) =>
            {
                if (request.Params?.Name == "returned-input-required-tool" && request.Params.RequestState is null)
                {
                    var inputRequired = new InputRequiredResult
                    {
                        InputRequests = new Dictionary<string, InputRequest> { ["confirm"] = Elicit("returned") },
                        RequestState = "returned-state",
                    };

                    return new ValueTask<ResultOrAlternate<CallToolResult>>(
                        ResultOrAlternate<CallToolResult>.FromAlternate(inputRequired, s_inputRequiredResultTypeInfo));
                }

                return next(request, cancellationToken);
            }));
#pragma warning restore MCPEXP002
    }

    private Task<McpClient> CreateElicitingClientAsync() =>
        CreateMcpClientForServer(new McpClientOptions
        {
            Handlers = new McpClientHandlers
            {
                ElicitationHandler = (request, _) =>
                {
                    var message = request?.Message ?? "<null>";
                    _elicitationMessages.Enqueue(message);
                    return new ValueTask<ElicitResult>(new ElicitResult
                    {
                        Action = "accept",
                        Content = new Dictionary<string, JsonElement>
                        {
                            ["answer"] = JsonSerializer.SerializeToElement(message, McpJsonUtilities.DefaultOptions),
                        },
                    });
                },
            },
        });

    [Fact]
    public async Task MrtrBeforeTaskCreation_ThenInputRequiredInsideTask_CompletesViaPolling()
    {
        await using var client = await CreateElicitingClientAsync();

        var result = await client.CallToolWithPollingAsync(
            new CallToolRequestParams { Name = "approve-then-task-tool" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("confirmed:confirm", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        Assert.Equal(["approve", "confirm"], _elicitationMessages);
    }

    [Fact]
    public async Task ReturnedInputRequiredResult_InsideTask_CompletesViaPolling()
    {
        await using var client = await CreateElicitingClientAsync();

        var result = await client.CallToolWithPollingAsync(
            new CallToolRequestParams { Name = "returned-input-required-tool" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("returned-state:returned", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        Assert.Equal(["returned"], _elicitationMessages);
    }

    [Fact]
    public async Task MultiRoundTool_ReusingSameInputKey_CompletesViaPolling()
    {
        await using var client = await CreateElicitingClientAsync();

        var result = await client.CallToolWithPollingAsync(
            new CallToolRequestParams { Name = "repeat-key-tool" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("round1,round2,round3", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        Assert.Equal(["round1", "round2", "round3"], _elicitationMessages);
    }

    [Fact]
    public async Task ToolThatNeverStopsRequiringInput_FailsTaskAfterMaxRounds()
    {
        await using var client = await CreateElicitingClientAsync();

        var exception = await Assert.ThrowsAsync<McpException>(async () =>
            await client.CallToolWithPollingAsync(
                new CallToolRequestParams { Name = "always-input-tool" },
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("exceeded 10 input-required rounds", exception.Message);
        Assert.Equal(10, _elicitationMessages.Count);
    }

    private static InputRequest Elicit(string message) =>
        InputRequest.ForElicitation(new ElicitRequestParams { Message = message, RequestedSchema = new() });

    private static string? GetAnswer(CallToolRequestParams? requestParams, string key) =>
        requestParams?.InputResponses is { } responses && responses.TryGetValue(key, out var response)
            ? response.Deserialize(InputResponse.ElicitResultJsonTypeInfo)?.Content?["answer"].GetString()
            : null;

    [McpServerToolType]
    private sealed class MrtrTaskTools
    {
        [McpServerTool(Name = "approve-then-task-tool")]
        public static string ApproveThenTask(RequestContext<CallToolRequestParams> context) =>
            GetAnswer(context.Params, "confirm") is { } answer
                ? $"confirmed:{answer}"
                : throw new InputRequiredException(
                    inputRequests: new Dictionary<string, InputRequest> { ["confirm"] = Elicit("confirm") },
                    requestState: null);

        [McpServerTool(Name = "returned-input-required-tool")]
        public static string ReturnedInputRequired(RequestContext<CallToolRequestParams> context) =>
            $"{context.Params?.RequestState}:{GetAnswer(context.Params, "confirm")}";

        [McpServerTool(Name = "repeat-key-tool")]
        public static string RepeatKey(RequestContext<CallToolRequestParams> context)
        {
            // requestState carries the answers gathered so far. Every round asks for the same "confirm" key.
            var previousAnswers = context.Params?.RequestState;
            var answer = GetAnswer(context.Params, "confirm");
            var answers = answer is null ? previousAnswers : previousAnswers is null ? answer : $"{previousAnswers},{answer}";
            var round = answers is null ? 1 : answers.Split(',').Length + 1;

            if (round > 3)
            {
                return answers!;
            }

            throw new InputRequiredException(
                inputRequests: new Dictionary<string, InputRequest> { ["confirm"] = Elicit($"round{round}") },
                requestState: answers);
        }

        [McpServerTool(Name = "always-input-tool")]
        public static string AlwaysInput() =>
            throw new InputRequiredException(
                inputRequests: new Dictionary<string, InputRequest> { ["confirm"] = Elicit("again") },
                requestState: null);
    }
}
