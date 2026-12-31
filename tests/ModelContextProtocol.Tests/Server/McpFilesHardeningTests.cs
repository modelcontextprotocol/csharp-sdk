using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Files;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.Collections;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using static ModelContextProtocol.Tests.Server.McpFilesTestHelpers;

#pragma warning disable MCPEXP002, MCPEXP006

namespace ModelContextProtocol.Tests.Server;

/// <summary>
/// The server side for untrusted clients: principal binding, expiry, transports without an MCP address, quotas,
/// fail-closed type checks, and the store hooks. Each test configures its own server; the store's clock is a
/// <see cref="FakeTimeProvider"/>.
/// </summary>
public sealed class McpFilesHardeningTests : McpFilesTestBase
{
    private static readonly ClaimsPrincipal s_alice = User(new Claim("sub", "alice"));
    private static readonly ClaimsPrincipal s_bob = User(new Claim("sub", "bob"));

    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);

    /// <summary>The user the server sees on each request; <see langword="null"/> for anonymous requests.</summary>
    private volatile ClaimsPrincipal? _user;

    public McpFilesHardeningTests(ITestOutputHelper testOutputHelper) : base(testOutputHelper)
    {
        McpServerBuilder.Services.Configure<McpServerOptions>(options =>
            options.Filters.Message.IncomingFilters.Add(next => (context, cancellationToken) =>
            {
                if (_user is { } user)
                {
                    context.User = user;
                }

                return next(context, cancellationToken);
            }));
    }

    [Fact]
    public async Task Retry_ByAnotherPrincipal_IsRejected()
    {
        Start();
        _user = s_alice;
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files, onRetry: () => _user = s_bob);

        var error = await Assert.ThrowsAsync<McpProtocolException>(() => CallAsync(client, "save_file", files.AddFile(new byte[5000], "a.bin", "application/octet-stream")));

        Assert.Equal(McpErrorCode.InvalidParams, error.ErrorCode);
        Assert.Contains("principal", error.Message);
    }

    [Fact]
    public async Task AnonymousRetry_OfAnAuthenticatedRequestState_IsRejected()
    {
        Start();
        _user = s_alice;
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files, onRetry: () => _user = null);

        var error = await Assert.ThrowsAsync<McpProtocolException>(() => CallAsync(client, "save_file", files.AddFile(new byte[5000], "a.bin", "application/octet-stream")));

        Assert.Equal(McpErrorCode.InvalidParams, error.ErrorCode);
    }

    [Fact]
    public async Task Retry_BySamePrincipal_RunsTheTool()
    {
        Start();
        _user = s_alice;
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        var bytes = RandomBytes(5000);

        var result = await CallAsync(client, "save_file", files.AddFile(bytes, "a.bin", "application/octet-stream"));

        Assert.Equal(Describe(bytes), Text(result));
    }

    [Fact]
    public async Task AuthenticatedUserWithoutSubject_GetsAToolError()
    {
        Start();
        _user = User(new Claim(ClaimTypes.Name, "Alice"));
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var result = await CallAsync(client, "save_file", files.AddFile(new byte[5000], "a.bin", "application/octet-stream"));

        Assert.True(result.IsError);
        Assert.Contains("no name identifier, sub or oid claim", Text(result));
        Assert.Empty(Transfers);
    }

    [Fact]
    public async Task ExpiredRequestState_IsRejected()
    {
        Start();
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files, onRetry: () => _time.Advance(TimeSpan.FromMinutes(31)));

        var error = await Assert.ThrowsAsync<McpProtocolException>(() => CallAsync(client, "save_file", files.AddFile(new byte[5000], "a.bin", "application/octet-stream")));

        Assert.Equal(McpErrorCode.InvalidParams, error.ErrorCode);
        Assert.Single(Transfers);
    }

    [Fact]
    public async Task FileSystemStore_WithoutUploadUrl_RefusesOutOfBandFiles_OnAStreamTransport()
    {
        Start(urlTargets: false);
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var result = await CallAsync(client, "save_file", files.AddFile(new byte[5000], "a.bin", "application/octet-stream"));

        Assert.True(result.IsError);
        Assert.Contains("only over Streamable HTTP", Text(result));
        Assert.Empty(Transfers);
    }

    [Theory]
    [InlineData("""{"path":"/files/uploads","credentials":"omit"}""")]
    [InlineData("""{"url":"https://server.example/mcp/files/uploads","credentials":"include"}""")]
    [InlineData("""{"url":"http://server.example/mcp/files/uploads","credentials":"omit"}""")]
    [InlineData("""{"url":"https://server.example/mcp/files/uploads#part","credentials":"omit"}""")]
    [InlineData("""{"url":"https://user@server.example/mcp/files/uploads","credentials":"omit"}""")]
    [InlineData("""{"url":"https://server.example/u","credentials":"omit","headers":{"Authorization":"x"}}""")]
    [InlineData("""{"url":"https://server.example/u","credentials":"omit","headers":{"X-HTTP-Method-Override":"PUT"}}""")]
    [InlineData("""{"url":"https://server.example/u","credentials":"omit","method":"GET"}""")]
    [InlineData("""{"url":"https://server.example/u","credentials":"omit","method":"PUT","form":{"fields":[],"fileField":"file"}}""")]
    [InlineData("""{"url":"https://server.example/u","credentials":"omit","method":"POST","form":{"fields":[],"fileField":"file"},"headers":{"content-type":"multipart/form-data"}}""")]
    [InlineData("""{"url":"https://server.example/u","credentials":"omit","method":"POST","form":{"fields":[],"fileField":""}}""")]
    [InlineData("""{"url":"https://server.example/u","credentials":"omit","method":"POST","form":{"fields":[{"name":"a\"b","value":"x"}],"fileField":"file"}}""")]
    [InlineData("""{"url":"https://server.example/u","credentials":"omit","method":"POST","form":{"fields":[{"name":"a\u0001","value":"x"}],"fileField":"file"}}""")]
    [InlineData("""{"url":"https://server.example/u","credentials":"omit","method":"POST","form":{"fields":[{"name":"file","value":"x"}],"fileField":"file"}}""")]
    [InlineData("""{"url":"https://server.example/u","credentials":"omit","method":"POST","form":{"fields":[{"name":"key","value":"a\r\nb"}],"fileField":"file"}}""")]
    public async Task InvalidTargets_FromAStore_AreRefused_BeforeTheClientSeesThem(string target)
    {
        Start(store: new FixedTargetStore(Staging, DataProtection, JsonNode.Parse(target)!.AsObject()) { TimeProvider = _time });
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        // The SDK turns the server's InvalidOperationException into a tool error without details.
        var result = await CallAsync(client, "save_file", files.AddFile(new byte[5000], "a.bin", "application/octet-stream"));

        Assert.True(result.IsError);
        Assert.DoesNotContain("server.example", Text(result));
        Assert.Empty(Transfers);
    }

    [Fact]
    public async Task ValidTarget_FromAStore_ReachesTheClient()
    {
        // The control for the test above: the same store, with a target the server lets through.
        Start(store: new FixedTargetStore(Staging, DataProtection, JsonNode.Parse("""{"url":"https://server.example/mcp/files/uploads","credentials":"omit"}""")!.AsObject()) { TimeProvider = _time });
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        // The target carries no ticket, so the store refuses the bytes and the call fails after the transfer.
        await Record.ExceptionAsync(() => CallAsync(client, "save_file", files.AddFile(new byte[5000], "a.bin", "application/octet-stream")));

        Assert.Equal([UploadUrl.AbsolutePath], Transfers);
    }

    [Fact]
    public async Task PathDownload_IsRefused_OnAStreamTransport()
    {
        Start();
        using var files = NewFilesClient(AcceptDownloads);
        await using var client = await CreateClientAsync(files);

        var result = await client.CallToolAsync("path_download", cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
    }

    [Fact]
    public async Task UploadTargetLifetime_SetsTheTargetExpiry_AndTheTicketValidity()
    {
        Start(options => options.UploadTargetLifetime = TimeSpan.FromMinutes(5));
        var issued = _time.GetUtcNow();
        var captured = new List<JsonObject>();
        using var files = NewFilesClient();
        await using var client = await CreateCapturingClientAsync(files, captured);

        var (target, ticket) = await CaptureTargetAsync(client, files, captured);
        Assert.Equal(issued + TimeSpan.FromMinutes(5), DateTimeOffset.Parse(target["expiresAt"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));

        _time.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
        Assert.Equal(404, await Store.ReceiveAsync(ticket, new MemoryStream(new byte[5000]), 5000, TestContext.Current.CancellationToken));

        var (_, fresh) = await CaptureTargetAsync(client, files, captured);
        _time.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(201, await Store.ReceiveAsync(fresh, new MemoryStream(new byte[5000]), 5000, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UploadTarget_CarriesTheTicketInAHeader_NotInTheUrl()
    {
        Start();
        var captured = new List<JsonObject>();
        using var files = NewFilesClient();
        await using var client = await CreateCapturingClientAsync(files, captured);

        var (target, ticket) = await CaptureTargetAsync(client, files, captured);

        Assert.Equal(UploadUrl.AbsoluteUri, target["url"]!.GetValue<string>());
        Assert.StartsWith("mcpu2.", ticket);
        Assert.DoesNotContain(ticket, target["url"]!.GetValue<string>());
    }

    [Fact]
    public async Task MaxFilesPerCall_Exceeded_IsAToolError()
    {
        Start(options => options.MaxFilesPerCall = 2);
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var result = await CallManyAsync(client, [.. Enumerable.Range(0, 3).Select(i => files.AddFile(new byte[10], $"{i}.bin", "application/octet-stream"))]);

        Assert.True(result.IsError);
        Assert.Contains("more than 2 files", Text(result));
    }

    [Fact]
    public async Task PerPrincipalQuota_InAStoreSubclass_RefusesOverLimit_AndIsReleasedWhenTheToolReturns()
    {
        var store = new PrincipalQuotaStore(Staging, DataProtection, limit: 6000) { TimeProvider = _time };
        Start(store: store);
        _user = s_alice;
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var refused = await CallAsync(client, "save_file", files.AddFile(new byte[7000], "big.bin", "application/octet-stream"));
        Assert.True(refused.IsError);
        Assert.Contains("quota", Text(refused));
        Assert.Empty(Transfers);

        // Released once the tool returned, so the same user can upload again.
        for (var i = 0; i < 2; i++)
        {
            var bytes = RandomBytes(5000);
            Assert.Equal(Describe(bytes), Text(await CallAsync(client, "save_file", files.AddFile(bytes, $"{i}.bin", "application/octet-stream"))));
        }

        Assert.Equal(0, store.Staged(store.LastPrincipal!));
    }

    [Fact]
    public async Task PerPrincipalQuota_InAStoreSubclass_IsReleasedWhenAnAbandonedRequestStateExpires()
    {
        var store = new PrincipalQuotaStore(Staging, DataProtection, limit: 6000) { TimeProvider = _time };
        Start(store: store);
        _user = s_alice;
        using (var abandoningFiles = NewFilesClient())
        await using (var abandoning = await CreateClientAsync(abandoningFiles, onRetry: () => throw new InvalidOperationException("The client went away.")))
        {
            await Assert.ThrowsAnyAsync<Exception>(() => CallAsync(abandoning, "save_file", abandoningFiles.AddFile(new byte[5000], "a.bin", "application/octet-stream")));
        }

        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        var refused = await CallAsync(client, "save_file", files.AddFile(new byte[5000], "b.bin", "application/octet-stream"));
        Assert.True(refused.IsError);
        Assert.Contains("quota", Text(refused));

        // DeleteAsync never runs for the abandoned upload: its slot stops counting once its requestState expires.
        _time.Advance(TimeSpan.FromMinutes(30) + TimeSpan.FromSeconds(1));
        var bytes = RandomBytes(5000);
        Assert.Equal(Describe(bytes), Text(await CallAsync(client, "save_file", files.AddFile(bytes, "c.bin", "application/octet-stream"))));
    }

    /// <summary>
    /// A per-principal byte quota, as a host implements it: a slot counts from when its target is issued until
    /// <c>DeleteAsync</c>, or until its <c>requestState</c> expires (this store deletes abandoned uploads by age, without <c>DeleteAsync</c>).
    /// </summary>
    private sealed class PrincipalQuotaStore(string directory, IDataProtectionProvider dataProtection, long limit)
        : FileSystemMcpFileUploadStore(directory, dataProtection)
    {
        private readonly Dictionary<string, (string Principal, long Size, DateTimeOffset ExpiresAt)> _slots = [];

        public string? LastPrincipal { get; private set; }

        public long Staged(string principal)
        {
            lock (_slots)
            {
                return _slots.Values.Where(s => s.Principal == principal && s.ExpiresAt >= TimeProvider.GetUtcNow()).Sum(s => s.Size);
            }
        }

        public override async ValueTask<UploadTarget> CreateTargetAsync(McpFileUpload upload, CancellationToken cancellationToken)
        {
            var principal = LastPrincipal = upload.PrincipalId ?? "anonymous";
            lock (_slots)
            {
                var now = TimeProvider.GetUtcNow();
                foreach (var id in _slots.Where(s => s.Value.ExpiresAt < now).Select(s => s.Key).ToList())
                {
                    _slots.Remove(id);
                }

                if (_slots.Values.Where(s => s.Principal == principal).Sum(s => s.Size) + upload.Size > limit)
                {
                    throw new McpFileRejectedException("Your upload quota is used up.");
                }

                _slots[upload.UploadId] = (principal, upload.Size, upload.ExpiresAt);
            }

            try
            {
                return await base.CreateTargetAsync(upload, cancellationToken);
            }
            catch
            {
                Release(upload.UploadId); // the server deletes only the targets it got
                throw;
            }
        }

        protected override ValueTask OnRequestStateIssuedAsync(McpFileUploadCleanup cleanup, CancellationToken cancellationToken)
        {
            lock (_slots)
            {
                foreach (var upload in cleanup.Uploads)
                {
                    if (_slots.TryGetValue(upload.UploadId, out var slot) && cleanup.ExpiresAt > slot.ExpiresAt)
                    {
                        _slots[upload.UploadId] = slot with { ExpiresAt = cleanup.ExpiresAt };
                    }
                }
            }

            return base.OnRequestStateIssuedAsync(cleanup, cancellationToken);
        }

        public override ValueTask DeleteAsync(McpFileUpload upload, CancellationToken cancellationToken)
        {
            Release(upload.UploadId);
            return base.DeleteAsync(upload, cancellationToken);
        }

        private void Release(string uploadId)
        {
            lock (_slots)
            {
                _slots.Remove(uploadId);
            }
        }
    }

    [Fact]
    public async Task StagedBytesQuota_RefusesACallThatWouldExceedIt()
    {
        Start(configureStore: store => store.MaxStagedBytes = 8000);
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files, onRetry: () => throw new InvalidOperationException("The client went away."));

        await Assert.ThrowsAnyAsync<Exception>(() => CallAsync(client, "save_file", files.AddFile(new byte[5000], "a.bin", "application/octet-stream")));
        var refused = await CallAsync(client, "save_file", files.AddFile(new byte[5000], "b.bin", "application/octet-stream"));

        Assert.True(refused.IsError);
        Assert.Contains("too many pending uploads", Text(refused));
    }

    [Fact]
    public async Task StoreLimit_RefusingALaterFile_DeletesTheSlotsAlreadyIssued()
    {
        Start(configureStore: store => store.MaxPendingUploads = 1);
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var refused = await CallManyAsync(client, [files.AddFile(new byte[5000], "a.bin", "application/octet-stream"), files.AddFile(new byte[5000], "b.bin", "application/octet-stream")]);

        Assert.True(refused.IsError);
        Assert.Contains("too many pending uploads", Text(refused));
        Assert.Empty(Transfers);

        // The slot issued for the first file was deleted, so the only slot is free again.
        var bytes = RandomBytes(5000);
        Assert.Equal(Describe(bytes), Text(await CallAsync(client, "save_file", files.AddFile(bytes, "c.bin", "application/octet-stream"))));
    }

    [Fact]
    public async Task Quota_IsReleased_WhenTheToolReturns()
    {
        Start(configureStore: store => store.MaxPendingUploads = 1);
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        var first = RandomBytes(5000);
        var second = RandomBytes(5000);

        Assert.Equal(Describe(first), Text(await CallAsync(client, "save_file", files.AddFile(first, "a.bin", "application/octet-stream"))));
        Assert.Equal(Describe(second), Text(await CallAsync(client, "save_file", files.AddFile(second, "b.bin", "application/octet-stream"))));
    }

    [Fact]
    public async Task Quota_IsReleased_WhenTheRetryFails()
    {
        Start(configureStore: store => store.MaxPendingUploads = 1);
        using var discarding = NewFilesClient(discard: true);
        await using var client = await CreateClientAsync(discarding);

        var failed = await CallAsync(client, "save_file", discarding.AddFile(new byte[5000], "a.bin", "application/octet-stream"));
        Assert.True(failed.IsError);
        Assert.Contains("have not arrived", Text(failed));

        var again = await CallAsync(client, "save_file", discarding.AddFile(new byte[5000], "b.bin", "application/octet-stream"));
        Assert.Contains("have not arrived", Text(again)); // not refused by the quota
    }

    [Fact]
    public async Task StoreRefusal_IsAToolError()
    {
        Start(store: new RefusingStore(Staging, DataProtection) { TimeProvider = _time });
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var result = await CallAsync(client, "save_file", files.AddFile(new byte[5000], "a.bin", "application/octet-stream"));

        Assert.True(result.IsError);
        Assert.Equal("Your storage quota is used up.", Text(result));
        Assert.Empty(Transfers);
    }

    [Fact]
    public async Task StagedBytes_ThatVanishBeforeTheContentCheck_FailTheFile()
    {
        Start(store: new MisservingStore(Staging, DataProtection, _ => null) { TimeProvider = _time });
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var result = await CallAsync(client, "save_image", files.AddFile(Png(5000), "x.png", "image/png"));

        Assert.True(result.IsError);
        Assert.Contains("have not arrived; the tool did not run", Text(result));
    }

    [Fact]
    public async Task StagedText_ThatReadsLongerThanVerified_FailsTheContentCheck()
    {
        Start(store: new MisservingStore(Staging, DataProtection, bytes => new MemoryStream([.. bytes, (byte)'x'])) { TimeProvider = _time });
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var result = await CallAsync(client, "save_text", files.AddFile(System.Text.Encoding.UTF8.GetBytes(new string('a', 5000)), "a.txt", "text/plain"));

        Assert.True(result.IsError);
        Assert.Contains("does not match its declared type", Text(result));
    }

    [Fact]
    public async Task FileTools_AreListed_ForClientsWithoutTheExtension_WhenNotHidden()
    {
        Start(options => options.HideFileToolsFromClientsWithoutExtension = false);
        await using var client = await CreateMcpClientForServer();

        var tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(tools, t => t.Name == "save_file");
    }

    [Fact]
    public async Task FileTools_AreHidden_FromClientsWithoutTheExtension_ByDefault()
    {
        Start();
        await using var client = await CreateMcpClientForServer();

        var tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.DoesNotContain(tools, t => t.Name == "save_file");
        Assert.Contains(tools, t => t.Name == "plain");
    }

    [Theory]
    [InlineData("image/svg+xml", "x.svg", 50)] // inline
    [InlineData("image/svg+xml", "x.svg", 5000)] // out of band: refused before the upload
    [InlineData("image/webp", "x.webp", 5000)] // refused by its declared type alone: the content is never looked at
    public async Task RestrictedTool_RefusesTypesItCannotCheck(string mimeType, string name, int size)
    {
        Start();
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var result = await CallAsync(client, "save_image", files.AddFile(Svg(size), name, mimeType));

        Assert.True(result.IsError);
        Assert.Contains("cannot check", Text(result));
        Assert.Empty(Transfers);
    }

    [Theory]
    [InlineData("save_pdf", "x.pdf", "application/pdf", "%PDF-1.7", false)]
    [InlineData("save_pdf", "x.pdf", "application/octet-stream", "%PDF-1.7", false)] // claims nothing: the extension's type is checked
    [InlineData("save_pdf", "x.pdf", "application/octet-stream", "<html>", true)]
    [InlineData("save_pdf", "x.pdf", "text/html", "%PDF-<script>", true)] // the tool would see text/html, which was never checked
    [InlineData("save_pdf", "x.pdf", "text/plain", "%PDF-1.7", false)] // both types are checked
    [InlineData("save_pdf", "x.pdf", "application/x-pdf", "%PDF-1.7", false)]
    [InlineData("save_zip", "x.zip", "application/x-zip-compressed", "PK\u0003\u0004", false)]
    public async Task FileAcceptedByItsExtension_MustDeclareATypeTheServerChecked(string tool, string name, string mimeType, string content, bool isError)
    {
        Start();
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        var bytes = System.Text.Encoding.ASCII.GetBytes(content);

        var result = await CallAsync(client, tool, files.AddFile(bytes, name, mimeType));

        Assert.Equal(isError, result.IsError is true);
        if (!isError)
        {
            Assert.Equal(Describe(bytes), Text(result));
        }
    }

    [Fact]
    public async Task FileAcceptedByItsExtension_WithAnUncheckedType_IsRefusedBeforeTheUpload()
    {
        Start();
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var result = await CallAsync(client, "save_pdf", files.AddFile(new byte[5000], "x.pdf", "text/html"));

        Assert.True(result.IsError);
        Assert.Contains("cannot check", Text(result));
        Assert.Empty(Transfers);
    }

    [Fact]
    public async Task RestrictedTool_AcceptsATypeItChecks()
    {
        Start();
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        var png = Png(5000);

        var result = await CallAsync(client, "save_image", files.AddFile(png, "x.png", "image/png"));

        Assert.Equal(Describe(png), Text(result));
    }

    [Fact]
    public async Task TrustDeclaredType_AcceptsATypeTheServerCannotCheck()
    {
        Start();
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        var svg = Svg(5000);

        var result = await CallAsync(client, "save_image_trusting", files.AddFile(svg, "x.svg", "image/svg+xml"));

        Assert.Equal(Describe(svg), Text(result));
    }

    [Theory]
    [InlineData(50)]
    [InlineData(5000)]
    public async Task ContentInspector_DecidesForTypesTheServerCannotCheck_AndCanRefuseOthers(int size)
    {
        var seen = new List<(string MimeType, bool Verified, int FirstByte)>();
        Start(options => options.ContentInspector = async (context, cancellationToken) =>
        {
            using var stream = await context.OpenReadAsync(cancellationToken);
            lock (seen)
            {
                seen.Add((context.File.MimeType, context.VerifiedBySignature, stream.ReadByte()));
            }

            return context.File.MimeType == "image/svg+xml";
        });
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        var svg = Svg(size);

        var accepted = await CallAsync(client, "save_image", files.AddFile(svg, "x.svg", "image/svg+xml"));
        var refused = await CallAsync(client, "save_image", files.AddFile(Png(size), "x.png", "image/png"));

        Assert.Equal(Describe(svg), Text(accepted));
        Assert.True(refused.IsError);
        Assert.Equal([("image/svg+xml", false, (int)'<'), ("image/png", true, 0x89)], seen);
    }

    [Theory]
    [InlineData("hello, world\n", false)]
    [InlineData("caf\u00e9 \u2713", false)]
    [InlineData("binary\0data", true)]
    [InlineData("\u001b[31mred", true)]
    public async Task PlainText_IsCheckedAsText(string text, bool isError)
    {
        Start();
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var result = await CallAsync(client, "save_text", files.AddFile(System.Text.Encoding.UTF8.GetBytes(text), "x.txt", "text/plain"));

        Assert.Equal(isError, result.IsError is true);
    }

    [Theory]
    [InlineData(-1, false)] // multi-byte characters across the server's reads
    [InlineData(4500, true)] // a control character past the first 4 KiB
    [InlineData(150_000, true)]
    [InlineData(-2, true)] // a character cut off at the end
    public async Task OutOfBandText_IsCheckedInEveryByte(int controlAt, bool isError)
    {
        Start();
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        var text = new System.Text.StringBuilder(new string('x', 5000));
        while (text.Length < 200_000)
        {
            text.Append("caf\u00e9 \u20ac \U0001F600\n");
        }

        var bytes = System.Text.Encoding.UTF8.GetBytes(text.ToString());
        if (controlAt >= 0)
        {
            while (bytes[controlAt] >= 0x80)
            {
                controlAt++; // to the next ASCII character, keeping the rest valid UTF-8
            }

            bytes[controlAt] = 0x01;
        }
        else if (controlAt == -2)
        {
            bytes = [.. bytes, 0xE2, 0x82]; // the first two bytes of a three-byte character
        }

        var result = await CallAsync(client, "save_text", files.AddFile(bytes, "x.txt", "text/plain"));

        Assert.Equal(isError, result.IsError is true);
        Assert.Single(Transfers);
        if (isError)
        {
            Assert.Contains("does not match its declared type", Text(result));
        }
    }

    [Theory]
    [InlineData("valid", false)]
    [InlineData("algorithm", true)]
    [InlineData("short_digest", true)]
    [InlineData("padded_digest", true)]
    [InlineData("content_type", true)]
    [InlineData("duplicate_header", true)]
    [InlineData("no_media_type", true)]
    public async Task DownloadTargets_ThatAClientWouldReject_FailInTheTool(string kind, bool isError)
    {
        Start();
        using var files = NewFilesClient(AcceptDownloads);
        await using var client = await CreateClientAsync(files);

        var result = await client.CallToolAsync("download_kind", new Dictionary<string, object?> { ["kind"] = kind }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(isError, result.IsError is true);
    }

    [Fact]
    public async Task ToolThatAsksForInput_GetsAFreshLifetime_ForTheAnswer()
    {
        Start();
        using var files = NewFilesClient();
        var options = new McpClientOptions();
        options.Handlers.ElicitationHandler = (_, _) => new ValueTask<ElicitResult>(new ElicitResult { Action = "accept" });

        // Each retry 20 minutes after the previous request: the answer comes 40 minutes after the upload request, past
        // its 30-minute requestState, but within the fresh lifetime of the tool's own input request.
        await using var client = await CreateClientAsync(files, options, onRetry: () => _time.Advance(TimeSpan.FromMinutes(20)));
        var bytes = RandomBytes(5000);

        var result = await CallAsync(client, "ask_file", files.AddFile(bytes, "a.bin", "application/octet-stream"));

        Assert.Equal("accept " + Describe(bytes), Text(result));
        Assert.Empty(StagedFiles());
    }

    [Fact]
    public async Task StagedBytes_OfAToolThatNeverRuns_AreDeleted()
    {
        Start();
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var result = await CallAsync(client, "never_runs", files.AddFile(new byte[5000], "a.bin", "application/octet-stream"));

        Assert.Equal("deferred", Text(result));
        Assert.Single(StagedFiles()); // a task could still run the tool

        _time.Advance(TimeSpan.FromMinutes(30) + TimeSpan.FromSeconds(1));
        Store.DeleteExpired(TimeSpan.Zero);
        Assert.Empty(StagedFiles());
    }

    [Fact]
    public async Task DownloadOnlyTool_WithoutDownloadSetting_IsMissingCapability()
    {
        Start();
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var error = await Assert.ThrowsAsync<MissingRequiredClientCapabilityException>(() =>
            client.CallToolAsync("export_only", cancellationToken: TestContext.Current.CancellationToken).AsTask());

        Assert.IsType<JsonObject>(McpFiles.GetSettings(error.RequiredCapabilities.Extensions)?["download"]);
    }

    [Fact]
    public async Task DownloadOnlyTool_WithDownloadSetting_Runs()
    {
        Start();
        using var files = NewFilesClient(AcceptDownloads);
        await using var client = await CreateClientAsync(files);

        var result = await client.CallToolAsync("export_only", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("ok", Text(result));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DownloadTool_WithExplicitMetadata_CanOfferDownloads(bool requiresDownload)
    {
        // The metadata has no method, so the server cannot see that the tool takes a McpToolFiles.
        McpServerBuilder.WithTools([McpServerTool.Create(
            (McpToolFiles files) =>
            {
                files.AddDownload(new DownloadTarget { MimeType = "text/plain", Size = 1, Url = "https://server.example/d" });
                return "offered";
            },
            new()
            {
                Name = "explicit_download",
                Metadata = requiresDownload ? [new McpRequiresDownloadAttribute()] : [],
                Services = new ServiceCollection().AddScoped<McpToolFiles>().BuildServiceProvider(),
            })]);
        Start();
        var offered = 0;
        using var files = NewFilesClient(options => options.DownloadHandler = (context, _) =>
        {
            offered += context.Downloads.Count;
            return default;
        });
        await using var client = await CreateClientAsync(files);

        var result = await client.CallToolAsync("explicit_download", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("offered", Text(result));
        Assert.Equal(1, offered);
    }

    [Theory]
    [InlineData("attachment")]
    [InlineData("attachment_with_converter")]
    [InlineData("attachment_with_hidden_members")]
    [InlineData("polymorphic_attachment")]
    [InlineData("attachment_with_converted_base")]
    [InlineData("message")]
    public async Task OwnTypeWithSomeMembersOfAFileInput_IsNotAFile(string tool)
    {
        Start();
        await using var client = await CreateMcpClientForServer(); // without the extension, which hides file tools

        var tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = tool,
            Arguments = new Dictionary<string, JsonElement>
            {
                ["value"] = JsonDocument.Parse(tool == "message"
                    ? """{"extra":1,"attachment":{"id":"a","mimeType":"text/plain","size":2,"data":"aGk="}}"""
                    : """{"id":"a","mimeType":"text/plain","size":2,"data":"aGk="}""").RootElement,
            },
        }, TestContext.Current.CancellationToken);

        Assert.Contains(tools, t => t.Name == tool);
        Assert.Equal("aGk=", Text(result));
    }

    [Fact]
    public async Task ArgumentsNamedLikeTheMembersOfAFileInput_AreNotAFile()
    {
        // Without the method in the metadata, only the schema tells what the tool takes.
        McpServerBuilder.WithTools([McpServerTool.Create(
            (string id, string mimeType, long size, string data) => data,
            new() { Name = "flat", Metadata = [] })]);
        Start();
        await using var client = await CreateMcpClientForServer();

        var result = await client.CallToolAsync(
            "flat",
            new Dictionary<string, object?> { ["id"] = "a", ["mimeType"] = "text/plain", ["size"] = 2, ["data"] = "aGk=" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("aGk=", Text(result));
    }

    [Fact]
    public async Task FileInput_NestedInAnObject_FailsClosed()
    {
        Start();
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = "nested",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["wrapper"] = JsonDocument.Parse("""{"file":{"id":"f","mimeType":"text/html","size":2,"data":"aGk="}}""").RootElement,
            },
        }, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("did not run", Text(result));
    }

    [Theory]
    [InlineData("nested")]
    [InlineData("json")]
    [InlineData("untyped_collection")]
    [InlineData("own_collection")]
    [InlineData("own_json_collection")]
    [InlineData("derived")]
    [InlineData("private_base_member")]
    [InlineData("converter_after_member")]
    [InlineData("generic_untyped_collection")]
    [InlineData("expanding")]
    public async Task FileInput_InAHandWrittenSchema_OfAToolWithItsMethod_FailsClosed(string kind)
    {
        // The schema leaves out the optional members, so it looks like OwnTypeWithSomeMembersOfAFileInput_IsNotAFile; the parameter's type tells.
        McpServerToolCreateOptions options = new()
        {
            Name = "hand_written",
            SerializerOptions = ToolSerializerOptions,
            Services = new ServiceCollection().AddSingleton<Expanding<int>>().BuildServiceProvider(), // no schema can be generated for it
        };
        var tool = kind switch
        {
            "nested" => McpServerTool.Create((Wrapper wrapper) => "ran", options),
            "json" => McpServerTool.Create((JsonElement wrapper) => "ran", options),
            "untyped_collection" => McpServerTool.Create((ArrayList wrapper) => "ran", options),
            "own_collection" => McpServerTool.Create((WrapperQueue wrapper) => "ran", options),
            "own_json_collection" => McpServerTool.Create((JsonMap wrapper) => "ran", options),
            "derived" => McpServerTool.Create((Source wrapper) => "ran", options),
            "private_base_member" => McpServerTool.Create((DerivedFromPrivateWrapper wrapper) => "ran", options),
            "converter_after_member" => McpServerTool.Create((KeyValuePair<AttachmentWithConverter, AttachmentId> wrapper) => "ran", options),
            "generic_untyped_collection" => McpServerTool.Create((Bag<int> wrapper) => "ran", options),
            "expanding" => McpServerTool.Create((Expanding<int> wrapper) => "ran", options),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        tool.ProtocolTool.InputSchema = JsonDocument.Parse("""
            {"type":"object","properties":{"wrapper":{"type":"object","properties":{"file":{"type":"object","properties":{"id":{},"mimeType":{},"size":{},"data":{}}}}}}}
            """).RootElement.Clone();
        McpServerBuilder.WithTools([tool]);
        Start();
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = "hand_written",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["wrapper"] = JsonDocument.Parse("""{"file":{"id":"f","mimeType":"text/html","size":2,"data":"aGk="}}""").RootElement,
            },
        }, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("did not run", Text(result));
    }

    [Fact]
    public async Task ToolCreatedWithoutItsMethodInMetadata_FailsClosed()
    {
        Start();
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var result = await CallAsync(client, "explicit_metadata", new FileInput { Id = "f", MimeType = "text/plain", Size = 2, Data = "aGk=" });

        Assert.True(result.IsError);
        Assert.Contains("did not run", Text(result));
    }

    [Fact]
    public async Task IMcpFile_OfAToolCreatedWithoutItsMethodInMetadata_BindsToNothing()
    {
        // Without the method there is no file argument to check, so the IMcpFile has no checked file to bind to.
        Start();
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var result = await CallAsync(client, "explicit_metadata_argument", new FileInput { Id = "f", MimeType = "text/plain", Size = 2, Data = "aGk=" });

        Assert.True(result.IsError);
        AssertRefusedBinding();
    }

    [Fact]
    public async Task MarkedSchema_IsMadeToRequireTheFileInputShape()
    {
        Start();
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        var file = tools.Single(t => t.Name == "bare_schema").ProtocolTool.InputSchema.GetProperty("properties").GetProperty("file");

        Assert.Equal("object", file.GetProperty("type").GetString());
        Assert.Equal(["id", "mimeType", "size"], file.GetProperty("required").EnumerateArray().Select(e => e.GetString()).OrderBy(s => s, StringComparer.Ordinal));
        Assert.True(file.GetProperty("properties").TryGetProperty("data", out _));
    }

    [Fact]
    public async Task StoreVerification_AndFinalize_PinTheBytesTheToolReads()
    {
        var store = new HandleStore(Staging, DataProtection) { TimeProvider = _time };
        Start(store: store);
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        var bytes = RandomBytes(5000);

        var result = await CallAsync(client, "save_file", files.AddFile(bytes, "a.bin", "application/octet-stream"));

        Assert.Equal(Describe(bytes), Text(result));
        Assert.Equal(["verified"], store.Finalized); // finalized once, with the handle VerifyAsync returned
        Assert.Equal(["finalized"], store.Opened); // only the tool read the bytes, through the finalized handle
    }

    [Fact]
    public async Task FailedFinalize_IsAToolError_AndDeletesTheBytes()
    {
        Start(store: new HandleStore(Staging, DataProtection) { FailFinalize = true, TimeProvider = _time });
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var result = await CallAsync(client, "save_file", files.AddFile(new byte[5000], "a.bin", "application/octet-stream"));

        Assert.True(result.IsError);
        Assert.Equal("Cannot commit.", Text(result));
        Assert.Empty(StagedFiles());
    }

    private void Start(
        Action<McpFilesServerOptions>? configure = null,
        FileSystemMcpFileUploadStore? store = null,
        bool urlTargets = true,
        Action<FileSystemMcpFileUploadStore>? configureStore = null)
    {
        store ??= new FileSystemMcpFileUploadStore(Staging, DataProtection) { TimeProvider = _time };
        configureStore?.Invoke(store);
        Assert.Same(_time, store.TimeProvider);
        if (urlTargets)
        {
            store.UploadUrl = UploadUrl;
        }

        WithFiles(store, configure)
            .WithTools<Tools>(ToolSerializerOptions)
            .WithTools([
                McpServerTool.Create((FileInput file) => "ran", new() { Name = "explicit_metadata", Metadata = ["no method"], SerializerOptions = McpFiles.SerializerOptions }),
                McpServerTool.Create((IMcpFile file) => "ran", new() { Name = "explicit_metadata_argument", Metadata = ["no method"], SerializerOptions = McpFiles.SerializerOptions }),
                BareSchemaTool()]);

        // Inside the files filter: answers for one tool with an alternate result without running it, as a task store
        // that never starts the task would.
        McpServerBuilder.Services.Configure<McpServerOptions>(options =>
            options.Filters.Request.CallToolWithAlternateFilters.Add((request, next, cancellationToken) =>
                request.Params?.Name == "never_runs"
                    ? new(ResultOrAlternate<CallToolResult>.FromAlternate(
                        new CallToolResult { Content = [new TextContentBlock { Text = "deferred" }] }, McpJsonUtilities.DefaultOptions.GetTypeInfo<CallToolResult>()))
                    : next(request, cancellationToken)));
        StartServer();
    }

    private static McpServerTool BareSchemaTool()
    {
        var tool = McpServerTool.Create(() => "none", new() { Name = "bare_schema" });
        tool.ProtocolTool.InputSchema = JsonDocument.Parse("""{"type":"object","properties":{"file":{"x-mcp-file":{}}}}""").RootElement.Clone();
        return tool;
    }

    /// <summary>A client that captures the upload targets of each upload request and stops before the transfer.</summary>
    private Task<McpClient> CreateCapturingClientAsync(McpFilesClient files, List<JsonObject> captured)
    {
        var options = new McpClientOptions();
        files.Register(options);

        // Inside the files filter: sees the server's response before the files client transfers anything.
        options.RequestFilters.Add(next => async (client, request, cancellationToken) =>
        {
            var response = await next(client, request, cancellationToken);
            if (response.Result?["_meta"]?[McpFiles.ExtensionId]?["uploads"] is JsonArray uploads)
            {
                captured.Add(uploads[0]!.AsObject());
                throw new InvalidOperationException("Captured.");
            }

            return response;
        });
        return CreateMcpClientForServer(options);
    }

    /// <summary>Makes a call with a 5000-byte file and returns its upload target and ticket.</summary>
    private static async Task<(JsonObject Target, string Ticket)> CaptureTargetAsync(McpClient client, McpFilesClient files, List<JsonObject> captured)
    {
        var count = captured.Count;
        await Assert.ThrowsAnyAsync<Exception>(() => CallAsync(client, "save_file", files.AddFile(new byte[5000], "a.bin", "application/octet-stream")));
        Assert.Equal(count + 1, captured.Count);
        var target = captured[^1];
        return (target, target["headers"]![FileSystemMcpFileUploadStore.TicketHeaderName]!.GetValue<string>());
    }

    /// <summary>For <see cref="McpFilesTestBase.NewFilesClient"/>: a client that accepts downloads, and so advertises the <c>download</c> setting.</summary>
    private static void AcceptDownloads(McpFilesClientOptions options) => options.DownloadHandler = (_, _) => default;

    private static async Task<CallToolResult> CallAsync(McpClient client, string tool, FileInput file) =>
        await client.CallToolAsync(Call(tool, file), TestContext.Current.CancellationToken);

    private static async Task<CallToolResult> CallManyAsync(McpClient client, FileInput[] files) =>
        await client.CallToolAsync(new CallToolRequestParams
        {
            Name = "many",
            Arguments = new Dictionary<string, JsonElement> { ["files"] = JsonSerializer.SerializeToElement(files, McpFilesJsonContext.Default.FileInputArray) },
        }, TestContext.Current.CancellationToken);

    private static ClaimsPrincipal User(params Claim[] claims) => new(new ClaimsIdentity(claims, "test"));

    private static byte[] Svg(int size)
    {
        var bytes = new byte[size];
        "<svg xmlns='http://www.w3.org/2000/svg'><script>alert(1)</script></svg>"u8.ToArray().AsSpan(0, Math.Min(size, 71)).CopyTo(bytes);
        return bytes;
    }

    private static byte[] Png(int size)
    {
        var bytes = RandomBytes(size);
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(bytes, 0);
        return bytes;
    }

    [McpServerToolType]
    public sealed class Tools
    {
        [McpServerTool(Name = "save_image")]
        public static Task<string> SaveImage([McpFile(Accept = ["image/*"])] IMcpFile file, CancellationToken cancellationToken) =>
            McpFilesTestTools.SaveFile(file, cancellationToken);

        [McpServerTool(Name = "save_image_trusting")]
        public static Task<string> SaveImageTrusting([McpFile(Accept = ["image/*"], TrustDeclaredType = true)] IMcpFile file, CancellationToken cancellationToken) =>
            McpFilesTestTools.SaveFile(file, cancellationToken);

        [McpServerTool(Name = "save_text")]
        public static Task<string> SaveText([McpFile(Accept = ["text/plain"])] IMcpFile file, CancellationToken cancellationToken) =>
            McpFilesTestTools.SaveFile(file, cancellationToken);

        [McpServerTool(Name = "save_pdf")]
        public static Task<string> SavePdf([McpFile(Accept = [".pdf"])] IMcpFile file, CancellationToken cancellationToken) =>
            McpFilesTestTools.SaveFile(file, cancellationToken);

        [McpServerTool(Name = "save_zip")]
        public static Task<string> SaveZip([McpFile(Accept = [".zip"])] IMcpFile file, CancellationToken cancellationToken) =>
            McpFilesTestTools.SaveFile(file, cancellationToken);

        [McpServerTool(Name = "attachment")]
        public static string TakeAttachment(Attachment value) => value.Data;

        [McpServerTool(Name = "attachment_with_converter")]
        public static string TakeAttachmentWithConverter(AttachmentWithConverter value) => value.Data;

        [McpServerTool(Name = "attachment_with_hidden_members")]
        public static string TakeAttachmentWithHiddenMembers(AttachmentWithHiddenMembers value) => value.Data;

        [McpServerTool(Name = "polymorphic_attachment")]
        public static string TakePolymorphicAttachment(PolymorphicAttachment value) => value.Data;

        [McpServerTool(Name = "attachment_with_converted_base")]
        public static string TakeAttachmentWithConvertedBase(AttachmentWithConvertedBase value) => value.Data!;

        [McpServerTool(Name = "message")]
        public static string TakeMessage(Message value) => value.Attachment.Data;

        [McpServerTool(Name = "many")]
        public static string Many(IMcpFile[] files) => $"{files.Length} files";

        [McpServerTool(Name = "never_runs")]
        public static string NeverRuns(IMcpFile file) => "ran";

        [McpServerTool(Name = "export_only"), McpRequiresDownload]
        public static string ExportOnly() => "ok";

        [McpServerTool(Name = "path_download")]
        public static string PathDownload(McpToolFiles files)
        {
            files.AddDownload(new DownloadTarget { MimeType = "text/plain", Size = 1, Path = "/files/downloads/x" });
            return "offered";
        }

        [McpServerTool(Name = "download_kind")]
        public static string DownloadKind(McpToolFiles files, string kind)
        {
            const string EmptySha256 = "47DEQpj8HBSa-_TImW-5JCeuQeRkm5NMpJWZG3hSuFU";
            var target = new DownloadTarget { Name = "x.txt", MimeType = "text/plain", Size = 0, Url = "https://server.example/d", Digest = new FileDigest { Value = EmptySha256 } };
            switch (kind)
            {
                case "algorithm": target.Digest.Algorithm = "sha-512"; break;
                case "short_digest": target.Digest.Value = "abc"; break;
                case "padded_digest": target.Digest.Value = EmptySha256 + "="; break;
                case "content_type": target.Headers = new Dictionary<string, string> { ["Content-Type"] = "text/plain" }; break;
                case "duplicate_header": target.Headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["X-Key"] = "a", ["x-key"] = "b" }; break;
                case "no_media_type": target.MimeType = ""; break;
            }

            files.AddDownload(target);
            return "offered";
        }

        [McpServerTool(Name = "nested")]
        public static string Nested(Wrapper wrapper) => wrapper.File?.Data ?? "no data";
    }

    public sealed record Attachment(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("mimeType")] string MimeType,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("data")] string Data);

    /// <summary>A member with a converter does not tell what it holds, but it is not the file.</summary>
    public sealed record AttachmentWithConverter(
        [property: JsonPropertyName("id")] AttachmentId Id,
        [property: JsonPropertyName("mimeType")] string MimeType,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("data")] string Data);

    /// <summary>Members that are not serialized do not count.</summary>
    public sealed record AttachmentWithHiddenMembers(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("mimeType")] string MimeType,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("data")] string Data)
    {
        [JsonIgnore]
        public Wrapper? Source { get; set; }

        internal Wrapper? Cached { get; set; }
    }

    /// <summary>The derived types are known, and hold no file either.</summary>
    [JsonDerivedType(typeof(NamedAttachment), "named")]
    public record PolymorphicAttachment(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("mimeType")] string MimeType,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("data")] string Data);

    public sealed record NamedAttachment(string Id, string MimeType, long Size, string Data, string Title)
        : PolymorphicAttachment(Id, MimeType, Size, Data);

    [JsonConverter(typeof(ConvertedBaseConverter))]
    public class ConvertedBase;

    /// <summary>A type does not inherit the converter of its base type.</summary>
    public sealed class AttachmentWithConvertedBase : ConvertedBase
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("mimeType")]
        public string? MimeType { get; set; }

        [JsonPropertyName("size")]
        public long Size { get; set; }

        [JsonPropertyName("data")]
        public string? Data { get; set; }
    }

    public sealed class ConvertedBaseConverter : JsonConverter<ConvertedBase>
    {
        public override ConvertedBase Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, ConvertedBase value, JsonSerializerOptions options) => throw new NotSupportedException();
    }

    public sealed record Message(
        [property: JsonPropertyName("extra")] JsonElement Extra,
        [property: JsonPropertyName("attachment")] Attachment Attachment);

    [JsonConverter(typeof(AttachmentIdConverter))]
    public readonly record struct AttachmentId(string Value);

    public sealed class AttachmentIdConverter : JsonConverter<AttachmentId>
    {
        public override AttachmentId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => new(reader.GetString()!);

        public override void Write(Utf8JsonWriter writer, AttachmentId value, JsonSerializerOptions options) => writer.WriteStringValue(value.Value);
    }

    public sealed class Wrapper
    {
        public FileInput? File { get; set; }
    }

    public sealed class WrapperQueue : Queue<Wrapper>;

    public sealed class JsonMap : Dictionary<string, JsonElement>;

    public sealed class Bag<T> : IEnumerable
    {
        public IEnumerator GetEnumerator() => Array.Empty<T>().GetEnumerator();
    }

    /// <summary>Every member type is a new one, without end.</summary>
    public sealed class Expanding<T>
    {
        public Expanding<List<T>>? Next { get; set; }
    }

    [JsonDerivedType(typeof(FileSource), "file")]
    public abstract class Source;

    public sealed class FileSource : Source
    {
        public Wrapper? Wrapper { get; set; }
    }

    public class PrivateWrapper
    {
        [JsonInclude]
        private Wrapper? Wrapper { get; set; }
    }

    public sealed class DerivedFromPrivateWrapper : PrivateWrapper;

    private static readonly JsonSerializerOptions ToolSerializerOptions = new(McpFiles.SerializerOptions)
    {
        TypeInfoResolver = JsonTypeInfoResolver.Combine(McpFiles.SerializerOptions.TypeInfoResolver, HardeningJsonContext.Default),
    };

    /// <summary>Issues the same, possibly invalid, target for every upload.</summary>
    private sealed class FixedTargetStore(string directory, IDataProtectionProvider dataProtection, JsonObject target)
        : FileSystemMcpFileUploadStore(directory, dataProtection)
    {
        public override ValueTask<UploadTarget> CreateTargetAsync(McpFileUpload upload, CancellationToken cancellationToken)
        {
            var copy = (JsonObject)target.DeepClone();
            copy["fileId"] = upload.FileId;
            var meta = new JsonObject { ["uploads"] = new JsonArray(copy) }.Deserialize(McpFilesJsonContext.Default.UploadRequestMeta)!;
            return new(meta.Uploads[0]);
        }
    }

    /// <summary>Refuses every upload, as a store with its own quota would.</summary>
    private sealed class RefusingStore(string directory, IDataProtectionProvider dataProtection) : FileSystemMcpFileUploadStore(directory, dataProtection)
    {
        public override ValueTask<UploadTarget> CreateTargetAsync(McpFileUpload upload, CancellationToken cancellationToken) =>
            throw new McpFileRejectedException("Your storage quota is used up.");
    }

    /// <summary>Verifies the staged bytes with their SHA-256, then serves what <paramref name="serve"/> makes of them.</summary>
    private sealed class MisservingStore(string directory, IDataProtectionProvider dataProtection, Func<byte[], Stream?> serve)
        : FileSystemMcpFileUploadStore(directory, dataProtection)
    {
        protected override async ValueTask<McpFileUploadVerification?> VerifyAsync(McpFileUpload upload, CancellationToken cancellationToken)
        {
            using var stream = await base.OpenAsync(upload, cancellationToken);
            if (stream is null)
            {
                return null;
            }

            using var sha = SHA256.Create();
            return new McpFileUploadVerification { Length = stream.Length, Sha256 = McpFiles.Base64Url(sha.ComputeHash(stream)) };
        }

        public override async ValueTask<Stream?> OpenAsync(McpFileUpload upload, CancellationToken cancellationToken)
        {
            using var stream = await base.OpenAsync(upload, cancellationToken);
            if (stream is null)
            {
                return null;
            }

            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            return serve(copy.ToArray());
        }
    }

    /// <summary>Answers verification from the file system with a handle, finalizes to another handle, and records what is opened.</summary>
    private sealed class HandleStore(string directory, IDataProtectionProvider dataProtection) : FileSystemMcpFileUploadStore(directory, dataProtection)
    {
        public bool FailFinalize { get; init; }

        public List<string?> Finalized { get; } = [];

        public List<string?> Opened { get; } = [];

        protected override async ValueTask<McpFileUploadVerification?> VerifyAsync(McpFileUpload upload, CancellationToken cancellationToken)
        {
            // As storage that computes the checksum itself: no read through OpenAsync.
            Assert.NotNull(upload.Digest);
            var verification = await base.VerifyAsync(upload, cancellationToken);
            if (verification is null)
            {
                return null;
            }

            using var sha = SHA256.Create();
            var bytes = await StagedBytesAsync(upload);
            return new McpFileUploadVerification { Length = verification.Length, Sha256 = McpFiles.Base64Url(sha.ComputeHash(bytes)), Handle = "verified" };
        }

        protected override ValueTask<string?> FinalizeAsync(McpFileUpload upload, CancellationToken cancellationToken)
        {
            Finalized.Add(upload.Handle);
            return FailFinalize ? throw new McpFileRejectedException("Cannot commit.") : new("finalized");
        }

        public override ValueTask<Stream?> OpenAsync(McpFileUpload upload, CancellationToken cancellationToken)
        {
            lock (Opened)
            {
                Opened.Add(upload.Handle);
            }

            return base.OpenAsync(upload, cancellationToken);
        }

        private async Task<byte[]> StagedBytesAsync(McpFileUpload upload)
        {
            using var stream = await base.OpenAsync(upload, CancellationToken.None);
            using var copy = new MemoryStream();
            await stream!.CopyToAsync(copy);
            return copy.ToArray();
        }
    }
}

[JsonSerializable(typeof(McpFilesHardeningTests.Wrapper))]
[JsonSerializable(typeof(McpFilesHardeningTests.Attachment))]
[JsonSerializable(typeof(McpFilesHardeningTests.AttachmentWithConverter))]
[JsonSerializable(typeof(McpFilesHardeningTests.AttachmentWithHiddenMembers))]
[JsonSerializable(typeof(McpFilesHardeningTests.PolymorphicAttachment))]
[JsonSerializable(typeof(McpFilesHardeningTests.AttachmentWithConvertedBase))]
[JsonSerializable(typeof(McpFilesHardeningTests.Message))]
[JsonSerializable(typeof(McpFilesHardeningTests.Bag<int>))]
[JsonSerializable(typeof(ArrayList))]
[JsonSerializable(typeof(McpFilesHardeningTests.WrapperQueue))]
[JsonSerializable(typeof(McpFilesHardeningTests.JsonMap))]
[JsonSerializable(typeof(McpFilesHardeningTests.Source))]
[JsonSerializable(typeof(McpFilesHardeningTests.DerivedFromPrivateWrapper))]
[JsonSerializable(typeof(KeyValuePair<McpFilesHardeningTests.AttachmentWithConverter, McpFilesHardeningTests.AttachmentId>))]
internal sealed partial class HardeningJsonContext : JsonSerializerContext;
