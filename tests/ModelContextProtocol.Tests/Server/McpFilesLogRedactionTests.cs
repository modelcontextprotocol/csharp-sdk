using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Files;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using static ModelContextProtocol.Tests.Server.McpFilesTestHelpers;

#pragma warning disable MCPEXP002, MCPEXP006

namespace ModelContextProtocol.Tests.Server;

/// <summary>
/// The draft requires that target URLs, target headers and inline data stay out of logs. The SDK logs whole messages at
/// <c>Trace</c> level, so the files extension registers a redactor. Redactors are process-wide, so these tests do not run
/// in parallel with others.
/// </summary>
[Collection(nameof(DisableParallelization))]
public sealed class McpFilesLogRedactionTests : McpFilesTestBase
{
    private const string DownloadSecret = "sig=download-secret-5d1e";

    // FileInput arguments need the extension's serializer metadata where reflection-based serialization is off.
    private static readonly RequestOptions s_requestOptions = new() { JsonSerializerOptions = McpFiles.SerializerOptions };

    private readonly List<string> _tickets = [];

    public McpFilesLogRedactionTests(ITestOutputHelper testOutputHelper) : base(testOutputHelper)
    {
        LoggerFactory = Microsoft.Extensions.Logging.LoggerFactory.Create(builder =>
        {
            builder.AddProvider(XunitLoggerProvider);
            builder.AddProvider(MockLoggerProvider);
            builder.SetMinimumLevel(LogLevel.Trace);
        });

        McpServerBuilder.Services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace));
        WithFiles(new FileSystemMcpFileUploadStore(Staging, DataProtection) { UploadUrl = UploadUrl }).WithTools<Tools>(McpFiles.SerializerOptions);
        WithTasks();
        StartServer();
    }

    [Fact]
    public async Task InlineData_UploadTargets_AndDownloadTargets_AreRedacted_FromTraceLogs()
    {
        using var files = NewRecordingFilesClient();
        await using var client = await CreateClientAsync(files);

        // Inline: the bytes travel base64-encoded in the arguments.
        var inlineBytes = "inline-file-secret"u8.ToArray();
        var inlineBase64 = Convert.ToBase64String(inlineBytes);
        var inline = await client.CallToolAsync("size", new Dictionary<string, object?> { ["file"] = files.AddFile(inlineBytes, "a.txt", "text/plain") }, options: s_requestOptions, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(Describe(inlineBytes), Text(inline));

        // Out of band: the upload request carries the ticket in a target header. The recorder drops the bytes, so the
        // retry fails, but the upload request has been logged by then.
        var large = files.AddFile(RandomBytes(500), "b.bin", "application/octet-stream");
        await client.CallToolAsync("size", new Dictionary<string, object?> { ["file"] = large }, options: s_requestOptions, cancellationToken: TestContext.Current.CancellationToken);
        var ticket = Assert.Single(_tickets);

        // Download targets in a tool result.
        await client.CallToolAsync("offer_download", cancellationToken: TestContext.Current.CancellationToken);

        var trace = MockLoggerProvider.LogMessages.Where(m => m.LogLevel == LogLevel.Trace).Select(m => m.Message).ToList();
        Assert.Contains(trace, m => m.Contains(McpFiles.ExtensionId) && m.Contains(McpLogRedaction.RedactedValue));
        Assert.DoesNotContain(trace, m => m.Contains(inlineBase64));
        Assert.DoesNotContain(trace, m => m.Contains(ticket));
        Assert.DoesNotContain(trace, m => m.Contains(DownloadSecret));
    }

    [Fact]
    public async Task DownloadTargets_InTaskResults_AndMiscasedInlineData_AreRedacted_FromTraceLogs()
    {
        using var files = NewRecordingFilesClient();
        await using var client = await CreateClientAsync(files);

        // A task's result travels in the tasks/get response (and in its status notification), nested one level down.
        var created = await client.CallToolAsTaskAsync(new CallToolRequestParams { Name = "offer_download" }, TestContext.Current.CancellationToken);
        Assert.True(created.IsTask);
        Assert.IsType<CompletedTaskResult>(await WaitForTaskAsync(client, created.TaskCreated!.TaskId));

        // A file argument with the wrong letter case: the server refuses it, but its bytes must not be logged either.
        var secretBase64 = Convert.ToBase64String("miscased-file-secret"u8.ToArray());
        await client.CallToolAsync(new CallToolRequestParams
        {
            Name = "size",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["file"] = JsonSerializer.SerializeToElement(
                    new JsonObject { ["Id"] = "x", ["MimeType"] = "text/plain", ["Size"] = 20, ["Data"] = secretBase64 },
                    McpJsonUtilities.DefaultOptions.GetTypeInfo<JsonObject>()),
            },
        }, TestContext.Current.CancellationToken);

        var trace = MockLoggerProvider.LogMessages.Where(m => m.LogLevel == LogLevel.Trace).Select(m => m.Message).ToList();
        Assert.Contains(trace, m => m.Contains("tasks/get"));
        Assert.DoesNotContain(trace, m => m.Contains(DownloadSecret));
        Assert.DoesNotContain(trace, m => m.Contains(secretBase64));
    }

    /// <summary>A files client that accepts downloads and records the tickets of its uploads, without storing them.</summary>
    private McpFilesClient NewRecordingFilesClient() => NewFilesClient(options =>
    {
        options.HttpMessageHandler = new TicketRecorder(_tickets);
        options.DownloadHandler = (_, _) => default;
    });

    [McpServerToolType]
    public sealed class Tools
    {
        [McpServerTool(Name = "size")]
        public static Task<string> Size([McpFile(Accept = ["*/*"])] IMcpFile file, CancellationToken cancellationToken) =>
            McpFilesTestTools.SaveFile(file, cancellationToken);

        [McpServerTool(Name = "offer_download")]
        public static string OfferDownload(McpToolFiles files)
        {
            files.AddDownload(new DownloadTarget { Name = "r.txt", MimeType = "text/plain", Size = 1, Url = UploadOrigin + "/downloads/r.txt?" + DownloadSecret });
            return "offered";
        }
    }

    /// <summary>Accepts every upload without storing it, and records the tickets it was sent.</summary>
    private sealed class TicketRecorder(List<string> tickets) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Headers.TryGetValues(FileSystemMcpFileUploadStore.TicketHeaderName, out var values))
            {
                lock (tickets)
                {
                    tickets.AddRange(values);
                }
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created));
        }
    }
}
