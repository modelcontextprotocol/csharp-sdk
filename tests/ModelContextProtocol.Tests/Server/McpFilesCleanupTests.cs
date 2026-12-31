using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Files;
using ModelContextProtocol.Protocol;
using static ModelContextProtocol.Tests.Server.McpFilesTestHelpers;

#pragma warning disable MCPEXP002, MCPEXP006

namespace ModelContextProtocol.Tests.Server;

/// <summary>
/// Staged bytes that no retry uses are removed by <see cref="FileSystemMcpFileUploadStore.DeleteExpired"/> once their
/// <c>requestState</c> expired, bytes a tool used are deleted when it returns, and concurrent copies of a retry read the
/// staged bytes only once.
/// </summary>
public sealed class McpFilesCleanupTests : McpFilesTestBase
{
    // The default requestState lifetime.
    private static readonly TimeSpan s_beforeExpiry = TimeSpan.FromMinutes(30) - TimeSpan.FromSeconds(1);

    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly GatedStore _store;

    public McpFilesCleanupTests(ITestOutputHelper testOutputHelper) : base(testOutputHelper)
    {
        _store = new GatedStore(Staging, DataProtection) { TimeProvider = _time, UploadUrl = UploadUrl };
        WithFiles(_store);
        StartServer();
    }

    [Fact]
    public async Task UnusedUpload_IsDeletedByDeleteExpired_OnceItsRequestStateExpired()
    {
        // The bytes are uploaded, but the retry is never sent.
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files, onRetry: () => throw new InvalidOperationException("The client went away."));

        await Assert.ThrowsAnyAsync<Exception>(() =>
            client.CallToolAsync(Call("save_file", files.AddFile(new byte[5000], "data.bin", "application/octet-stream")), TestContext.Current.CancellationToken).AsTask());
        Assert.Single(StagedFiles());

        _time.Advance(s_beforeExpiry);
        _store.DeleteExpired(TimeSpan.Zero);
        Assert.Single(StagedFiles());

        _time.Advance(TimeSpan.FromSeconds(2));
        _store.DeleteExpired(TimeSpan.Zero);
        Assert.Empty(StagedFiles());
    }

    [Fact]
    public async Task RunningTool_KeepsItsBytes_AfterTheRequestStateExpires()
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        var bytes = RandomBytes(5000);

        var call = client.CallToolAsync(Call("slow_file", files.AddFile(bytes, "data.bin", "application/octet-stream")), TestContext.Current.CancellationToken).AsTask();
        await Probe.Started.WaitAsync();

        // Past the requestState's expiry: the tool owns the bytes, and DeleteExpired with its run time as grace keeps them.
        _time.Advance(TimeSpan.FromHours(1));
        _store.DeleteExpired(TimeSpan.FromHours(2));
        Probe.Release.TrySetResult(true);

        Assert.Equal(Describe(bytes), Text(await call));
        Assert.Empty(StagedFiles()); // deleted once the tool returned
    }

    [Fact]
    public async Task ToolThatAsksForInput_WithoutAnAnswer_HasItsBytesDeleted()
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        // The upload's retry runs the tool, which asks for input. The client has no elicitation handler, so the
        // answer is never sent.
        await Assert.ThrowsAnyAsync<Exception>(() =>
            client.CallToolAsync(Call("ask_file", files.AddFile(new byte[5000], "data.bin", "application/octet-stream")), TestContext.Current.CancellationToken).AsTask());
        Assert.Equal(1, Probe.Asks);
        Assert.Single(StagedFiles()); // kept for the answer

        _time.Advance(s_beforeExpiry + TimeSpan.FromSeconds(2));
        _store.DeleteExpired(TimeSpan.Zero);
        Assert.Empty(StagedFiles());
    }

    [Fact]
    public async Task ToolThatAsksForInput_WithoutAnAnswer_FreesItsSlot_WhenTheRequestStateExpires()
    {
        _store.MaxPendingUploads = 1;
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        // The retry runs the tool, which asks for input that never comes. Its bytes are kept for the answer, and their
        // slot used to count for the day a tool run may take, though the tool had already returned.
        await Assert.ThrowsAnyAsync<Exception>(() =>
            client.CallToolAsync(Call("ask_file", files.AddFile(new byte[5000], "data.bin", "application/octet-stream")), TestContext.Current.CancellationToken).AsTask());

        _time.Advance(s_beforeExpiry);
        var refused = await client.CallToolAsync(Call("save_file", files.AddFile(new byte[5000], "other.bin", "application/octet-stream")), TestContext.Current.CancellationToken);
        Assert.True(refused.IsError);
        Assert.Contains("too many pending uploads", Text(refused));

        // Once the input request expired, its slot is free, without DeleteExpired.
        _time.Advance(TimeSpan.FromSeconds(2));
        var bytes = RandomBytes(5000);
        var result = await client.CallToolAsync(Call("save_file", files.AddFile(bytes, "third.bin", "application/octet-stream")), TestContext.Current.CancellationToken);
        Assert.Equal(Describe(bytes), Text(result));
    }

    [Fact]
    public async Task RunningTool_CanceledByTheClient_HasItsBytesDeleted()
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var call = client.CallToolAsync(Call("slow_file", files.AddFile(new byte[5000], "data.bin", "application/octet-stream")), cts.Token).AsTask();
        await Probe.Started.WaitAsync();
        Assert.Single(StagedFiles());
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

        // The server learns of the cancellation from a notification, so its tool ends a little later.
        await _store.Deleted.WaitAsync();
        Assert.True(Probe.Ended.Task.IsCompleted);
        Assert.Empty(StagedFiles());
    }

    [Fact]
    public async Task Store_IsToldOfEveryRequestStateThatOwnsUploads()
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        // The upload request, then the tool's own input request after the upload.
        await Assert.ThrowsAnyAsync<Exception>(() =>
            client.CallToolAsync(Call("ask_file", files.AddFile(new byte[5000], "data.bin", "application/octet-stream")), TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(2, _store.Cleanups.Count);
        Assert.NotEqual(_store.Cleanups[0].RequestStateId, _store.Cleanups[1].RequestStateId);
        Assert.All(_store.Cleanups, cleanup =>
        {
            Assert.Equal(cleanup.ExpiresAt - TimeSpan.FromMinutes(1), cleanup.DueAt);
            Assert.Equal(cleanup.ExpiresAt, Assert.Single(cleanup.Uploads).ExpiresAt);
        });
        Assert.Equal(_store.Cleanups[0].Uploads[0].UploadId, _store.Cleanups[1].Uploads[0].UploadId);
    }

    [Fact]
    public async Task ConcurrentRetry_IsRefused_WithoutReadingTheBytesAgain()
    {
        using var files = NewFilesClient();
        var options = new McpClientOptions();
        files.Register(options);

        // Inside the files filter: while the server checks the retry's bytes, send a copy of the retry.
        Exception? duplicate = null;
        options.RequestFilters.Add(next => async (client, request, cancellationToken) =>
        {
            if (request.Params?["requestState"] is null || duplicate is not null)
            {
                return await next(client, request, cancellationToken);
            }

            _store.Arm();
            var first = next(client, request, cancellationToken).AsTask();
            await _store.Entered.Task.WaitAsync(Utils.TestConstants.DefaultTimeout, cancellationToken);
            var again = new JsonRpcRequest { Method = request.Method, Params = request.Params.DeepClone(), Context = request.Context };
            duplicate = await Record.ExceptionAsync(() => next(client, again, cancellationToken).AsTask());
            _store.Release();
            return await first;
        });
        await using var client = await CreateMcpClientForServer(options);
        var bytes = RandomBytes(5000);

        var result = await client.CallToolAsync(Call("save_file", files.AddFile(bytes, "data.bin", "application/octet-stream")), TestContext.Current.CancellationToken);

        Assert.Equal(Describe(bytes), Text(result));
        var error = Assert.IsType<McpProtocolException>(duplicate);
        Assert.Equal(McpErrorCode.InvalidParams, error.ErrorCode);
        Assert.Contains("in progress", error.Message);
        Assert.Equal(2, _store.Opens); // the check and the tool; the duplicate opened nothing
    }

    [Fact]
    public async Task StoreThatFailsToDelete_DoesNotFailAToolThatRan()
    {
        // An error would tell the client that the tool did not run, and a retry could run it twice.
        _store.FailDeletes = true;
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        var bytes = RandomBytes(5000);

        var result = await client.CallToolAsync(Call("save_file", files.AddFile(bytes, "data.bin", "application/octet-stream")), TestContext.Current.CancellationToken);

        Assert.NotEqual(true, result.IsError);
        Assert.Equal(Describe(bytes), Text(result));
        var warning = Assert.Single(MockLoggerProvider.LogMessages, m => m.EventId.Name == "FilesStagedDeleteFailed");
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, warning.LogLevel);
        Assert.IsType<IOException>(warning.Exception);

        // The bytes stay until the store removes expired files.
        Assert.Single(StagedFiles());
        _store.FailDeletes = false;
        _time.Advance(TimeSpan.FromMinutes(31));
        _store.DeleteExpired(TimeSpan.Zero);
        Assert.Empty(StagedFiles());
    }

    [Fact]
    public async Task StoreThatFailsToDelete_DoesNotHideWhyTheFileWasRefused()
    {
        _store.FailDeletes = true;
        using var files = NewFilesClient(options => options.TimeProvider = _time, corrupt: true);
        await using var client = await CreateClientAsync(files);

        var result = await client.CallToolAsync(Call("save_file", files.AddFile(RandomBytes(5000), "data.bin", "application/octet-stream")), TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("fail the digest check", Text(result));
        var warning = Assert.Single(MockLoggerProvider.LogMessages, m => m.EventId.Name == "FilesStagedDeleteFailed");
        Assert.IsType<IOException>(Assert.Single(Assert.IsType<AggregateException>(warning.Exception).InnerExceptions));
    }

    private McpFilesClient NewFilesClient() => NewFilesClient(options => options.TimeProvider = _time);

    /// <summary>Counts opens; once armed, holds the next open until released. Records cleanups, and signals the first deletion.</summary>
    private sealed class GatedStore(string directory, IDataProtectionProvider dataProtection) : FileSystemMcpFileUploadStore(directory, dataProtection)
    {
        private readonly TaskCompletionSource<bool> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed;
        private int _opens;

        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Opens => _opens;

        public List<McpFileUploadCleanup> Cleanups { get; } = [];

        public void Arm() => _armed = 1;

        public TaskCompletionSource<bool> Deleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override ValueTask OnRequestStateIssuedAsync(McpFileUploadCleanup cleanup, CancellationToken cancellationToken)
        {
            lock (Cleanups)
            {
                Cleanups.Add(cleanup);
            }

            return base.OnRequestStateIssuedAsync(cleanup, cancellationToken);
        }

        public void Release() => _release.TrySetResult(true);

        /// <summary>Gets or sets whether <see cref="DeleteAsync"/> throws without deleting anything.</summary>
        public bool FailDeletes { get; set; }

        public override async ValueTask DeleteAsync(McpFileUpload upload, CancellationToken cancellationToken)
        {
            if (FailDeletes)
            {
                throw new IOException("The storage is unavailable.");
            }

            await base.DeleteAsync(upload, cancellationToken);
            Deleted.TrySetResult(true);
        }

        public override async ValueTask<Stream?> OpenAsync(McpFileUpload upload, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _opens);
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                Entered.TrySetResult(true);
                await _release.Task.WaitAsync(Utils.TestConstants.DefaultTimeout, cancellationToken);
            }

            return await base.OpenAsync(upload, cancellationToken);
        }
    }
}
