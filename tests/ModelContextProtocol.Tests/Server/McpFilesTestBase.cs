using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Files;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ModelContextProtocol.Tests.Utils;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

#pragma warning disable MCPEXP002, MCPEXP006

namespace ModelContextProtocol.Tests.Server;

/// <summary>
/// A Files extension server over the in-memory transport, with a per-test staging directory, a files client whose
/// uploads go straight to the store, and the <see cref="McpFilesTestTools"/>. Derived classes call
/// <see cref="WithFiles"/> and then <see cref="ClientServerTestBase.StartServer"/>.
/// </summary>
public abstract class McpFilesTestBase : ClientServerTestBase
{
    protected McpFilesTestBase(ITestOutputHelper testOutputHelper) : base(testOutputHelper, startServer: false)
    {
        Staging = Path.Combine(Path.GetTempPath(), "mcp-files-tests", Guid.NewGuid().ToString("N"));
        McpServerBuilder.Services.AddSingleton<IDataProtectionProvider>(DataProtection);
        McpServerBuilder.Services.AddSingleton(Probe);
    }

    /// <summary>The staging directory of the test's store, deleted when the test ends.</summary>
    protected string Staging { get; }

    protected EphemeralDataProtectionProvider DataProtection { get; } = new();

    /// <summary>What the shared tools observed; per test, so tests do not share state.</summary>
    protected ToolProbe Probe { get; } = new();

    /// <summary>Asserts that the server logged an <see cref="IMcpFile"/> that bound to no checked file argument.</summary>
    protected void AssertRefusedBinding() =>
        Assert.Contains(MockLoggerProvider.LogMessages, m => Messages(m.Exception).Any(e => e.Contains("is not a file argument this server checked")));

    private static IEnumerable<string> Messages(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            yield return exception.Message;
        }
    }

    /// <summary>The store the server uses and the files client uploads to; set by <see cref="WithFiles"/>.</summary>
    protected FileSystemMcpFileUploadStore Store { get; private set; } = null!;

    /// <summary>The paths of the transfers the files client made, in order.</summary>
    protected List<string> Transfers { get; } = [];

    public override void Dispose()
    {
        if (Directory.Exists(Staging))
        {
            Directory.Delete(Staging, recursive: true);
        }

        base.Dispose();
    }

    /// <summary>Adds the extension with <paramref name="store"/>, inline data up to 100 bytes, and the shared tools.</summary>
    protected IMcpServerBuilder WithFiles(FileSystemMcpFileUploadStore store, Action<McpFilesServerOptions>? configure = null)
    {
        Store = store;
        return McpServerBuilder
            .WithFiles(options =>
            {
                options.MaxInlineBytes = 100;
                options.UploadStore = store;
                configure?.Invoke(options);
            })
            .WithTools<McpFilesTestTools>(McpFiles.SerializerOptions);
    }

    /// <summary>Adds the Tasks extension with a short poll interval.</summary>
    protected void WithTasks() => McpServerBuilder.WithTasks(new InMemoryMcpTaskStore { DefaultPollIntervalMs = 10 });

    /// <summary>A files client that sends its uploads to <see cref="Store"/> through a <see cref="StoreHandler"/>.</summary>
    /// <param name="configure">Changes the client's options, for example its download handler.</param>
    /// <param name="corrupt">The handler flips the first byte of each upload.</param>
    /// <param name="discard">The handler answers 201 for each upload, but stores nothing.</param>
    protected McpFilesClient NewFilesClient(Action<McpFilesClientOptions>? configure = null, bool corrupt = false, bool discard = false)
    {
        var options = new McpFilesClientOptions
        {
            ServerAddress = McpFilesTestHelpers.ServerAddress,
            AllowedOrigins = { McpFilesTestHelpers.UploadOrigin },
            HttpMessageHandler = new StoreHandler(this, corrupt, discard),
        };
        configure?.Invoke(options);
        return new McpFilesClient(options);
    }

    /// <summary>A client with the files extension registered.</summary>
    /// <param name="files">The files client.</param>
    /// <param name="options">The client options to start from.</param>
    /// <param name="onRetry">Runs before each retry the files client sends.</param>
    protected Task<McpClient> CreateClientAsync(McpFilesClient files, McpClientOptions? options = null, Action? onRetry = null)
    {
        options ??= new McpClientOptions();
        files.Register(options);
        if (onRetry is not null)
        {
            // Inside the files filter: sees the retry it sends.
            options.RequestFilters.Add(next => (client, request, cancellationToken) =>
            {
                if (request.Params?["requestState"] is not null)
                {
                    onRetry();
                }

                return next(client, request, cancellationToken);
            });
        }

        return CreateMcpClientForServer(options);
    }

    /// <summary>The files in the staging directory itself: staged bytes and partial uploads, not records.</summary>
    protected IEnumerable<string> StagedFiles() => Directory.EnumerateFiles(Staging);

    /// <summary>Plays the server's upload route: <c>PUT {upload url}</c> with the ticket header, to the store.</summary>
    private sealed class StoreHandler(McpFilesTestBase test, bool corrupt, bool discard) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Put, request.Method);
            lock (test.Transfers)
            {
                test.Transfers.Add(request.RequestUri!.AbsolutePath);
            }

            var body = await request.Content!.ReadAsByteArrayAsync();
            if (discard)
            {
                return new HttpResponseMessage(HttpStatusCode.Created);
            }

            if (corrupt)
            {
                body[0] ^= 0xFF;
            }

            var status = await test.Store.ReceiveAsync(
                McpFilesTestHelpers.Ticket(request), new MemoryStream(body), request.Content.Headers.ContentLength, cancellationToken);
            return new HttpResponseMessage((HttpStatusCode)status);
        }
    }
}

/// <summary>What the shared tools observed in one test, and a gate for <c>slow_file</c>. Registered per test as a singleton.</summary>
public sealed class ToolProbe
{
    private int _asks;

    public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Set when <c>slow_file</c> ends, however it ends.</summary>
    public TaskCompletionSource<bool> Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The execution context a tool captured while it ran.</summary>
    public ExecutionContext? Captured { get; set; }

    /// <summary>How often <c>ask_file</c> ran.</summary>
    public int Asks => Volatile.Read(ref _asks);

    /// <summary>The <c>requestState</c> each run of <c>ask_file</c> saw.</summary>
    public List<string?> RequestStates { get; } = [];

    internal void RecordAsk(string? requestState)
    {
        Interlocked.Increment(ref _asks);
        lock (RequestStates)
        {
            RequestStates.Add(requestState);
        }
    }
}

/// <summary>The tools most files tests use.</summary>
[McpServerToolType]
public sealed class McpFilesTestTools
{
    [McpServerTool(Name = "plain")]
    public static string Plain() => "ok";

    /// <summary>Reads the file and returns <see cref="McpFilesTestHelpers.Describe"/> of its bytes.</summary>
    [McpServerTool(Name = "save_file")]
    public static async Task<string> SaveFile(IMcpFile file, CancellationToken cancellationToken)
    {
        using var stream = await file.OpenReadAsync(cancellationToken);
        return await DescribeAsync(stream, cancellationToken);
    }

    /// <summary>Reads a <see cref="FileInput"/> through <see cref="McpToolFiles"/>, as tools that take one do.</summary>
    public static async Task<string> SaveInput(FileInput file, McpToolFiles files, CancellationToken cancellationToken)
    {
        using var stream = await files.OpenReadAsync(file, cancellationToken);
        return await DescribeAsync(stream, cancellationToken);
    }

    private static async Task<string> DescribeAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, 81920, cancellationToken);
        return McpFilesTestHelpers.Describe(copy.ToArray());
    }

    /// <summary>Asks the client to confirm the file, then reads it: <c>"{action} {description}"</c>.</summary>
    [McpServerTool(Name = "ask_file")]
    public static async Task<string> AskFile(IMcpFile file, ToolProbe probe, RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken)
    {
        probe.RecordAsk(context.Params?.RequestState);
        if (context.Params?.RequestState != "asked")
        {
            throw new InputRequiredException(
                new Dictionary<string, InputRequest> { ["ok"] = InputRequest.ForElicitation(new ElicitRequestParams { Message = "Use this file?", RequestedSchema = new() }) },
                requestState: "asked");
        }

        var answer = context.Params.InputResponses!["ok"].Deserialize(InputResponse.ElicitResultJsonTypeInfo)!.Action;
        return answer + " " + await SaveFile(file, cancellationToken);
    }

    /// <summary>Signals <see cref="ToolProbe.Started"/>, waits for <see cref="ToolProbe.Release"/>, then reads the file.</summary>
    [McpServerTool(Name = "slow_file")]
    public static async Task<string> SlowFile(IMcpFile file, ToolProbe probe, CancellationToken cancellationToken)
    {
        try
        {
            probe.Started.TrySetResult(true);
            await probe.Release.Task.WaitAsync(TestConstants.DefaultTimeout, cancellationToken);
            return await SaveFile(file, cancellationToken);
        }
        finally
        {
            probe.Ended.TrySetResult(true);
        }
    }
}

internal static class McpFilesTestHelpers
{
    public static readonly Uri ServerAddress = new("https://server.example/mcp");

    /// <summary>The origin of the store's upload route: the in-memory transport has no MCP address, so the store issues url targets.</summary>
    public const string UploadOrigin = "https://server.example";

    public static readonly Uri UploadUrl = new(UploadOrigin + "/mcp/files/uploads");

    /// <summary>Returns <paramref name="count"/> random bytes (<c>RandomNumberGenerator.GetBytes(int)</c> is not on .NET Framework).</summary>
    public static byte[] RandomBytes(int count)
    {
        var bytes = new byte[count];
        using var random = RandomNumberGenerator.Create();
        random.GetBytes(bytes);
        return bytes;
    }

    /// <summary>The length and SHA-256 of <paramref name="bytes"/>: what the tools return for the bytes they read.</summary>
    public static string Describe(byte[] bytes)
    {
        using var sha = SHA256.Create();
        return $"{bytes.Length}:{BitConverter.ToString(sha.ComputeHash(bytes))}";
    }

    /// <summary>The value of the ticket header of an upload, or <see langword="null"/>.</summary>
    public static string? Ticket(HttpRequestMessage request) =>
        request.Headers.TryGetValues(FileSystemMcpFileUploadStore.TicketHeaderName, out var values) ? values.Single() : null;

    /// <summary>A call of <paramref name="tool"/> with <paramref name="file"/> as its <c>file</c> argument.</summary>
    public static CallToolRequestParams Call(string tool, FileInput file) => new()
    {
        Name = tool,
        Arguments = new Dictionary<string, JsonElement> { ["file"] = JsonSerializer.SerializeToElement(file, McpFilesJsonContext.Default.FileInput) },
    };

    /// <summary>A call of <paramref name="tool"/> with raw JSON as its <c>file</c> argument.</summary>
    public static CallToolRequestParams Call(string tool, string fileJson) => new()
    {
        Name = tool,
        Arguments = new Dictionary<string, JsonElement> { ["file"] = JsonDocument.Parse(fileJson).RootElement.Clone() },
    };

    /// <summary>The text of a result with a single text block.</summary>
    public static string Text(CallToolResult result) => Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;

    /// <summary>The tool result in a completed task.</summary>
    public static CallToolResult ToolResult(CompletedTaskResult task) =>
        task.Result.Deserialize(McpJsonUtilities.DefaultOptions.GetTypeInfo<CallToolResult>())!;

    /// <summary>Polls a task until it is no longer working, for at most <see cref="TestConstants.DefaultTimeout"/>.</summary>
    public static async Task<GetTaskResult> WaitForTaskAsync(McpClient client, string taskId)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TestConstants.DefaultTimeout);

        GetTaskResult task;
        while ((task = await client.GetTaskAsync(taskId, timeout.Token)).Status == McpTaskStatus.Working)
        {
            await Task.Delay(10, timeout.Token);
        }

        return task;
    }

    /// <summary>Waits for <paramref name="source"/> for at most <see cref="TestConstants.DefaultTimeout"/>.</summary>
    public static Task WaitAsync(this TaskCompletionSource<bool> source) =>
        source.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);

    /// <summary>An upload slot as the server describes it, expiring relative to <paramref name="now"/>.</summary>
    public static McpFileUpload NewUpload(string uploadId, long size, DateTimeOffset now, TimeSpan? expiresIn = null, TimeSpan? targetExpiresIn = null) => new()
    {
        UploadId = uploadId,
        Size = size,
        MimeType = "application/octet-stream",
        ExpiresAt = now + (expiresIn ?? TimeSpan.FromMinutes(30)),
        TargetExpiresAt = now + (targetExpiresIn ?? TimeSpan.FromMinutes(15)),
    };

    /// <summary>A fresh upload id, as the server generates them: 22 characters of base64url.</summary>
    public static string NewUploadId() =>
        Convert.ToBase64String(RandomBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
