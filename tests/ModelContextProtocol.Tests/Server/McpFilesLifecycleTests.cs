using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Files;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static ModelContextProtocol.Tests.Server.McpFilesTestHelpers;

#pragma warning disable MCPEXP002, MCPEXP006

namespace ModelContextProtocol.Tests.Server;

/// <summary>
/// Whoever owns the staged bytes of a call deletes them and releases their staging quota exactly once, however the call
/// ends: in a task, when a filter replaces the tool's input request, and when its input request cannot be issued. The
/// quota allows one pending upload, so a call that leaks its reservation makes the next one fail.
/// </summary>
public sealed class McpFilesLifecycleTests : McpFilesTestBase
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly LifecycleStore _store;
    private readonly TaskCompletionSource<bool> _toolReturned = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public McpFilesLifecycleTests(ITestOutputHelper testOutputHelper) : base(testOutputHelper)
    {
        _store = new LifecycleStore(Staging, DataProtection) { TimeProvider = _time, UploadUrl = UploadUrl, MaxPendingUploads = 1 };
        WithFiles(_store).WithTools<Tools>(McpFiles.SerializerOptions);

        // Between the files filter and the Tasks filter: for "early_" tools, the call returns its created task only
        // once the tool returned in the task, so the tool takes the bytes while the files filter still waits.
        McpServerBuilder.Services.Configure<McpServerOptions>(options =>
            options.Filters.Request.CallToolWithAlternateFilters.Add(async (request, next, cancellationToken) =>
            {
                var result = await next(request, cancellationToken);
                if (request.Params?.Name?.StartsWith("early_", StringComparison.Ordinal) is true)
                {
                    await _toolReturned.Task.WaitAsync(Utils.TestConstants.DefaultTimeout, cancellationToken);
                }

                return result;
            }));

        WithTasks();

        // Inside the Tasks filter, next to the tool's files filter: for "late_" tools, the task starts the tool only
        // once the call handed the bytes off; for "swallowed_" tools, answers in place of the tool's input request, as a
        // filter that handles input requests itself would.
        McpServerBuilder.Services.Configure<McpServerOptions>(options =>
            options.Filters.Request.CallToolWithAlternateFilters.Add(async (request, next, cancellationToken) =>
            {
                var name = request.Params?.Name ?? string.Empty;
                if (name.StartsWith("late_", StringComparison.Ordinal))
                {
                    await (_store.FailCleanupsAfter == int.MaxValue ? _store.HandedOff : _store.Reclaimed).Task.WaitAsync(Utils.TestConstants.DefaultTimeout, cancellationToken);
                }

                try
                {
                    return await next(request, cancellationToken);
                }
                catch (InputRequiredException) when (name.StartsWith("swallowed_", StringComparison.Ordinal))
                {
                    return new CallToolResult { Content = [new TextContentBlock { Text = "answered by a filter" }] };
                }
                finally
                {
                    _toolReturned.TrySetResult(true);
                }
            }));
        StartServer();
    }

    [Theory]
    [InlineData("early_ask_file")] // the tool took the bytes before the call returned its task
    [InlineData("late_ask_file")] // the task took the bytes back from the hand-off
    public async Task TaskThatAsksForInput_AfterAnUpload_DeletesTheBytes_AndReleasesTheQuota(string tool)
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var created = await client.CallToolAsTaskAsync(Call(tool, files.AddFile(RandomBytes(5000), "a.bin", "application/octet-stream")), TestContext.Current.CancellationToken);
        Assert.True(created.IsTask);

        // A task cannot carry an input request: the task fails, and no retry can ever use the staged bytes.
        Assert.IsType<FailedTaskResult>(await WaitForTaskAsync(client, created.TaskCreated!.TaskId));
        Assert.Empty(StagedFiles());

        await AssertQuotaIsFreeAsync(client, files);
    }

    [Theory]
    [InlineData("early_save_file")]
    [InlineData("late_save_file")]
    public async Task TaskThatRunsTheTool_DeletesTheBytes_AndReleasesTheQuota(string tool)
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        var bytes = RandomBytes(5000);

        var created = await client.CallToolAsTaskAsync(Call(tool, files.AddFile(bytes, "a.bin", "application/octet-stream")), TestContext.Current.CancellationToken);
        Assert.True(created.IsTask); // the upload request came first; the retry created the task

        var completed = Assert.IsType<CompletedTaskResult>(await WaitForTaskAsync(client, created.TaskCreated!.TaskId));
        Assert.Equal(Describe(bytes), Text(ToolResult(completed)));
        Assert.Single(Transfers);
        Assert.Empty(StagedFiles());
        await AssertQuotaIsFreeAsync(client, files);
    }

    [Fact]
    public async Task InputRequest_ThatAFilterReplaces_DeletesTheBytes_AndReleasesTheQuota()
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var result = await client.CallToolAsync(Call("swallowed_ask_file", files.AddFile(RandomBytes(5000), "a.bin", "application/octet-stream")), TestContext.Current.CancellationToken);

        Assert.Equal("answered by a filter", Text(result));
        Assert.Empty(StagedFiles());
        await AssertQuotaIsFreeAsync(client, files);
    }

    [Fact]
    public async Task InputRequest_ThatCannotBeIssued_DeletesTheBytes_AndReleasesTheQuota()
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        _store.FailCleanupsAfter = 1; // the upload request's cleanup is arranged; the input request's fails

        // The SDK turns the server's exception into a tool error.
        var result = await client.CallToolAsync(Call("ask_file", files.AddFile(RandomBytes(5000), "a.bin", "application/octet-stream")), TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Empty(StagedFiles());
        _store.FailCleanupsAfter = int.MaxValue;
        await AssertQuotaIsFreeAsync(client, files);
    }

    [Fact]
    public async Task HandOff_ThatCannotArrangeItsCleanup_DeletesTheBytes_AndReleasesTheQuota()
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        _store.FailCleanupsAfter = 1; // the upload request's cleanup is arranged; the hand-off's fails

        // The task exists, so the call still returns it rather than an error that would invite a second run. The task
        // starts only after the call took its bytes back, so its tool finds them gone and the task does not succeed.
        var outcome = await client.CallToolAsTaskAsync(Call("late_save_file", files.AddFile(RandomBytes(5000), "a.bin", "application/octet-stream")), TestContext.Current.CancellationToken);

        Assert.True(outcome.IsTask);
        await _toolReturned.WaitAsync(); // the task found the bytes gone
        var task = await WaitForTaskAsync(client, outcome.TaskCreated!.TaskId);
        var result = ToolResult(Assert.IsType<CompletedTaskResult>(task));
        Assert.True(result.IsError);
        // The task may claim the bytes while the call is still taking them back, or after: either way, it reports them gone.
        Assert.StartsWith("The uploaded files of this call were deleted", Text(result));
        Assert.EndsWith("the tool did not run.", Text(result));
        Assert.Empty(StagedFiles());
        _store.FailCleanupsAfter = int.MaxValue;
        await AssertQuotaIsFreeAsync(client, files);
    }

    /// <summary>A second call with a staged file runs: the quota of one pending upload is free again.</summary>
    private async Task AssertQuotaIsFreeAsync(McpClient client, McpFilesClient files)
    {
        var bytes = RandomBytes(5000);
        var result = await client.CallToolAsync(Call("save_file", files.AddFile(bytes, "b.bin", "application/octet-stream")), TestContext.Current.CancellationToken);

        Assert.Equal(Describe(bytes), Text(result));
        Assert.Empty(StagedFiles());
    }

    private Task<McpClient> CreateClientAsync(McpFilesClient files)
    {
        var options = new McpClientOptions();
        options.Handlers.ElicitationHandler = (_, _) => new ValueTask<ElicitResult>(new ElicitResult { Action = "accept" });
        return CreateClientAsync(files, options);
    }

    /// <summary>The shared tools under prefixed names, which the filters above recognize.</summary>
    [McpServerToolType]
    public sealed class Tools
    {
        [McpServerTool(Name = "early_ask_file")]
        public static Task<string> EarlyAskFile(IMcpFile file, ToolProbe probe, RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken) =>
            McpFilesTestTools.AskFile(file, probe, context, cancellationToken);

        [McpServerTool(Name = "late_ask_file")]
        public static Task<string> LateAskFile(IMcpFile file, ToolProbe probe, RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken) =>
            McpFilesTestTools.AskFile(file, probe, context, cancellationToken);

        [McpServerTool(Name = "swallowed_ask_file")]
        public static Task<string> SwallowedAskFile(IMcpFile file, ToolProbe probe, RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken) =>
            McpFilesTestTools.AskFile(file, probe, context, cancellationToken);

        [McpServerTool(Name = "early_save_file")]
        public static Task<string> EarlySaveFile(IMcpFile file, CancellationToken cancellationToken) =>
            McpFilesTestTools.SaveFile(file, cancellationToken);

        [McpServerTool(Name = "late_save_file")]
        public static Task<string> LateSaveFile(IMcpFile file, CancellationToken cancellationToken) =>
            McpFilesTestTools.SaveFile(file, cancellationToken);
    }

    /// <summary>A store whose cleanups can fail to be arranged, and that tells when a call handed its bytes off or took them back.</summary>
    private sealed class LifecycleStore(string directory, IDataProtectionProvider dataProtection) : FileSystemMcpFileUploadStore(directory, dataProtection)
    {
        private int _cleanups;

        /// <summary>How many cleanups the store arranges before it fails to; the first is the upload request's.</summary>
        public int FailCleanupsAfter { get; set; } = int.MaxValue;

        /// <summary>Set once the second cleanup, a hand-off's, is arranged.</summary>
        public TaskCompletionSource<bool> HandedOff { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Set once the server claimed a requestState without a cancellation token: a call taking its bytes back.</summary>
        public TaskCompletionSource<bool> Reclaimed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async ValueTask OnRequestStateIssuedAsync(McpFileUploadCleanup cleanup, CancellationToken cancellationToken)
        {
            var count = Interlocked.Increment(ref _cleanups);
            if (count > FailCleanupsAfter)
            {
                throw new IOException("The cleanup cannot be arranged.");
            }

            await base.OnRequestStateIssuedAsync(cleanup, cancellationToken);
            if (count == 2)
            {
                HandedOff.TrySetResult(true);
            }
        }

        public override async ValueTask<bool> TryConsumeAsync(string requestStateId, DateTimeOffset expiresAt, CancellationToken cancellationToken)
        {
            var consumed = await base.TryConsumeAsync(requestStateId, expiresAt, cancellationToken);
            if (!cancellationToken.CanBeCanceled)
            {
                Reclaimed.TrySetResult(true);
            }

            return consumed;
        }
    }
}
