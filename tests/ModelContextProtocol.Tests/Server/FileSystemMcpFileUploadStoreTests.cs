using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Extensions.Files;
using static ModelContextProtocol.Tests.Server.McpFilesTestHelpers;

#pragma warning disable MCPEXP006

namespace ModelContextProtocol.Tests.Server;

/// <summary>
/// <see cref="FileSystemMcpFileUploadStore"/> on its own, without a server: the upload route, tickets, used-requestState
/// records, slots and limits, <see cref="FileSystemMcpFileUploadStore.DeleteExpired"/>, and file modes. The store's
/// clock is a <see cref="FakeTimeProvider"/>.
/// </summary>
public sealed class FileSystemMcpFileUploadStoreTests : IDisposable
{
    private readonly string _staging = Path.Combine(Path.GetTempPath(), "mcp-files-store-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly EphemeralDataProtectionProvider _dataProtection = new();
    private readonly TestableStore _store;

    public FileSystemMcpFileUploadStoreTests()
    {
        _store = new TestableStore(_staging, _dataProtection) { TimeProvider = _time, UploadUrl = UploadUrl };
    }

    public void Dispose()
    {
        if (Directory.Exists(_staging))
        {
            Directory.Delete(_staging, recursive: true);
        }
    }

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task UploadSlot_AcceptsOneWrite_EvenAfterDelete()
    {
        var upload = NewUpload(NewUploadId(), 3, _time.GetUtcNow());
        var ticket = await IssueTicketAsync(upload);

        // A streamed body has no Content-Length; the store counts the bytes.
        Assert.Equal(201, await _store.ReceiveAsync(ticket, new MemoryStream([1, 2, 3]), contentLength: null, CancellationToken));
        Assert.Equal(409, await _store.ReceiveAsync(ticket, new MemoryStream([1, 2, 3]), 3, CancellationToken));
        await _store.DeleteAsync(upload, CancellationToken);
        Assert.Equal(409, await _store.ReceiveAsync(ticket, new MemoryStream([4, 5, 6]), 3, CancellationToken));
        Assert.Null(await _store.OpenAsync(upload, CancellationToken));
    }

    [Fact]
    public async Task UploadRoute_RejectsBadTicketsAndLengths()
    {
        var ticket = await IssueTicketAsync(NewUpload(NewUploadId(), 3, _time.GetUtcNow()));
        var tampered = ticket.Substring(0, ticket.Length - 2) + (ticket.EndsWith("AA", StringComparison.Ordinal) ? "BB" : "AA");
        var expired = await IssueTicketAsync(NewUpload(NewUploadId(), 3, _time.GetUtcNow(), TimeSpan.FromMinutes(-1), TimeSpan.FromMinutes(-1)));

        Assert.Equal(404, await _store.ReceiveAsync(null, new MemoryStream([1, 2, 3]), 3, CancellationToken));
        Assert.Equal(404, await _store.ReceiveAsync("", new MemoryStream([1, 2, 3]), 3, CancellationToken));
        Assert.Equal(404, await _store.ReceiveAsync(tampered, new MemoryStream([1, 2, 3]), 3, CancellationToken));
        Assert.Equal(404, await _store.ReceiveAsync(expired, new MemoryStream([1, 2, 3]), 3, CancellationToken));
        Assert.Equal(400, await _store.ReceiveAsync(ticket, new MemoryStream([1, 2]), 2, CancellationToken)); // declared length differs
        Assert.Equal(400, await _store.ReceiveAsync(ticket, new MemoryStream([1, 2, 3, 4]), contentLength: null, CancellationToken)); // overrun
        Assert.Equal(400, await _store.ReceiveAsync(ticket, new MemoryStream([1, 2]), contentLength: null, CancellationToken)); // short
        Assert.Equal(201, await _store.ReceiveAsync(ticket, new MemoryStream([1, 2, 3]), 3, CancellationToken)); // failed writes left the slot open
    }

    [Fact]
    public async Task UploadRoute_RefusesAChunkedBodyLargerThanDeclared_WhileStreaming()
    {
        var ticket = await IssueTicketAsync(NewUpload(NewUploadId(), 1000, _time.GetUtcNow()));
        using var body = new EndlessStream();

        var status = await _store.ReceiveAsync(ticket, body, contentLength: null, CancellationToken);

        Assert.Equal(400, status);

        // The store reads 81920 bytes at a time and stops at the first read past the declared size.
        Assert.True(body.BytesRead < 1000 + 2 * 81920, $"Read {body.BytesRead} bytes of an endless body.");
        Assert.Empty(Directory.EnumerateFiles(_staging));
    }

    [Fact]
    public async Task UploadRoute_ConcurrentWritesToOneSlot_OneSucceeds_OneConflicts()
    {
        var ticket = await IssueTicketAsync(NewUpload(NewUploadId(), 3, _time.GetUtcNow()));
        var slow = new GatedStream([1, 2, 3]);

        var first = _store.ReceiveAsync(ticket, slow, 3, CancellationToken);
        await slow.Started.WaitAsync();
        var second = await _store.ReceiveAsync(ticket, new MemoryStream([4, 5, 6]), 3, CancellationToken);
        slow.Release.TrySetResult(true);

        Assert.Equal(409, second);
        Assert.Equal(201, await first);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // a body that ignores cancellation is stopped at its next read
    public async Task UploadRoute_StopsAnUpload_ThatOutlivesItsRequestState(bool honorsCancellation)
    {
        var ticket = await IssueTicketAsync(NewUpload(NewUploadId(), 1000, _time.GetUtcNow()));
        var body = new TrickleStream(1000, honorsCancellation);

        var receiving = _store.ReceiveAsync(ticket, body, 1000, CancellationToken);
        await body.Waiting.WaitAsync();
        _time.Advance(TimeSpan.FromMinutes(30) + TimeSpan.FromSeconds(1)); // past the requestState's expiry
        body.Release.TrySetResult(true);

        Assert.Equal(404, await receiving);
        Assert.Empty(Directory.EnumerateFiles(_staging)); // neither the partial nor a staged file
    }

    [Fact]
    public async Task UploadRoute_StopsAnUpload_WhoseSlotIsDeletedMeanwhile()
    {
        var upload = NewUpload(NewUploadId(), 8 * 1024 * 1024, _time.GetUtcNow());
        var ticket = await IssueTicketAsync(upload);
        var body = new TrickleStream(upload.Size, honorsCancellation: true);

        var receiving = _store.ReceiveAsync(ticket, body, upload.Size, CancellationToken);
        await body.Waiting.WaitAsync();
        await _store.DeleteAsync(upload, CancellationToken); // as the cleanup of an unused requestState
        body.Release.TrySetResult(true);

        Assert.Equal(409, await receiving);

        // The store looks for the deletion after each MiB it writes, so it stops within the second MiB.
        Assert.True(body.BytesRead <= 2 * 1024 * 1024, $"Read {body.BytesRead} bytes after the slot was deleted.");
        Assert.Empty(Directory.EnumerateFiles(_staging));
    }

    [Fact]
    public async Task UploadCanceledMidTransfer_LeavesNoPartialFile_AndTheTicketCanBeUsedAgain()
    {
        var ticket = await IssueTicketAsync(NewUpload(NewUploadId(), 6, _time.GetUtcNow()));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        var body = new StallingStream([1, 2, 3]);

        var receive = _store.ReceiveAsync(ticket, body, 6, cts.Token);
        await body.Stalled.WaitAsync();
        Assert.Single(Directory.EnumerateFiles(_staging, "*.part"));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receive);
        Assert.Empty(Directory.EnumerateFiles(_staging));

        // Nothing was staged, so the client may send the bytes again.
        Assert.Equal(201, await _store.ReceiveAsync(ticket, new MemoryStream([1, 2, 3, 4, 5, 6]), 6, CancellationToken));
        Assert.Single(Directory.EnumerateFiles(_staging));
    }

    [Fact]
    public async Task UploadTicket_IsAccepted_OnlyByInstancesThatShareTheKeyRing()
    {
        var keys = Path.Combine(_staging, "keys");
        var issuing = new FileSystemMcpFileUploadStore(_staging, PersistedKeyRing(keys)) { UploadUrl = UploadUrl };
        var sharing = new FileSystemMcpFileUploadStore(_staging, PersistedKeyRing(keys));
        var other = new FileSystemMcpFileUploadStore(_staging, new EphemeralDataProtectionProvider());
        var target = await issuing.CreateTargetAsync(NewUpload(NewUploadId(), 3, DateTimeOffset.UtcNow), CancellationToken);
        var ticket = target.Headers![FileSystemMcpFileUploadStore.TicketHeaderName];

        Assert.Equal(404, await other.ReceiveAsync(ticket, new MemoryStream([1, 2, 3]), 3, CancellationToken));
        Assert.Equal(201, await sharing.ReceiveAsync(ticket, new MemoryStream([1, 2, 3]), 3, CancellationToken));
    }

    [Fact]
    public async Task UploadTickets_AreIsolated_ByProtectionDiscriminator()
    {
        var first = new FileSystemMcpFileUploadStore(_staging, _dataProtection) { UploadUrl = UploadUrl, ProtectionDiscriminator = "first" };
        var second = new FileSystemMcpFileUploadStore(_staging, _dataProtection) { UploadUrl = UploadUrl, ProtectionDiscriminator = "second" };
        var target = await first.CreateTargetAsync(NewUpload(NewUploadId(), 3, DateTimeOffset.UtcNow), CancellationToken);
        var ticket = target.Headers![FileSystemMcpFileUploadStore.TicketHeaderName];

        Assert.Throws<InvalidOperationException>(() => first.ProtectionDiscriminator = "changed");
        Assert.Equal(404, await second.ReceiveAsync(ticket, new MemoryStream([1, 2, 3]), 3, CancellationToken));
        Assert.Equal(201, await first.ReceiveAsync(ticket, new MemoryStream([1, 2, 3]), 3, CancellationToken));
    }

    [Theory]
    [InlineData("text/plain", "text/plain")]
    [InlineData("text/plain; charset=utf-8", "text/plain; charset=utf-8")]
    [InlineData("text/plain\r\nX-Injected: 1", "application/octet-stream")]
    [InlineData("text/plain\nX-Injected: 1", "application/octet-stream")]
    [InlineData("not a media type", "application/octet-stream")]
    public async Task UploadTarget_ContentType_FallsBackForAnInvalidMediaType(string mimeType, string expected)
    {
        var upload = NewUpload(NewUploadId(), 3, _time.GetUtcNow()) with { MimeType = mimeType };

        var target = await _store.CreateTargetAsync(upload, CancellationToken);

        Assert.Equal(expected, target.Headers!["Content-Type"]);
    }

    [Theory]
    [InlineData("../../../../../etc/passwd")]
    [InlineData("abcdefghijklmnop/qrstuv")]
    [InlineData("abc")]
    public async Task UnsafeUploadId_IsRefused_ByOpenAndDelete(string uploadId)
    {
        var upload = NewUpload(uploadId, 3, _time.GetUtcNow());

        await Assert.ThrowsAsync<ArgumentException>(() => _store.OpenAsync(upload, CancellationToken).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => _store.DeleteAsync(upload, CancellationToken).AsTask());
    }

    [Fact]
    public async Task TryConsume_RefusesAnExpiredRequestState()
    {
        var expiresAt = _time.GetUtcNow().AddMinutes(1);

        Assert.True(await _store.TryConsumeAsync("first", expiresAt, CancellationToken));
        _time.Advance(TimeSpan.FromMinutes(2));

        // After expiry, the record of "first" may be dropped: a late retry must still be refused.
        Assert.False(await _store.TryConsumeAsync("second", expiresAt, CancellationToken));
        Assert.False(await _store.TryConsumeAsync("first", expiresAt, CancellationToken));
    }

    [Fact]
    public async Task TryConsume_IsShared_ByInstancesThatShareTheDirectory()
    {
        var second = new FileSystemMcpFileUploadStore(_staging, _dataProtection) { TimeProvider = _time };
        var expiresAt = _time.GetUtcNow().AddMinutes(5);

        Assert.False(await second.IsConsumedAsync("state", CancellationToken));
        Assert.True(await _store.TryConsumeAsync("state", expiresAt, CancellationToken));

        // Another instance, as after a restart or behind a load balancer, sees the record and refuses a second use.
        Assert.True(await second.IsConsumedAsync("state", CancellationToken));
        Assert.False(await second.TryConsumeAsync("state", expiresAt, CancellationToken));
        Assert.True(await second.TryConsumeAsync("other", expiresAt, CancellationToken));
    }

    [Fact]
    public async Task TryConsume_ConcurrentCalls_ConsumeOnce()
    {
        var stores = Enumerable.Range(0, 8).Select(_ => new FileSystemMcpFileUploadStore(_staging, _dataProtection) { TimeProvider = _time }).ToArray();
        var expiresAt = _time.GetUtcNow().AddMinutes(5);

        var results = await Task.WhenAll(stores.Select(store => Task.Run(() => store.TryConsumeAsync("state", expiresAt, CancellationToken.None).AsTask())));

        Assert.Single(results, consumed => consumed);
    }

    [Fact]
    public async Task TryCleanUp_LeavesTheBytesOfAUsedRequestState()
    {
        var upload = NewUpload(NewUploadId(), 3, _time.GetUtcNow());
        Assert.Equal(201, await _store.ReceiveAsync(await IssueTicketAsync(upload), new MemoryStream([1, 2, 3]), 3, CancellationToken));
        var cleanup = new McpFileUploadCleanup { RequestStateId = "state", ExpiresAt = upload.ExpiresAt, DueAt = upload.ExpiresAt, Uploads = [upload] };

        Assert.True(await _store.TryConsumeAsync("state", upload.ExpiresAt, CancellationToken)); // a retry used it
        Assert.False(await _store.CleanUpNowAsync(cleanup, CancellationToken));
        Assert.Single(Directory.EnumerateFiles(_staging));

        var unused = new McpFileUploadCleanup { RequestStateId = "other", ExpiresAt = upload.ExpiresAt, DueAt = upload.ExpiresAt, Uploads = [upload] };
        Assert.True(await _store.CleanUpNowAsync(unused, CancellationToken));
        Assert.Empty(Directory.EnumerateFiles(_staging));
    }

    [Fact]
    public async Task TryCleanUp_DeletesTheOtherUploads_WhenOneFails()
    {
        var uploads = new[] { NewUpload(NewUploadId(), 3, _time.GetUtcNow()), NewUpload(NewUploadId(), 3, _time.GetUtcNow()) };
        foreach (var upload in uploads)
        {
            Assert.Equal(201, await _store.ReceiveAsync(await IssueTicketAsync(upload), new MemoryStream([1, 2, 3]), 3, CancellationToken));
        }

        _store.FailDeleteOf = uploads[0].UploadId;
        var cleanup = new McpFileUploadCleanup { RequestStateId = "state", ExpiresAt = uploads[0].ExpiresAt, DueAt = uploads[0].ExpiresAt, Uploads = uploads };

        var error = await Assert.ThrowsAsync<AggregateException>(() => _store.CleanUpNowAsync(cleanup, CancellationToken).AsTask());

        Assert.IsType<IOException>(Assert.Single(error.InnerExceptions));
        Assert.Equal(uploads[0].UploadId, Path.GetFileName(Assert.Single(Directory.EnumerateFiles(_staging))));
    }

    [Fact]
    public async Task DeleteExpired_KeepsRecords_WhoseFileTimeCouldNotBeSet()
    {
        var upload = NewUpload(NewUploadId(), 3, _time.GetUtcNow());
        var ticket = await IssueTicketAsync(upload);
        Assert.True(await _store.TryConsumeAsync("state", upload.ExpiresAt, CancellationToken));
        await _store.DeleteAsync(upload, CancellationToken);

        // As on a file share that refuses to set times: the records keep the time they were written.
        var records = new[] { "consumed", "done" }.SelectMany(d => Directory.EnumerateFiles(Path.Combine(_staging, d))).ToList();
        Assert.Equal(2, records.Count);
        foreach (var record in records)
        {
            File.SetLastWriteTimeUtc(record, _time.GetUtcNow().UtcDateTime);
        }

        _time.Advance(TimeSpan.FromMinutes(5));
        _store.DeleteExpired(TimeSpan.Zero);

        Assert.False(await _store.TryConsumeAsync("state", upload.ExpiresAt, CancellationToken));
        Assert.Equal(409, await _store.ReceiveAsync(ticket, new MemoryStream([1, 2, 3]), 3, CancellationToken));

        _time.Advance(TimeSpan.FromMinutes(26));
        _store.DeleteExpired(TimeSpan.Zero);
        Assert.All(records, record => Assert.False(File.Exists(record)));
    }

    [Fact]
    public async Task DeleteExpired_DuringUploads_KeepsTheirSlots()
    {
        // A partial upload is renamed when it completes, possibly between being listed and being examined. That needs many
        // tries to hit, so this test can miss a regression, but never fails without one.
        _store.MaxPendingUploads = 1;
        using var stop = new CancellationTokenSource();
        var cleaner = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                _store.DeleteExpired(TimeSpan.Zero);
            }
        }, CancellationToken);

        try
        {
            for (var i = 0; i < 500; i++)
            {
                var upload = NewUpload(NewUploadId(), 3, _time.GetUtcNow());
                Assert.Equal(201, await _store.ReceiveAsync(await IssueTicketAsync(upload), new MemoryStream([1, 2, 3]), 3, CancellationToken));
                await Assert.ThrowsAsync<McpFileRejectedException>(() => _store.CreateTargetAsync(NewUpload(NewUploadId(), 3, _time.GetUtcNow()), CancellationToken).AsTask());
                await _store.DeleteAsync(upload, CancellationToken);
            }
        }
        finally
        {
            stop.Cancel();
            await cleaner;
        }
    }

    [Fact]
    public async Task DeleteExpired_DuringUploads_KeepsTheirBytes()
    {
        // With the real clock, a file whose time is that of its last write has expired as soon as it is staged. Like the
        // test above, this one can miss a regression, but never fails without one.
        var store = new TestableStore(_staging, _dataProtection) { TimeProvider = TimeProvider.System, UploadUrl = UploadUrl };
        using var stop = new CancellationTokenSource();
        var cleaner = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                store.DeleteExpired(TimeSpan.Zero);
            }
        }, CancellationToken);

        try
        {
            for (var i = 0; i < 500; i++)
            {
                var upload = NewUpload(NewUploadId(), 3, DateTimeOffset.UtcNow);
                var target = await store.CreateTargetAsync(upload, CancellationToken);
                Assert.Equal(201, await store.ReceiveAsync(target.Headers![FileSystemMcpFileUploadStore.TicketHeaderName], new MemoryStream([1, 2, 3]), 3, CancellationToken));
                using (var staged = await store.OpenAsync(upload, CancellationToken))
                {
                    Assert.NotNull(staged);
                }

                await store.DeleteAsync(upload, CancellationToken);
            }
        }
        finally
        {
            stop.Cancel();
            await cleaner;
        }
    }

    [Fact]
    public async Task DeleteExpired_KeepsRecordsUntilTheirExpiryAndGracePeriod()
    {
        var upload = NewUpload(NewUploadId(), 3, _time.GetUtcNow());
        var ticket = await IssueTicketAsync(upload);
        Assert.True(await _store.TryConsumeAsync("state", upload.ExpiresAt, CancellationToken));
        await _store.DeleteAsync(upload, CancellationToken);

        _store.DeleteExpired(TimeSpan.Zero);

        // The ticket is still valid, so the slot record must still refuse a write; the requestState record must stay too.
        Assert.Equal(409, await _store.ReceiveAsync(ticket, new MemoryStream([1, 2, 3]), 3, CancellationToken));
        Assert.True(await _store.IsConsumedAsync("state", CancellationToken));

        // Past the requestState's expiry, the grace period still keeps the record.
        _time.Advance(TimeSpan.FromMinutes(31));
        _store.DeleteExpired(TimeSpan.FromHours(1));
        Assert.True(await _store.IsConsumedAsync("state", CancellationToken));

        _store.DeleteExpired(TimeSpan.Zero);
        Assert.False(await _store.IsConsumedAsync("state", CancellationToken));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_staging, "done")));
    }

    [Fact]
    public async Task DeleteExpired_FreesTheSlotsOfTheBytesItDeletes()
    {
        _store.MaxPendingUploads = 1;
        var upload = NewUpload(NewUploadId(), 3, _time.GetUtcNow(), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
        Assert.Equal(201, await _store.ReceiveAsync(await IssueTicketAsync(upload), new MemoryStream([1, 2, 3]), 3, CancellationToken));

        // Handed to a tool (or a task) that never deletes it: the slot counts for a day as a backstop.
        await _store.FinalizeNowAsync(upload, CancellationToken);
        _time.Advance(TimeSpan.FromMinutes(10));
        await Assert.ThrowsAsync<McpFileRejectedException>(() => _store.CreateTargetAsync(NewUpload(NewUploadId(), 3, _time.GetUtcNow()), CancellationToken).AsTask());

        // Once DeleteExpired removed the bytes, they no longer count.
        _store.DeleteExpired(TimeSpan.Zero);
        Assert.Empty(Directory.EnumerateFiles(_staging));
        await _store.CreateTargetAsync(NewUpload(NewUploadId(), 3, _time.GetUtcNow()), CancellationToken);
    }

    [Fact]
    public void DeleteExpired_RemovesPartialUploads_IdleForAnHourOrTheGracePeriod()
    {
        // A partial upload left behind, as by a process that stopped mid-transfer.
        var part = Path.Combine(_staging, NewUploadId() + ".part");
        File.WriteAllBytes(part, [1, 2, 3]);
        File.SetLastWriteTimeUtc(part, _time.GetUtcNow().UtcDateTime);

        _time.Advance(TimeSpan.FromMinutes(59));
        _store.DeleteExpired(TimeSpan.Zero);
        Assert.True(File.Exists(part)); // idle for less than the hour a transfer may take

        _time.Advance(TimeSpan.FromMinutes(2));
        _store.DeleteExpired(TimeSpan.FromHours(2));
        Assert.True(File.Exists(part)); // a longer grace period applies to partial uploads too

        _store.DeleteExpired(TimeSpan.Zero);
        Assert.False(File.Exists(part));
    }

    [Fact]
    public void FileSystemStore_ValidatesPathPrefixAndUploadUrl()
    {
        Assert.Throws<ArgumentException>(() => _store.PathPrefix = "/files/../x");
        Assert.Throws<ArgumentException>(() => _store.PathPrefix = "uploads");
        Assert.Throws<ArgumentException>(() => _store.UploadUrl = new Uri("http://uploads.example/u"));
        Assert.Throws<ArgumentException>(() => _store.UploadUrl = new Uri("https://user@uploads.example/u"));
        Assert.Throws<ArgumentException>(() => _store.UploadUrl = new Uri("https://uploads.example/u?key=1"));
        Assert.Throws<ArgumentException>(() => _store.UploadUrl = new Uri("https://uploads.example/u#part"));
        _store.PathPrefix = "/up/loads/";
        Assert.Equal("/up/loads", _store.PathPrefix);
        _store.UploadUrl = new Uri("http://127.0.0.1:5000/u");
    }

    [Fact]
    public void Limits_ArePositiveByDefault_AndRejectNegativeValues()
    {
        var store = new FileSystemMcpFileUploadStore(_staging, _dataProtection);

        Assert.True(store.MaxStagedBytes > 0);
        Assert.True(store.MaxPendingUploads > 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => store.MaxStagedBytes = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => store.MaxPendingUploads = -1);
    }

#if NET
    public static bool IsUnix => !OperatingSystem.IsWindows();

    [Fact(Skip = "Unix file modes only.", SkipUnless = nameof(IsUnix))]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void StagingDirectories_ArePrivate_OnUnix()
    {
        foreach (var directory in new[] { _staging, Path.Combine(_staging, "done"), Path.Combine(_staging, "consumed") })
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(directory));
        }
    }

    [Fact(Skip = "Unix file modes only.", SkipUnless = nameof(IsUnix))]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void ExistingStagingDirectory_IsTightened_OnlyWhenOthersHaveAccess_OnUnix()
    {
        var open = Path.Combine(_staging, "open");
        var restricted = Path.Combine(_staging, "restricted");
        Directory.CreateDirectory(open, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        File.SetUnixFileMode(open, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        Directory.CreateDirectory(restricted);
        File.SetUnixFileMode(restricted, UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.UserWrite);

        _ = new FileSystemMcpFileUploadStore(open, _dataProtection);
        _ = new FileSystemMcpFileUploadStore(restricted, _dataProtection);

        // 0755 becomes 0700; a directory that is already private keeps its mode.
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(open));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(restricted));
    }

    [Fact(Skip = "Unix file modes only.", SkipUnless = nameof(IsUnix))]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task StagedFiles_ArePrivate_OnUnix()
    {
        var ticket = await IssueTicketAsync(NewUpload(NewUploadId(), 3, _time.GetUtcNow()));
        Assert.Equal(201, await _store.ReceiveAsync(ticket, new MemoryStream([1, 2, 3]), 3, CancellationToken));

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Assert.Single(Directory.EnumerateFiles(_staging))));
    }
#endif

    private async Task<string> IssueTicketAsync(McpFileUpload upload)
    {
        var target = await _store.CreateTargetAsync(upload, CancellationToken);
        return target.Headers![FileSystemMcpFileUploadStore.TicketHeaderName];
    }

    private static IDataProtectionProvider PersistedKeyRing(string directory)
    {
        var services = new ServiceCollection();
        services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(directory)).SetApplicationName("mcp-files-tests");
        return services.BuildServiceProvider().GetRequiredService<IDataProtectionProvider>();
    }

    /// <summary>Exposes the store's protected steps that the server calls.</summary>
    private sealed class TestableStore(string directory, IDataProtectionProvider dataProtection) : FileSystemMcpFileUploadStore(directory, dataProtection)
    {
        /// <summary>Gets or sets the id of the upload whose deletion fails.</summary>
        public string? FailDeleteOf { get; set; }

        public override ValueTask DeleteAsync(McpFileUpload upload, CancellationToken cancellationToken) =>
            upload.UploadId == FailDeleteOf ? throw new IOException("The storage is unavailable.") : base.DeleteAsync(upload, cancellationToken);

        public ValueTask<bool> CleanUpNowAsync(McpFileUploadCleanup cleanup, CancellationToken cancellationToken) =>
            TryCleanUpAsync(cleanup, cancellationToken);

        public ValueTask<string?> FinalizeNowAsync(McpFileUpload upload, CancellationToken cancellationToken) =>
            FinalizeAsync(upload, cancellationToken);
    }

    /// <summary>A body that never ends; counts what was read.</summary>
    private sealed class EndlessStream : Stream
    {
        public long BytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            BytesRead += count;
            return count;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A body of <paramref name="total"/> bytes that waits, after its first read, until released.</summary>
    private sealed class TrickleStream(long total, bool honorsCancellation) : Stream
    {
        private int _reads;

        public long BytesRead { get; private set; }

        public TaskCompletionSource<bool> Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => total;
        public override long Position { get => BytesRead; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (++_reads == 2)
            {
                Waiting.TrySetResult(true);
                await (honorsCancellation ? Release.Task.WaitAsync(Utils.TestConstants.DefaultTimeout, cancellationToken) : Release.Task);
            }

            var take = (int)Math.Min(Math.Min(count, 100), total - BytesRead);
            if (_reads > 2)
            {
                take = (int)Math.Min(count, total - BytesRead);
            }

            BytesRead += take;
            return take;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A body that waits before its first read until released.</summary>
    private sealed class GatedStream(byte[] content) : Stream
    {
        private int _position;

        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => content.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Started.TrySetResult(true);
            await Release.Task.WaitAsync(Utils.TestConstants.DefaultTimeout, cancellationToken);
            var take = Math.Min(count, content.Length - _position);
            Array.Copy(content, _position, buffer, offset, take);
            _position += take;
            return take;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Returns <paramref name="first"/>, then waits for cancellation: a client that stops sending mid-transfer.</summary>
    private sealed class StallingStream(byte[] first) : Stream
    {
        private bool _sent;

        public TaskCompletionSource<bool> Stalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (!_sent)
            {
                _sent = true;
                Array.Copy(first, 0, buffer, offset, first.Length);
                return first.Length;
            }

            Stalled.TrySetResult(true);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
