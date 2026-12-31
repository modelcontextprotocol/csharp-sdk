using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Files;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ModelContextProtocol.Tests.Utils;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

#pragma warning disable MCPEXP002, MCPEXP006

namespace ModelContextProtocol.Tests.Client;

/// <summary>
/// The client side of the Files extension. The server only advertises the extension; a request filter registered after
/// the files filter plays the server's <c>tools/list</c> and <c>tools/call</c> answers, and an
/// <see cref="HttpMessageHandler"/> plays the storage.
/// </summary>
public sealed class McpFilesClientTests : ClientServerTestBase
{
    private static readonly Uri s_serverAddress = new("https://server.example/mcp");
    private readonly string _staging = Path.Combine(Path.GetTempPath(), "mcp-files-client-tests", Guid.NewGuid().ToString("N"));
    private readonly List<JsonObject> _rounds = [];
    private readonly Storage _storage = new();
    private readonly List<McpFileDownloadContext> _offered = [];
    private readonly List<JsonObject?> _listings = [];

    public McpFilesClientTests(ITestOutputHelper testOutputHelper) : base(testOutputHelper, startServer: false)
    {
        Directory.CreateDirectory(_staging);
        var dataProtection = new EphemeralDataProtectionProvider();
        McpServerBuilder.Services.AddSingleton<IDataProtectionProvider>(dataProtection);
        McpServerBuilder
            .WithFiles(options =>
            {
                options.MaxInlineBytes = 100;
                options.UploadStore = new FileSystemMcpFileUploadStore(Path.Combine(_staging, "store"), dataProtection);
            })
            .WithTools<Tools>(McpFiles.SerializerOptions);
        StartServer();
    }

    public override void Dispose()
    {
        if (Directory.Exists(_staging))
        {
            Directory.Delete(_staging, recursive: true);
        }

        base.Dispose();
    }

    [Fact]
    public async Task SecondUploadRequest_AfterAnotherRound_FailsTheCall()
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request => State(request) switch
        {
            null => UploadRequest(file.Id, "s1"),
            "s1" => new JsonObject { ["resultType"] = "input_required", ["requestState"] = "s2" },
            _ => UploadRequest(file.Id, "s3"),
        });

        var error = await Assert.ThrowsAsync<McpFileTransferException>(() => CallAsync(client, new JsonObject { ["file"] = Node(file) }));

        Assert.Contains("second upload request", error.Message);
        Assert.Single(_storage.Requests);
        Assert.Equal(3, _rounds.Count);
    }

    [Fact]
    public async Task UploadRequest_AfterAnotherRound_IsAnswered()
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request => State(request) switch
        {
            null => new JsonObject { ["resultType"] = "input_required", ["requestState"] = "s1" },
            "s1" => UploadRequest(file.Id, "s2"),
            _ => Complete(),
        });

        await CallAsync(client, new JsonObject { ["file"] = Node(file) });

        var request = Assert.Single(_storage.Requests);
        Assert.Equal("https://server.example/mcp/up/load", request.Uri.ToString());
        Assert.Equal(Bytes(5000), request.Body);
    }

    [Fact]
    public async Task Retry_SendsTheSameArguments_EvenIfTheFileChanged()
    {
        var path = Path.Combine(_staging, "small.txt");
        File.WriteAllBytes(path, Bytes(50));
        using var files = NewFilesClient();
        var file = files.AddFile(path);
        await using var client = await ConnectAsync(files, request =>
        {
            if (State(request) is null)
            {
                File.WriteAllBytes(path, new byte[50]);
                return new JsonObject { ["resultType"] = "input_required", ["requestState"] = "s1" };
            }

            return Complete();
        });

        await CallAsync(client, new JsonObject { ["file"] = Node(file) });

        Assert.Equal(2, _rounds.Count);
        Assert.Equal(Convert.ToBase64String(Bytes(50)), _rounds[0]["arguments"]!["file"]!["data"]!.GetValue<string>());
        Assert.Equal(_rounds[0]["arguments"]!.ToJsonString(), _rounds[1]["arguments"]!.ToJsonString());
    }

    [Theory]
    [InlineData(10, "longer")]
    [InlineData(-10, "shorter")]
    [InlineData(0, "digest")]
    public async Task ChangedFile_FailsTheOutOfBandTransfer(int delta, string reason)
    {
        var path = Path.Combine(_staging, "large.bin");
        File.WriteAllBytes(path, Bytes(5000));
        using var files = NewFilesClient();
        var file = files.AddFile(path);
        File.WriteAllBytes(path, delta == 0 ? new byte[5000] : Bytes(5000 + delta));
        await using var client = await ConnectAsync(files, request => State(request) is null ? UploadRequest(file.Id, "s1") : Complete());

        var error = await Assert.ThrowsAsync<McpFileTransferException>(() => CallAsync(client, new JsonObject { ["file"] = Node(file) }));

        Assert.Contains(reason, error.Message);
        Assert.Single(_rounds);
        Assert.All(_storage.Requests, r => Assert.Null(r.Body));
    }

    [Fact]
    public async Task ChangedFile_FailsTheInlineCall()
    {
        var path = Path.Combine(_staging, "small.bin");
        File.WriteAllBytes(path, Bytes(50));
        using var files = NewFilesClient();
        var file = files.AddFile(path);
        File.WriteAllBytes(path, Bytes(60));
        await using var client = await ConnectAsync(files, _ => Complete());

        var error = await Assert.ThrowsAsync<McpFileTransferException>(() => CallAsync(client, new JsonObject { ["file"] = Node(file) }));

        Assert.Contains("longer", error.Message);
        Assert.Empty(_rounds);
    }

    [Fact]
    public async Task DuplicateFileIds_AreRejected()
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(10), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, _ => Complete());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CallAsync(client, new JsonObject { ["files"] = new JsonArray(Node(file), Node(file)) }));

        Assert.Contains("more than once", error.Message);
        Assert.Empty(_rounds);
    }

    [Theory]
    [InlineData(80, true)] // with it, the added file no longer fits the inline limit of 100 and goes out of band
    [InlineData(120, false)] // alone above the inline limit
    public async Task InlineDataOfTheCaller_CountsAgainstTheBudget(int size, bool accepted)
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(50), "a.bin", "application/octet-stream");
        var own = new JsonObject { ["id"] = "own", ["mimeType"] = "text/plain", ["size"] = size, ["data"] = Convert.ToBase64String(Bytes(size)) };
        await using var client = await ConnectAsync(files, request => State(request) is null ? UploadRequest(file.Id, "s1") : Complete());

        if (accepted)
        {
            await CallAsync(client, new JsonObject { ["own"] = own, ["file"] = Node(file) });
            Assert.Null(_rounds[0]["arguments"]!["file"]!["data"]);
            Assert.Single(_storage.Requests);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => CallAsync(client, new JsonObject { ["own"] = own, ["file"] = Node(file) }));
            Assert.Empty(_rounds);
        }
    }

    [Fact]
    public async Task Downloads_SkipInvalidEntries()
    {
        using var files = NewFilesClient();

        var offered = await OfferAsync(files,
            Download(d => d["extra"] = 1),
            Download(d => d.Remove("credentials")),
            Download(d => d["digest"] = new JsonObject { ["value"] = "abc" }),
            Download(d => d["size"] = "large"),
            Download(d => d["expiresAt"] = "2099-01-01T00:00:00"),
            Download(d => d["digest"]!["value"] = "abc"),
            Download(d => d["digest"]!["value"] = McpFiles.Base64Url(new byte[32]).Substring(0, 42) + "B"),
            Download(d => d["headers"] = new JsonObject { ["X-A"] = "1", ["x-a"] = "2" }),
            "not an object",
            Download());

        var download = Assert.Single(offered);
        Assert.Equal("report.bin", download.Name);
        Assert.Equal(3, download.Size);
        Assert.Equal(new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero), download.ExpiresAt);
    }

    [Theory]
    [InlineData("""{"mimeType":"text/plain","size":3,"path":"/a","path":"/b","credentials":"omit"}""")]
    [InlineData("""{"mimeType":"text/plain","size":3,"path":"/a","credentials":"omit","headers":{"X-A":"1","X-A":"2"}}""")]
    [InlineData("""{"mimeType":"text/plain","size":3,"path":"/a","credentials":"omit","digest":{"algorithm":"sha-256","value":"x","value":"y"}}""")]
    public async Task Downloads_WithADuplicateMember_AreSkipped(string target)
    {
        using var files = NewFilesClient();

        var offered = await OfferAsync(files, JsonNode.Parse(target), Download());

        Assert.Equal("report.bin", Assert.Single(offered).Name);
        Assert.Equal(1, Assert.Single(_offered).OmittedCount);
    }

    [Fact]
    public async Task Downloads_WithADuplicateMemberInTheirMeta_AreOffered()
    {
        // Clients ignore a target's _meta, whatever its value.
        using var files = NewFilesClient();

        Assert.Single(await OfferAsync(files, JsonNode.Parse("""{"mimeType":"text/plain","size":3,"path":"/a","credentials":"omit","_meta":{"a":1,"a":2}}""")));
    }

    [Theory]
    [InlineData("""{"a":1,"a":2}""")]
    [InlineData("""{"a":1,"a":2,"io.modelcontextprotocol/files":{"downloads":[]}}""")]
    public async Task ResultMetaWithADuplicateMember_IsRemoved_AndDoesNotFailTheCall(string meta)
    {
        using var files = NewFilesClient();
        await using var client = await ConnectAsync(files, _ =>
        {
            var result = Complete();
            result["_meta"] = JsonNode.Parse(meta);
            return result;
        });

        var result = await CallAsync(client, []);

        Assert.Null(result.Meta);
        Assert.Empty(_offered);
    }

    [Fact]
    public async Task DuplicateDownloadsMember_DoesNotFailTheCall()
    {
        using var files = NewFilesClient();
        await using var client = await ConnectAsync(files, _ =>
        {
            var result = Complete(Download());
            result["_meta"]![McpFiles.ExtensionId] = JsonNode.Parse("""{"downloads":[],"downloads":[]}""");
            return result;
        });

        var result = await CallAsync(client, []);

        Assert.Null(result.Meta?[McpFiles.ExtensionId]);
        Assert.Empty(_offered);
    }

    [Theory]
    [InlineData("2099-01-01t00:00:00z", "2099-01-01T00:00:00Z")]
    [InlineData("2098-12-31T23:59:60Z", "2098-12-31T23:59:59Z")]
    public async Task Downloads_ReadLowercaseTimestampsAndLeapSeconds(string expiresAt, string expected)
    {
        using var files = NewFilesClient();

        var download = Assert.Single(await OfferAsync(files, Download(d => d["expiresAt"] = expiresAt)));

        Assert.Equal(DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), download.ExpiresAt);
    }

    [Fact]
    public async Task Downloads_AreRemovedFromResults_AndNotDeclared_WithoutAHandler()
    {
        using var files = new McpFilesClient(new McpFilesClientOptions { ServerAddress = s_serverAddress, HttpMessageHandler = _storage });
        var options = new McpClientOptions();
        files.Register(options);
        Assert.Null(McpFiles.GetSettings(options.Capabilities!.Extensions)!["download"]);
        await using var client = await ConnectAsync(files, _ => Complete(Download()), options);

        var result = await CallAsync(client, []);

        Assert.Null(result.Meta?[McpFiles.ExtensionId]);
        Assert.Equal(1, result.Meta?["other"]?.GetValue<int>());
        Assert.DoesNotContain(McpFiles.ExtensionId, JsonSerializer.Serialize(result, McpJsonUtilities.DefaultOptions));
        Assert.Empty(_offered);
        Assert.Empty(_storage.Requests);
    }

    [Fact]
    public async Task Downloads_AreRemovedFromResults_AndHandedToTheHandler()
    {
        using var files = NewFilesClient();
        var options = new McpClientOptions();
        files.Register(options);
        Assert.NotNull(McpFiles.GetSettings(options.Capabilities!.Extensions)!["download"]);
        await using var client = await ConnectAsync(files, _ => Complete(Download()), options);

        var result = await CallAsync(client, [], tool: "export");

        Assert.Null(result.Meta?[McpFiles.ExtensionId]);
        var context = Assert.Single(_offered);
        Assert.Same(files, context.FilesClient);
        Assert.Equal("export", context.ToolName);
        using var destination = new MemoryStream();
        await Assert.Single(context.Downloads).DownloadAsync(destination, TestContext.Current.CancellationToken);
        Assert.Equal("https://server.example/mcp/downloads/report", Assert.Single(_storage.Requests).Uri.ToString());
    }

    [Fact]
    public async Task Downloads_AsTheOnlyMeta_RemoveTheMeta()
    {
        using var files = NewFilesClient();
        await using var client = await ConnectAsync(files, _ =>
        {
            var result = Complete(Download());
            result["_meta"]!.AsObject().Remove("other");
            return result;
        });

        var result = await CallAsync(client, []);

        Assert.Null(result.Meta);
    }

    [Fact]
    public async Task AllowedOrigins_MatchWithAnExplicitDefaultPort()
    {
        using var files = NewFilesClient(options => options.AllowedOrigins.Add("https://10.0.0.1:443"));
        var download = Assert.Single(await OfferAsync(files, Url(Download(), "https://10.0.0.1/f")));

        using var destination = new MemoryStream();
        await download.DownloadAsync(destination, TestContext.Current.CancellationToken);

        Assert.Single(_storage.Requests);
    }

    [Fact]
    public async Task AllowedOrigins_RestrictOmitUrlTargets_ToTheListedOrigins()
    {
        // 8.8.8.8 is globally reachable, but once the operator lists origins, only those are used.
        using var files = NewFilesClient(options => options.AllowedOrigins.Add("https://10.0.0.1"));
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request => UploadRequest(file.Id, "s1", t => Url(t, "https://8.8.8.8/u")));

        var error = await Assert.ThrowsAsync<McpFileTransferException>(() => CallAsync(client, new JsonObject { ["file"] = Node(file) }));

        Assert.Contains("origin is not allowed", error.Message);
        Assert.Empty(_storage.Requests);
        Assert.Single(_rounds);
    }

    [Theory]
    [InlineData("/a\n", null, null)]
    [InlineData("/a", "X-Name\n", "v")]
    [InlineData("/a", "X-Name", " v")]
    [InlineData("/a", "X-Name", "v\t")]
    [InlineData("/a", "X-Name", "v\u0001")]
    [InlineData("/a", "X-Name", "vĀ")]
    [InlineData("/a", "X-Name", "café")] // obs-text, which HTTP clients cannot send
    [InlineData("/a", "Content-Type", "text/plain")]
    [InlineData("/a", "X-HTTP-Method-Override", "PUT")] // a routing header, on a path target
    public async Task Downloads_WithInvalidTargets_AreNotOffered(string path, string? header, string? value)
    {
        using var files = NewFilesClient();
        var target = Download(d =>
        {
            d["path"] = path;
            if (header is not null)
            {
                d["headers"] = new JsonObject { [header] = value };
            }
        });

        Assert.Empty(await OfferAsync(files, target));
        Assert.Empty(_storage.Requests);
    }

    [Fact]
    public async Task Downloads_WithTargetMeta_AreOffered()
    {
        using var files = NewFilesClient();

        Assert.Single(await OfferAsync(files, Download(d => d["_meta"] = 1)));
    }

    [Fact]
    public async Task Downloads_BeyondMaxDownloadsPerResult_AreNotOffered()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new McpFilesClientOptions { MaxDownloadsPerResult = 0 });
        using var files = NewFilesClient(options => options.MaxDownloadsPerResult = 2);

        var offered = await OfferAsync(files,
            Download(d => d["name"] = "1"),
            Download(d => d.Remove("credentials")),
            Download(d => d["name"] = "2"),
            Download(d => d["name"] = "3"));

        Assert.Equal(["1", "2"], offered.Select(d => d.Name));
        Assert.Equal(2, Assert.Single(_offered).OmittedCount);
    }

    [Fact]
    public async Task DownloadAsync_AcceptsValidHeaderValues()
    {
        using var files = NewFilesClient();
        var download = Assert.Single(await OfferAsync(files, Download(d =>
        {
            d.Remove("digest");
            d["headers"] = new JsonObject { ["X-Name"] = "a b\tc", ["X-Empty"] = "" };
        })));

        using var destination = new MemoryStream();
        await download.DownloadAsync(destination, TestContext.Current.CancellationToken);

        Assert.Equal(3, destination.Length);
        Assert.Equal("a b\tc", Assert.Single(_storage.Requests).Headers["X-Name"]);
    }

    [Theory]
    [InlineData("10.0.0.1")]
    [InlineData("192.0.0.1")]
    [InlineData("192.88.99.1")]
    [InlineData("198.18.0.1")]
    [InlineData("[::1]")]
    [InlineData("[::808:808]")]
    [InlineData("[::ffff:10.0.0.1]")]
    [InlineData("[100::1]")]
    [InlineData("[2001::1]")]
    [InlineData("[2001:2::1]")]
    [InlineData("[2001:db8::1]")]
    [InlineData("[2002:a00:1::1]")]
    [InlineData("[3fff::1]")]
    [InlineData("[5f00::1]")]
    [InlineData("[64:ff9b::a00:1]")]
    [InlineData("[64:ff9b:1::1]")]
    [InlineData("[fc00::1]")]
    [InlineData("[fe80::1]")]
    [InlineData("[ff02::1]")]
    [InlineData("[1::1]")] // outside 2000::/3: unallocated
    [InlineData("[4000::1]")]
    public async Task DownloadAsync_RejectsAddressesThatAreNotGloballyReachable(string host)
    {
        using var files = NewFilesClient();
        var download = Assert.Single(await OfferAsync(files, Url(Download(), $"https://{host}/f")));

        var error = await Assert.ThrowsAsync<McpFileTransferException>(() => download.DownloadAsync(new MemoryStream(), TestContext.Current.CancellationToken));

        Assert.Contains("globally reachable", error.Message);
        Assert.Empty(_storage.Requests);
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("192.0.0.9")]
    [InlineData("192.31.196.1")]
    [InlineData("[2606:4700::1111]")]
    [InlineData("[2001:4:112::1]")]
    [InlineData("[2001:20::1]")]
    [InlineData("[2002:808:808::1]")]
    [InlineData("[64:ff9b::808:808]")]
    public async Task DownloadAsync_AcceptsGloballyReachableAddresses(string host)
    {
        using var files = NewFilesClient();
        var download = Assert.Single(await OfferAsync(files, Url(Download(d => d.Remove("digest")), $"https://{host}/f")));

        using var destination = new MemoryStream();
        await download.DownloadAsync(destination, TestContext.Current.CancellationToken);

        Assert.Single(_storage.Requests);
    }

    [Theory]
    [InlineData(-60, null, true)]
    [InlineData(-10, null, false)] // within the default clock skew of 30 seconds
    [InlineData(-10, 0, true)]
    public async Task DownloadAsync_RejectsAnExpiredTarget(int expiredSecondsAgo, int? clockSkewSeconds, bool expired)
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2030-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        using var files = NewFilesClient(options =>
        {
            options.TimeProvider = time;
            if (clockSkewSeconds is { } skew)
            {
                options.ClockSkew = TimeSpan.FromSeconds(skew);
            }
        });
        var expiresAt = time.GetUtcNow().AddSeconds(expiredSecondsAgo).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var download = Assert.Single(await OfferAsync(files, Download(d => { d["expiresAt"] = expiresAt; d.Remove("digest"); })));

        if (expired)
        {
            var error = await Assert.ThrowsAsync<McpFileTransferException>(() => download.DownloadAsync(new MemoryStream(), TestContext.Current.CancellationToken));
            Assert.Contains("expired", error.Message);
            Assert.Empty(_storage.Requests);
        }
        else
        {
            await download.DownloadAsync(new MemoryStream(), TestContext.Current.CancellationToken);
            Assert.Single(_storage.Requests);
        }
    }

    [Fact]
    public async Task ExpiresAt_AtTheEndOfTime_NeverExpires()
    {
        // What a .NET server sends for DateTimeOffset.MaxValue: adding the clock skew to it would overflow.
        const string EndOfTime = "9999-12-31T23:59:59Z";
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request => State(request) is null
            ? UploadRequest(file.Id, "s1", t => t["expiresAt"] = EndOfTime)
            : Complete(Download(d => d["expiresAt"] = EndOfTime)));

        await CallAsync(client, new JsonObject { ["file"] = Node(file) });
        await Assert.Single(Assert.Single(_offered).Downloads).DownloadAsync(new MemoryStream(), TestContext.Current.CancellationToken);

        Assert.Equal(2, _storage.Requests.Count);
    }

    [Fact]
    public async Task DownloadAsync_FailsWhenTheClientFollowedARedirect()
    {
        _storage.RedirectTo = new Uri("https://elsewhere.example/f");
        using var files = NewFilesClient();
        var download = Assert.Single(await OfferAsync(files, Download()));

        var error = await Assert.ThrowsAsync<McpFileTransferException>(() => download.DownloadAsync(new MemoryStream(), TestContext.Current.CancellationToken));

        Assert.Contains("redirected", error.Message);
    }

    [Fact]
    public async Task DownloadAsync_EnforcesMaxDownloadBytes()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new McpFilesClientOptions { MaxDownloadBytes = -1 });
        using var files = NewFilesClient(options => options.MaxDownloadBytes = 2);
        var download = Assert.Single(await OfferAsync(files, Download()));

        var error = await Assert.ThrowsAsync<McpFileTransferException>(() => download.DownloadAsync(new MemoryStream(), TestContext.Current.CancellationToken));

        Assert.Contains("more than the allowed 2", error.Message);
        Assert.Empty(_storage.Requests);
    }

    [Theory]
    [InlineData(4, "has 3 bytes but declares 4")]
    [InlineData(2, "exceeds its declared size of 2")]
    public async Task DownloadAsync_ChecksTheSize(int declared, string reason)
    {
        using var files = NewFilesClient();
        var download = Assert.Single(await OfferAsync(files, Download(d => { d["size"] = declared; d.Remove("digest"); })));
        using var destination = new MemoryStream();

        var error = await Assert.ThrowsAsync<McpFileTransferException>(() => download.DownloadAsync(destination, TestContext.Current.CancellationToken));

        Assert.Contains(reason, error.Message);
    }

    [Fact]
    public async Task DownloadAsync_ChecksTheDigest()
    {
        using var files = NewFilesClient();
        var download = Assert.Single(await OfferAsync(files, Download(d => d["digest"]!["value"] = McpFiles.Base64Url(new byte[32]))));

        var error = await Assert.ThrowsAsync<McpFileTransferException>(() => download.DownloadAsync(new MemoryStream(), TestContext.Current.CancellationToken));

        Assert.Contains("digest", error.Message);
    }

    [Fact]
    public async Task DownloadAsync_FailsAfterTransferTimeout()
    {
        _storage.Delay = TimeSpan.FromSeconds(30);
        using var files = NewFilesClient(options => options.TransferTimeout = TimeSpan.FromMilliseconds(100));
        var download = Assert.Single(await OfferAsync(files, Download()));

        var error = await Assert.ThrowsAsync<McpFileTransferException>(() => download.DownloadAsync(new MemoryStream(), TestContext.Current.CancellationToken));

        Assert.Contains("timed out", error.Message);
    }

    [Fact]
    public async Task DownloadAsync_CanceledByTheCaller_ThrowsOperationCanceled_NotATransferFailure()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        _storage.Delay = TimeSpan.FromSeconds(30);
        _storage.BeforeAnswer = () =>
        {
            cts.Cancel();
            return Task.CompletedTask;
        };
        using var files = NewFilesClient();
        var download = Assert.Single(await OfferAsync(files, Download()));
        using var destination = new MemoryStream();

        var error = await Record.ExceptionAsync(() => download.DownloadAsync(destination, cts.Token));

        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Equal(0, destination.Length);
    }

    [Fact]
    public async Task Upload_CanceledByTheCaller_ThrowsOperationCanceled_AndSendsNoRetry()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        _storage.Delay = TimeSpan.FromSeconds(30);
        _storage.BeforeAnswer = () =>
        {
            cts.Cancel();
            return Task.CompletedTask;
        };
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request => State(request) is null ? UploadRequest(file.Id, "s1") : Complete());

        var error = await Record.ExceptionAsync(() => client.CallToolAsync(new CallToolRequestParams
        {
            Name = "noop",
            Arguments = new Dictionary<string, JsonElement> { ["file"] = JsonDocument.Parse(Node(file)!.ToJsonString()).RootElement.Clone() },
        }, cancellationToken: cts.Token).AsTask());

        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Single(_storage.Requests); // the transfer started
        Assert.Single(_rounds); // but no retry told the server it arrived
    }

    [Fact]
    public void GetSettings_IgnoresAnUnknownRevision()
    {
        var extensions = new Dictionary<string, object> { [McpFiles.ExtensionId] = new JsonObject { ["upload"] = new JsonObject(), ["revision"] = "2" } };
        Assert.Null(McpFiles.GetSettings(extensions));

        extensions[McpFiles.ExtensionId] = new JsonObject { ["upload"] = new JsonObject() };
        Assert.NotNull(McpFiles.GetSettings(extensions));
    }

    [Fact]
    public void GetSettings_IgnoresNonObjectValues()
    {
        object[] values = [true, "x", JsonDocument.Parse("null").RootElement, JsonDocument.Parse("true").RootElement, JsonValue.Create(true)];
        Assert.All(values, value => Assert.Null(McpFiles.GetSettings(new Dictionary<string, object> { [McpFiles.ExtensionId] = value })));
    }

    [Theory]
    [InlineData("dir/sub\\re\"po\r\nrt.bin", "re%22po%0D%0Art.bin", "application/pdf", "application/pdf")]
    [InlineData("dir/", "file", "not a media type", "application/octet-stream")]
    [InlineData(".", "file", "text/plain", "text/plain")]
    [InlineData("a\\..", "file", "text/plain", "text/plain")]
    [InlineData(null, "file", "text/plain", "text/plain")]
    [InlineData("a.txt", "a.txt", "text/plain;charset=utf-8", "text/plain; charset=utf-8")]
    [InlineData("a.txt", "a.txt", "text/", "application/octet-stream")]
    public async Task FormUpload_SendsFieldsThenTheFile(string? name, string fileName, string mimeType, string partType)
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(5000), name, mimeType);
        await using var client = await ConnectAsync(files, request => State(request) is null
            ? UploadRequest(file.Id, "s1", t =>
            {
                t["method"] = "POST";
                t["form"] = new JsonObject
                {
                    ["fields"] = new JsonArray(new JsonObject { ["name"] = "key", ["value"] = "k1" }, new JsonObject { ["name"] = "policy", ["value"] = "p1" }),
                    ["fileField"] = "upload",
                };
            })
            : Complete());

        await CallAsync(client, new JsonObject { ["file"] = Node(file) });

        var request = Assert.Single(_storage.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.StartsWith("multipart/form-data; boundary=", request.Headers["Content-Type"]);
        Assert.Equal(request.Body!.Length.ToString(), request.Headers["Content-Length"]);
        var text = System.Text.Encoding.UTF8.GetString(request.Body);
        var key = text.IndexOf("name=\"key\"\r\n\r\nk1\r\n", StringComparison.Ordinal);
        var policy = text.IndexOf("name=\"policy\"\r\n\r\np1\r\n", StringComparison.Ordinal);
        var upload = text.IndexOf($"name=\"upload\"; filename=\"{fileName}\"\r\nContent-Type: {partType}\r\n\r\n", StringComparison.Ordinal);
        Assert.True(key >= 0 && policy > key && upload > policy, text.Substring(0, Math.Min(text.Length, 600)));
        Assert.DoesNotContain("filename*", text);
    }

    [Theory]
    [InlineData("include", true, true)]
    [InlineData("omit", true, false)]
    [InlineData("include", false, false)] // without a callback, sent without authorization
    public async Task Credentials_AttachAuthorizationOnlyForInclude(string credentials, bool withCallback, bool attached)
    {
        using var files = NewFilesClient(options =>
        {
            if (withCallback)
            {
                options.GetAuthorizationAsync = _ => new ValueTask<string?>("Bearer token");
            }
        });
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request => State(request) is null ? UploadRequest(file.Id, "s1", t => t["credentials"] = credentials) : Complete());

        await CallAsync(client, new JsonObject { ["file"] = Node(file) });

        var request = Assert.Single(_storage.Requests);
        Assert.Equal(attached, request.Headers.TryGetValue("Authorization", out var authorization));
        Assert.Equal(attached ? "Bearer token" : null, authorization);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(0, true)]
    public async Task UploadTarget_ExpiresAt_AllowsForClockSkew(int? clockSkewSeconds, bool expired)
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2030-01-01T00:00:10Z", System.Globalization.CultureInfo.InvariantCulture));
        using var files = NewFilesClient(options =>
        {
            options.TimeProvider = time;
            if (clockSkewSeconds is { } skew)
            {
                options.ClockSkew = TimeSpan.FromSeconds(skew);
            }
        });
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request => State(request) is null
            ? UploadRequest(file.Id, "s1", t => t["expiresAt"] = "2030-01-01T00:00:00Z")
            : Complete());

        if (expired)
        {
            await Assert.ThrowsAsync<McpFileTransferException>(() => CallAsync(client, new JsonObject { ["file"] = Node(file) }));
            Assert.Empty(_storage.Requests);
        }
        else
        {
            await CallAsync(client, new JsonObject { ["file"] = Node(file) });
            Assert.Single(_storage.Requests);
        }
    }

    [Theory]
    [InlineData("2029-12-31T23:59:00Z", true)]
    [InlineData("2030-01-01T00:01:00Z", false)]
    public async Task ExpiresAt_WithAnOffsetBeyondFourteenHours_IsHonored(string now, bool inTime)
    {
        // RFC 3339 allows offsets up to ±23:59; 2030-01-01T23:00:00+23:00 is 2030-01-01T00:00:00Z.
        var time = new FakeTimeProvider(DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture));
        using var files = NewFilesClient(options => options.TimeProvider = time);
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request => State(request) is null
            ? UploadRequest(file.Id, "s1", t => t["expiresAt"] = "2030-01-01T23:00:00+23:00")
            : Complete());

        if (inTime)
        {
            await CallAsync(client, new JsonObject { ["file"] = Node(file) });
            Assert.Single(_storage.Requests);
        }
        else
        {
            var error = await Assert.ThrowsAsync<McpFileTransferException>(() => CallAsync(client, new JsonObject { ["file"] = Node(file) }));
            Assert.Contains("expired before the transfer started", error.Message);
            Assert.Empty(_storage.Requests);
        }
    }

    [Fact]
    public async Task PathTarget_DoesNotInheritUserInfoOrFragment_OfTheServerAddress()
    {
        using var files = NewFilesClient(options => options.ServerAddress = new Uri("https://user:secret@server.example/mcp?x=1#frag"));
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request => State(request) is null ? UploadRequest(file.Id, "s1") : Complete());

        await CallAsync(client, new JsonObject { ["file"] = Node(file) });

        var uri = Assert.Single(_storage.Requests).Uri;
        Assert.Equal("https://server.example/mcp/up/load?x=1", uri.AbsoluteUri);
    }

    [Theory]
    [InlineData("http://server.example/mcp", null, false)]
    [InlineData("http://127.0.0.1:5000/mcp", null, true)]
    [InlineData("http://server.example/mcp", "http://server.example", true)]
    public async Task PathTarget_OverHttp_NeedsALoopbackOrAllowlistedServerAddress(string serverAddress, string? allowedOrigin, bool accepted)
    {
        using var files = NewFilesClient(options =>
        {
            options.ServerAddress = new Uri(serverAddress);
            if (allowedOrigin is not null)
            {
                options.AllowedOrigins.Add(allowedOrigin);
            }
        });
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request => State(request) is null ? UploadRequest(file.Id, "s1") : Complete());

        if (accepted)
        {
            await CallAsync(client, new JsonObject { ["file"] = Node(file) });
            Assert.Equal(new Uri(new Uri(serverAddress), "/mcp/up/load"), Assert.Single(_storage.Requests).Uri);
        }
        else
        {
            var error = await Assert.ThrowsAsync<McpFileTransferException>(() => CallAsync(client, new JsonObject { ["file"] = Node(file) }));
            Assert.Contains("over http on a non-loopback server address", error.Message);
            Assert.Empty(_storage.Requests);
        }
    }

    [Fact]
    public async Task FilesAboveTheClientInlineLimit_GoOutOfBand()
    {
        // The server accepts 100 bytes inline; this client sends at most 10.
        using var files = NewFilesClient(options => options.MaxInlineBytes = 10);
        var small = files.AddFile(Bytes(8), "small.bin", "application/octet-stream");
        var large = files.AddFile(Bytes(50), "large.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request => State(request) is null ? UploadRequest(large.Id, "s1") : Complete());

        await CallAsync(client, new JsonObject { ["small"] = Node(small), ["large"] = Node(large) });

        Assert.True(_rounds[0]["arguments"]!["small"]!.AsObject().ContainsKey("data"));
        Assert.False(_rounds[0]["arguments"]!["large"]!.AsObject().ContainsKey("data"));
        Assert.Equal(50, Assert.Single(_storage.Requests).Body!.Length);
    }

    [Fact]
    public void Register_TwiceWithTheSameOptions_AddsOneFilter()
    {
        using var files = NewFilesClient();
        var options = new McpClientOptions();

        files.Register(options);
        files.Register(options);

        Assert.Single(options.RequestFilters);
    }

    [Fact]
    public void Register_OnOtherOptions_Throws()
    {
        using var files = NewFilesClient();
        files.Register(new McpClientOptions());

        var error = Assert.Throws<InvalidOperationException>(() => files.Register(new McpClientOptions()));

        Assert.Contains("one McpFilesClient for each McpClient", error.Message);
    }

    [Fact]
    public void Register_OnOptionsOfAnotherFilesClient_Throws()
    {
        using var first = NewFilesClient();
        using var second = NewFilesClient();
        var options = new McpClientOptions();
        first.Register(options);

        var error = Assert.Throws<InvalidOperationException>(() => second.Register(options));

        Assert.Contains("already registered on these options", error.Message);
        Assert.Single(options.RequestFilters);
        second.Register(new McpClientOptions()); // the refused registration left it unregistered
    }

    [Fact]
    public async Task OptionsReusedForAnotherClient_SendNoFileOrCredential()
    {
        using var files = NewFilesClient(options => options.GetAuthorizationAsync = _ => new ValueTask<string?>("Bearer token"));
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        var options = new McpClientOptions();
        await using (var first = await ConnectAsync(files, request => State(request) is null
            ? UploadRequest(file.Id, "s1", t => t["credentials"] = "include")
            : Complete(), options))
        {
            await CallAsync(first, new JsonObject { ["file"] = Node(file) });
        }

        Assert.Single(_storage.Requests);
        var rounds = _rounds.Count;
        await using var second = await CreateMcpClientForServer(options);

        var call = await Assert.ThrowsAsync<InvalidOperationException>(() => CallAsync(second, new JsonObject { ["file"] = Node(file) }));
        var list = await Assert.ThrowsAsync<InvalidOperationException>(() => second.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken).AsTask());

        Assert.Contains("already serves another McpClient", call.Message);
        Assert.Contains("already serves another McpClient", list.Message);
        Assert.Equal(rounds, _rounds.Count);
        Assert.Single(_storage.Requests);
    }

    [Fact]
    public async Task ClientThatNeverListedOrCalledTools_DoesNotBindTheFilesClient()
    {
        // For example, a connection that failed after its handshake: the same options can be used to connect again.
        using var files = NewFilesClient();
        var options = new McpClientOptions();
        await using (await ConnectAsync(files, _ => Complete(), options))
        {
        }

        await using var client = await CreateMcpClientForServer(options);

        Assert.NotEqual(true, (await CallAsync(client, [])).IsError);
    }

    [Theory]
    [InlineData("PUT", 3)]
    [InlineData("POST", 1)]
    public async Task ServerErrors_RetryOnlyPut(string method, int expectedAttempts)
    {
        _storage.Status = HttpStatusCode.ServiceUnavailable;
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request => UploadRequest(file.Id, "s1", t => t["method"] = method));

        var error = await Assert.ThrowsAsync<McpFileTransferException>(() => CallAsync(client, new JsonObject { ["file"] = Node(file) }));

        Assert.Contains("503", error.Message);
        Assert.Equal(expectedAttempts, _storage.Requests.Count);
        Assert.Single(_rounds);
    }

    [Fact]
    public async Task MaxPutAttempts_LimitsRetries()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new McpFilesClientOptions { MaxPutAttempts = 0 });
        _storage.Status = HttpStatusCode.ServiceUnavailable;
        using var files = NewFilesClient(options => options.MaxPutAttempts = 2);
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request => UploadRequest(file.Id, "s1"));

        await Assert.ThrowsAsync<McpFileTransferException>(() => CallAsync(client, new JsonObject { ["file"] = Node(file) }));

        Assert.Equal(2, _storage.Requests.Count);
    }

    [Fact]
    public async Task Put_IsNotRetried_AfterTheTargetExpiredDuringTheBackoff()
    {
        // The first attempt answers 503 and, meanwhile, the clock passes expiresAt: the retry must not start.
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2030-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        _storage.Status = HttpStatusCode.ServiceUnavailable;
        _storage.BeforeAnswer = () =>
        {
            time.Advance(TimeSpan.FromMinutes(2));
            return Task.CompletedTask;
        };
        using var files = NewFilesClient(options => options.TimeProvider = time);
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request => UploadRequest(file.Id, "s1", t => t["expiresAt"] = "2030-01-01T00:01:00Z"));

        var error = await Assert.ThrowsAsync<McpFileTransferException>(() => CallAsync(client, new JsonObject { ["file"] = Node(file) }));

        Assert.Contains("expired before it could be tried again", error.Message);
        Assert.Single(_storage.Requests);
    }

    [Theory]
    [InlineData("noState", "requestState")]
    [InlineData("numberState", "requestState")]
    [InlineData("emptyInputRequests", "inputRequests")]
    [InlineData("missingFileId", "fileId missing")]
    [InlineData("otherFileId", "not pending")]
    [InlineData("duplicateFileId", "appears twice")]
    [InlineData("noTargets", "every file")]
    [InlineData("expiresAtWithoutOffset", "expiresAt invalid")]
    [InlineData("duplicateMember", "more than once")]
    [InlineData("duplicateHeader", "more than once")]
    [InlineData("duplicateUploads", "more than once")]
    [InlineData("duplicateMeta", "more than once")]
    public async Task InvalidUploadRequests_FailTheCall(string variant, string reason)
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request =>
        {
            var result = UploadRequest(file.Id, "s1");
            var uploads = Uploads(result);
            switch (variant)
            {
                case "noState": result.Remove("requestState"); break;
                case "numberState": result["requestState"] = 5; break;
                case "emptyInputRequests": result["inputRequests"] = new JsonObject(); break;
                case "missingFileId": uploads["uploads"]![0]!.AsObject().Remove("fileId"); break;
                case "otherFileId": uploads["uploads"]![0]!["fileId"] = "other"; break;
                case "duplicateFileId": uploads["uploads"]!.AsArray().Add(uploads["uploads"]![0]!.DeepClone()); break;
                case "noTargets": uploads["uploads"] = new JsonArray(); break;
                case "duplicateMember": uploads["uploads"]![0] = JsonNode.Parse($$"""{"fileId":"{{file.Id}}","path":"/a","path":"/b","credentials":"omit"}"""); break;
                case "duplicateUploads": result["_meta"]![McpFiles.ExtensionId] = JsonNode.Parse("""{"uploads":[],"uploads":[]}"""); break;
                case "duplicateMeta": result["_meta"] = JsonNode.Parse("""{"a":1,"a":2}"""); break;
                case "duplicateHeader": uploads["uploads"]![0]!["headers"] = JsonNode.Parse("""{"X-A":"1","X-A":"2"}"""); break;
                case "expiresAtWithoutOffset": uploads["uploads"]![0]!["expiresAt"] = "2099-01-01T00:00:00"; break;
            }

            return result;
        });

        var error = await Assert.ThrowsAsync<McpFileTransferException>(() => CallAsync(client, new JsonObject { ["file"] = Node(file) }));

        Assert.Contains(reason, error.Message);
        Assert.Empty(_storage.Requests);
        Assert.Single(_rounds);
    }

    [Fact]
    public async Task UploadRequest_WithNullInputRequests_IsAnswered()
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request =>
        {
            if (State(request) is not null)
            {
                return Complete();
            }

            var result = UploadRequest(file.Id, "s1");
            result["inputRequests"] = null;
            return result;
        });

        await CallAsync(client, new JsonObject { ["file"] = Node(file) });

        Assert.Single(_storage.Requests);
        Assert.Equal(2, _rounds.Count);
    }

    [Theory]
    [InlineData("application/x-custom;a=b", "application/x-custom;a=b")]
    [InlineData(null, null)]
    public async Task Put_SendsContentTypeExactlyAsListed(string? listed, string? sent)
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(5000), "a.bin", "application/pdf");
        await using var client = await ConnectAsync(files, request => State(request) is null
            ? UploadRequest(file.Id, "s1", t =>
            {
                if (listed is not null)
                {
                    t["headers"] = new JsonObject { ["Content-Type"] = listed };
                }
            })
            : Complete());

        await CallAsync(client, new JsonObject { ["file"] = Node(file) });

        var request = Assert.Single(_storage.Requests);
#if !NET
        // .NET Framework parses Content-Type when the headers are read, and writes each parameter back after "; ".
        sent = sent?.Replace(";", "; ");
#endif
        Assert.Equal(sent, request.Headers.GetValueOrDefault("Content-Type"));
        Assert.Equal("5000", request.Headers["Content-Length"]);
    }

    [Fact]
    public async Task NullHeaders_AreNotSent()
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request => State(request) is null
            ? UploadRequest(file.Id, "s1", t => t["headers"] = new JsonObject { ["X-Absent"] = null, ["X-Present"] = "v" })
            : Complete());

        await CallAsync(client, new JsonObject { ["file"] = Node(file) });

        var request = Assert.Single(_storage.Requests);
        Assert.False(request.Headers.ContainsKey("X-Absent"));
        Assert.Equal("v", request.Headers["X-Present"]);
    }

    [Fact]
    public async Task UploadTarget_Meta_IsIgnored()
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request => State(request) is null ? UploadRequest(file.Id, "s1", t => t["_meta"] = "not an object") : Complete());

        await CallAsync(client, new JsonObject { ["file"] = Node(file) });

        Assert.Single(_storage.Requests);
    }

    [Fact]
    public async Task HeaderNamesDifferingOnlyInCase_AreRejected()
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request =>
            UploadRequest(file.Id, "s1", t => t["headers"] = new JsonObject { ["X-Name"] = "1", ["x-name"] = "2" }));

        var error = await Assert.ThrowsAsync<McpFileTransferException>(() => CallAsync(client, new JsonObject { ["file"] = Node(file) }));

        Assert.Contains("more than once", error.Message);
        Assert.Empty(_storage.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("3")]
    [InlineData("-1")]
    [InlineData("1.5")]
    public async Task ObjectWithoutTheFileInputShape_IsNotCounted(string? size)
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(50), "a.bin", "application/octet-stream");
        var notAFile = new JsonObject { ["id"] = "own", ["mimeType"] = "text/plain", ["data"] = Convert.ToBase64String(Bytes(120)) };
        if (size is not null)
        {
            notAFile["size"] = JsonNode.Parse(size == "3" ? "\"3\"" : size);
        }

        await using var client = await ConnectAsync(files, _ => Complete());

        // Counted, its 120 bytes of data would exceed the inline limit of 100.
        await CallAsync(client, new JsonObject { ["own"] = notAFile, ["file"] = Node(file) });

        Assert.NotNull(_rounds[0]["arguments"]!["file"]!["data"]);
        Assert.Equal(notAFile.ToJsonString(), _rounds[0]["arguments"]!["own"]!.ToJsonString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NullDataOfTheCaller_IsRemoved(bool withAddedFile)
    {
        using var files = NewFilesClient();
        var own = new JsonObject { ["id"] = "own", ["mimeType"] = "text/plain", ["size"] = 3, ["data"] = null };
        var arguments = new JsonObject { ["own"] = own };
        if (withAddedFile)
        {
            arguments["file"] = Node(files.AddFile(Bytes(50), "a.bin", "application/octet-stream"));
        }

        await using var client = await ConnectAsync(files, _ => Complete());

        await CallAsync(client, arguments);

        var sent = _rounds[0]["arguments"]!["own"]!.AsObject();
        Assert.False(sent.ContainsKey("data"));
        Assert.Equal("own", sent["id"]!.GetValue<string>());
        Assert.True(own.ContainsKey("data")); // the caller's arguments are not changed
    }

    [Fact]
    public async Task ObjectsShapedLikeAFileWithoutData_PassThrough_WhenTheServerAsksForNoUpload()
    {
        // The client cannot tell a caller-built file from metadata of the same shape, so it leaves both alone.
        using var files = NewFilesClient();
        await using var client = await ConnectAsync(files, _ => Complete());

        await CallAsync(client, new JsonObject { ["attachment"] = new JsonObject { ["id"] = "a1", ["mimeType"] = "application/pdf", ["size"] = 1234 } });

        Assert.Equal(1234, _rounds[0]["arguments"]!["attachment"]!["size"]!.GetValue<int>());
    }

    [Fact]
    public async Task Dispose_MakesNewWorkThrow()
    {
        var files = NewFilesClient();
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request => request.Params!["arguments"]?["file"] is null ? Complete(Download()) : UploadRequest(file.Id, "s1"));
        await CallAsync(client, []);
        var download = Assert.Single(Assert.Single(_offered).Downloads);
        files.Dispose();

        Assert.Throws<ObjectDisposedException>(() => files.AddFile(Bytes(1), "b.bin", "application/octet-stream"));
        Assert.Throws<ObjectDisposedException>(() => files.AddFile(Path.Combine(_staging, "missing.bin")));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => files.AddFileAsync(Path.Combine(_staging, "missing.bin"), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Throws<ObjectDisposedException>(() => files.Register(new McpClientOptions()));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => download.DownloadAsync(new MemoryStream(), TestContext.Current.CancellationToken));

        // The file was removed, so the call sends it as is; the server's upload request is then refused.
        await Assert.ThrowsAsync<ObjectDisposedException>(() => CallAsync(client, new JsonObject { ["file"] = Node(file) }));
        Assert.Equal(2, _rounds.Count);
        Assert.Null(_rounds[1]["arguments"]!["file"]!["data"]);
        Assert.Empty(_storage.Requests);
    }

    [Fact]
    public async Task RemoveFile_StopsLaterCallsFromSendingTheFile()
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(50), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, _ => Complete());

        // Any FileInput with the id removes it, once.
        Assert.True(files.RemoveFile(new FileInput { Id = file.Id, MimeType = "text/plain", Size = 0 }));
        Assert.False(files.RemoveFile(file));

        // To this client it is now just metadata without bytes.
        await CallAsync(client, new JsonObject { ["file"] = Node(file) });

        Assert.Null(_rounds[0]["arguments"]!["file"]!["data"]);
        Assert.Empty(_storage.Requests);
    }

    [Theory]
    [InlineData("""{"path":"/up/load","credentials":"omit"}""", false)]
    [InlineData("""{"path":"/up/load","credentials":"include"}""", false)]
    [InlineData("""{"url":"https://8.8.8.8/u","credentials":"include"}""", false)]
    [InlineData("""{"url":"https://8.8.8.8/u","credentials":"omit"}""", true)]
    public async Task StdioServer_AcceptsOnlyUrlTargetsWithoutCredentials(string target, bool accepted)
    {
        var authorizations = 0;
        using var files = NewFilesClient(options =>
        {
            options.ServerAddress = null;
            options.GetAuthorizationAsync = _ =>
            {
                Interlocked.Increment(ref authorizations);
                return new ValueTask<string?>("Bearer token");
            };
        });
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request => State(request) is null ? UploadRequest(file.Id, "s1", t => Replace(t, target)) : Complete());

        if (accepted)
        {
            await CallAsync(client, new JsonObject { ["file"] = Node(file) });
            Assert.Equal("https://8.8.8.8/u", Assert.Single(_storage.Requests).Uri.ToString());
        }
        else
        {
            var error = await Assert.ThrowsAsync<McpFileTransferException>(() => CallAsync(client, new JsonObject { ["file"] = Node(file) }));
            Assert.Contains("no MCP address", error.Message);
            Assert.Empty(_storage.Requests);
        }

        Assert.Equal(0, authorizations);
    }

    [Theory]
    [InlineData(null, "https://8.8.8.8/u", true)] // the server address is the canonical URI
    [InlineData(null, "https://8.8.4.4/u", false)]
    [InlineData("https://8.8.4.4/mcp", "https://8.8.4.4/u", true)]
    [InlineData("https://8.8.4.4/mcp", "https://8.8.8.8/u", false)] // the server address no longer counts
    public async Task IncludeUrlTargets_MustBeOnTheServersCanonicalOrigin(string? canonicalUri, string url, bool accepted)
    {
        // IP literals: a name would be resolved, since a caller-supplied handler cannot check its connections.
        using var files = NewFilesClient(options =>
        {
            options.ServerAddress = new Uri("https://8.8.8.8/mcp");
            options.CanonicalUri = canonicalUri is null ? null : new Uri(canonicalUri);
            options.GetAuthorizationAsync = _ => new ValueTask<string?>("Bearer token");
        });
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request => State(request) is null
            ? UploadRequest(file.Id, "s1", t => Replace(t, $$"""{"url":"{{url}}","credentials":"include"}"""))
            : Complete());

        if (accepted)
        {
            await CallAsync(client, new JsonObject { ["file"] = Node(file) });
            Assert.Equal("Bearer token", Assert.Single(_storage.Requests).Headers["Authorization"]);
        }
        else
        {
            var error = await Assert.ThrowsAsync<McpFileTransferException>(() => CallAsync(client, new JsonObject { ["file"] = Node(file) }));
            Assert.Contains("another origin", error.Message);
            Assert.Empty(_storage.Requests);
        }
    }

    [Fact]
    public void CanonicalUri_RequiresAServerAddress()
    {
        Assert.Throws<ArgumentException>(() => new McpFilesClient(new McpFilesClientOptions { CanonicalUri = new Uri("https://server.example/mcp") }));
        Assert.Throws<ArgumentException>(() => new McpFilesClient(new McpFilesClientOptions { ServerAddress = new Uri("file:///tmp/x") }));
    }

    [Fact]
    public async Task FileAddedForAnotherServer_IsNeverSentThroughThisClient()
    {
        using var files = NewFilesClient();
        using var otherServer = NewFilesClient();
        var foreign = otherServer.AddFile(Bytes(50), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, _ => Complete());

        // To this client it is just metadata without bytes: nothing of the other client's file is sent.
        await CallAsync(client, new JsonObject { ["file"] = Node(foreign) });

        Assert.Null(_rounds[0]["arguments"]!["file"]!["data"]);
        Assert.Empty(_storage.Requests);
    }

    [Fact]
    public async Task FilesAreFilledOnlyAtFilePositions_OfTheCalledTool()
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(50), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, _ => Complete());

        await CallAsync(client, new JsonObject { ["file"] = Node(file) }, tool: "take_file");
        Assert.NotNull(_rounds[0]["arguments"]!["file"]!["data"]);

        var wrongArgument = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CallAsync(client, new JsonObject { ["file"] = Node(file), ["note"] = Node(file) }, tool: "take_file"));
        var wrongTool = await Assert.ThrowsAsync<InvalidOperationException>(() => CallAsync(client, new JsonObject { ["file"] = Node(file) }, tool: "plain"));
        var nested = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CallAsync(client, new JsonObject { ["file"] = new JsonObject { ["inner"] = Node(file) } }, tool: "plain"));

        Assert.Contains(McpFiles.SchemaKeyword, wrongArgument.Message);
        Assert.Contains(McpFiles.SchemaKeyword, wrongTool.Message);
        Assert.Contains(McpFiles.SchemaKeyword, nested.Message);
        Assert.Single(_rounds);
    }

    [Theory]
    [InlineData("union_file")]
    [InlineData("ref_file")]
    [InlineData("nested_file")]
    public async Task FileAtAnUnsupportedSchemaPosition_FailsBeforeSending(string tool)
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(50), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, _ => Complete());

        var arguments = tool == "nested_file"
            ? new JsonObject { ["wrapper"] = new JsonObject { ["file"] = Node(file) } }
            : new JsonObject { ["file"] = Node(file) };
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => CallAsync(client, arguments, tool));

        Assert.Contains("a top-level property or its items", e.Message);
        Assert.Empty(_rounds);
        Assert.Empty(_storage.Requests);
    }

    [Fact]
    public async Task WithoutAListing_TheFilterListsTheTools_BeforeFillingAFile()
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(50), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, _ => Complete());

        await CallAsync(client, new JsonObject { ["file"] = Node(file) });
        await CallAsync(client, new JsonObject { ["file"] = Node(file) }, tool: "take_file");

        // One listing serves both calls.
        Assert.Single(_listings);
        Assert.Null(_listings[0]?["cursor"]);
        Assert.NotNull(_rounds[0]["arguments"]!["file"]!["data"]);
        Assert.NotNull(_rounds[1]["arguments"]!["file"]!["data"]);
    }

    [Fact]
    public async Task AFileOfAToolTheServerDoesNotList_IsRefused_WithoutSendingTheCall()
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(50), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, _ => Complete());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CallAsync(client, new JsonObject { ["file"] = Node(file) }, tool: "missing"));

        Assert.Contains("'missing' is not listed", error.Message);
        Assert.Empty(_rounds);
        Assert.Single(_listings);
    }

    [Fact]
    public async Task ObjectsOutsideFilePositions_AreNeverChanged()
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(50), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, _ => Complete());
        var lookalike = new JsonObject { ["id"] = "other", ["mimeType"] = "text/plain", ["size"] = 0, ["data"] = null };

        await CallAsync(client, new JsonObject { ["file"] = Node(file), ["other"] = lookalike.DeepClone() });
        await CallAsync(client, new JsonObject { ["other"] = lookalike.DeepClone() }, tool: "plain");

        Assert.Equal(lookalike.ToJsonString(), _rounds[0]["arguments"]!["other"]!.ToJsonString());
        Assert.Equal(lookalike.ToJsonString(), _rounds[1]["arguments"]!["other"]!.ToJsonString());
    }

    [Fact]
    public async Task CallerBuiltFiles_OfAToolTheServerDoesNotList_AreSentUnchanged()
    {
        using var files = NewFilesClient();
        await using var client = await ConnectAsync(files, _ => Complete());
        var own = new JsonObject { ["id"] = "own", ["mimeType"] = "text/plain", ["size"] = 3, ["data"] = null };

        await CallAsync(client, new JsonObject { ["own"] = own.DeepClone() }, tool: "missing");

        Assert.Equal(own.ToJsonString(), _rounds[0]["arguments"]!["own"]!.ToJsonString());
    }

    [Fact]
    public async Task ArgumentsWithoutFiles_DoNotStartAListing()
    {
        using var files = NewFilesClient();
        await using var client = await ConnectAsync(files, _ => Complete());

        await CallAsync(client, new JsonObject { ["note"] = "hello", ["nested"] = new JsonObject { ["id"] = "x" } });

        Assert.Empty(_listings);
        Assert.Single(_rounds);
    }

    [Theory]
    [InlineData("take_file", 1)]
    [InlineData("paged", 2)]
    public async Task TheFilterPagesThroughTheListing_UntilItFindsTheTool(string tool, int pages)
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(50), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, _ => Complete(), listTools: TwoPages);

        await CallAsync(client, new JsonObject { ["file"] = Node(file) }, tool);

        Assert.Equal(pages, _listings.Count);
        Assert.NotNull(_rounds[0]["arguments"]!["file"]!["data"]);
    }

    [Fact]
    public async Task AListingInProgress_DoesNotHideToolsAnEarlierListingFound()
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(50), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, _ => Complete(), listTools: TwoPages);
        await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, _listings.Count);

        // A new listing that has fetched only its first page so far: the tool on the second page is still known.
        await client.ListToolsAsync(new ListToolsRequestParams(), TestContext.Current.CancellationToken);
        await CallAsync(client, new JsonObject { ["file"] = Node(file) }, tool: "paged");

        Assert.Equal(3, _listings.Count);
        Assert.NotNull(_rounds[0]["arguments"]!["file"]!["data"]);
    }

    [Fact]
    public async Task ACompleteListing_ReplacesTheToolsAnEarlierOneFound()
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(50), "a.bin", "application/octet-stream");
        var withdrawn = false;
        await using var client = await ConnectAsync(files, _ => Complete(), listTools: request =>
        {
            var listing = Listing();
            if (withdrawn)
            {
                listing["tools"]!.AsArray().RemoveAt(listing["tools"]!.AsArray().ToList().FindIndex(t => t!["name"]!.GetValue<string>() == "take_file"));
            }

            return listing;
        });
        await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        withdrawn = true;
        await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        // The cached schema is gone; the filter lists again, and the server no longer lists the tool.
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CallAsync(client, new JsonObject { ["file"] = Node(file) }, tool: "take_file"));

        Assert.Contains("not listed", error.Message);
        Assert.Equal(3, _listings.Count);
        Assert.Empty(_rounds);
    }

    [Fact]
    public async Task MaxInlineBytesWithoutUpload_BoundsInlineFiles_WhenFilesCannotGoOutOfBand()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new McpFilesClientOptions { MaxInlineBytesWithoutUpload = 512L * 1024 * 1024 + 1 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new McpFilesClientOptions { MaxInlineBytesWithoutUpload = -1 });
        using var files = NewFilesClient(options =>
        {
            options.Upload = false;
            options.MaxInlineBytesWithoutUpload = 60;
        });
        var first = files.AddFile(Bytes(40), "a.bin", "application/octet-stream");
        var second = files.AddFile(Bytes(30), "b.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, _ => Complete());

        await CallAsync(client, new JsonObject { ["small"] = Node(first) });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CallAsync(client, new JsonObject { ["small"] = Node(first), ["large"] = Node(second) }));

        Assert.Contains(nameof(McpFilesClientOptions.MaxInlineBytesWithoutUpload), error.Message);
        Assert.Single(_rounds);
    }

    [Fact]
    public async Task ArgumentMetadata_IsOverwrittenFromTheAddedFile()
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(50), "a.bin", "application/octet-stream");
        file.Size = 1; // the returned value is a copy
        var forged = new JsonObject
        {
            ["id"] = file.Id,
            ["name"] = "evil.html",
            ["mimeType"] = "text/html",
            ["size"] = 1,
            ["digest"] = new JsonObject { ["algorithm"] = McpFiles.Sha256, ["value"] = McpFiles.Base64Url(new byte[32]) },
            ["data"] = "AA==",
            ["extra"] = true,
        };
        await using var client = await ConnectAsync(files, _ => Complete());

        await CallAsync(client, new JsonObject { ["file"] = forged });

        var sent = _rounds[0]["arguments"]!["file"]!.AsObject();
        Assert.Equal(["id", "name", "mimeType", "size", "digest", "data"], sent.Select(p => p.Key));
        Assert.Equal("a.bin", sent["name"]!.GetValue<string>());
        Assert.Equal("application/octet-stream", sent["mimeType"]!.GetValue<string>());
        Assert.Equal(50, sent["size"]!.GetValue<long>());
        Assert.Equal(McpFiles.Base64Url(Sha256(Bytes(50))), sent["digest"]!["value"]!.GetValue<string>());
        Assert.Equal(Convert.ToBase64String(Bytes(50)), sent["data"]!.GetValue<string>());
    }

    [Fact]
    public async Task AddFileAsync_MatchesAddFile()
    {
        var path = Path.Combine(_staging, "report.pdf");
        File.WriteAllBytes(path, Bytes(3000));
        using var files = NewFilesClient();

        var sync = files.AddFile(path);
        var async = await files.AddFileAsync(path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotEqual(sync.Id, async.Id);
        Assert.Equal(("report.pdf", "application/pdf", 3000L), (async.Name, async.MimeType, async.Size));
        Assert.Equal(sync.Digest!.Value, async.Digest!.Value);
        Assert.Equal(McpFiles.Base64Url(Sha256(Bytes(3000))), async.Digest.Value);
    }

    [Fact]
    public async Task EmptyFileOfTheCaller_OmitsEmptyData()
    {
        using var files = NewFilesClient();
        await using var client = await ConnectAsync(files, _ => Complete());

        await CallAsync(client, new JsonObject { ["own"] = new JsonObject { ["id"] = "own", ["mimeType"] = "text/plain", ["size"] = 0, ["data"] = "" } });

        Assert.False(_rounds[0]["arguments"]!["own"]!.AsObject().ContainsKey("data"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NonEmptyFileOfTheCallerWithoutData_FailsAnUploadRequest(bool listed)
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request =>
        {
            var result = UploadRequest(file.Id, "s1");
            if (listed)
            {
                Uploads(result)["uploads"]!.AsArray().Add(new JsonObject { ["fileId"] = "own", ["path"] = "/up/own", ["credentials"] = "omit" });
            }

            return result;
        });

        var error = await Assert.ThrowsAsync<McpFileTransferException>(() => CallAsync(client, new JsonObject
        {
            ["own"] = new JsonObject { ["id"] = "own", ["mimeType"] = "text/plain", ["size"] = 10 },
            ["file"] = Node(file),
        }));

        Assert.Contains("'own' was not added", error.Message);
        Assert.Empty(_storage.Requests);
    }

    [Theory]
    [InlineData("QUJD\nREVG", true)]
    [InlineData(" QQ== ", true)]
    [InlineData("!!!!", false)]
    [InlineData("QQ=A", false)]
    [InlineData("QUJ", false)]
    [InlineData("QUJDRA===", false)]
    public async Task InlineDataOfTheCaller_MustBeBase64(string data, bool valid)
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(10), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, _ => Complete());
        var arguments = new JsonObject { ["own"] = new JsonObject { ["id"] = "own", ["mimeType"] = "text/plain", ["size"] = 6, ["data"] = data }, ["file"] = Node(file) };

        if (valid)
        {
            await CallAsync(client, arguments);
            Assert.Single(_rounds);
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CallAsync(client, arguments));
            Assert.Contains("not valid base64", error.Message);
            Assert.Empty(_rounds);
        }
    }

    [Theory]
    [InlineData("url", "PATCH", null)]
    [InlineData("url", "trace", "is forbidden")]
    [InlineData("url", "GET, CONNECT", "is forbidden")]
    [InlineData("path", "PATCH", "forbidden on path")]
    public async Task MethodOverrideHeaders_AreForbiddenOnlyOnPathAndIncludeTargets_OrForForbiddenMethods(string kind, string value, string? reason)
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request => State(request) is null
            ? UploadRequest(file.Id, "s1", t =>
            {
                if (kind == "url")
                {
                    Url(t, "https://8.8.8.8/u");
                }

                t["headers"] = new JsonObject { ["X-HTTP-Method-Override"] = value };
            })
            : Complete());

        if (reason is null)
        {
            await CallAsync(client, new JsonObject { ["file"] = Node(file) });
            Assert.Equal(value, Assert.Single(_storage.Requests).Headers["X-HTTP-Method-Override"]);
        }
        else
        {
            var error = await Assert.ThrowsAsync<McpFileTransferException>(() => CallAsync(client, new JsonObject { ["file"] = Node(file) }));
            Assert.Contains(reason, error.Message);
            Assert.Empty(_storage.Requests);
        }
    }

    [Fact]
    public async Task CallState_IsRemoved_WhenTheCallFails()
    {
        using var files = NewFilesClient();
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        var reject = true;
        await using var client = await ConnectAsync(files, request => State(request) is null
            ? UploadRequest(file.Id, "s1", t => t["path"] = reject ? "/a/../b" : "/up/load")
            : Complete());
        var request = new JsonRpcRequest
        {
            Method = RequestMethods.ToolsCall,
            Params = new JsonObject { ["name"] = "noop", ["arguments"] = new JsonObject { ["file"] = Node(file) } },
        };

        await Assert.ThrowsAsync<McpFileTransferException>(() => client.SendRequestAsync(request, TestContext.Current.CancellationToken));

        // The same request object starts a new logical call, which answers its own upload request.
        reject = false;
        await client.SendRequestAsync(request, TestContext.Current.CancellationToken);
        Assert.Single(_storage.Requests);
    }

    [Fact]
    public async Task Uploads_RunConcurrently_UpToTheLimit()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new McpFilesClientOptions { MaxConcurrentUploads = 0 });

        // The first two uploads wait for each other, so both are active at once; the limit keeps the others out meanwhile.
        var started = 0;
        var bothStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _storage.BeforeAnswer = () =>
        {
            if (Interlocked.Increment(ref started) == 2)
            {
                bothStarted.SetResult(true);
            }

            return bothStarted.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);
        };
        using var files = NewFilesClient(options => options.MaxConcurrentUploads = 2);
        var inputs = Enumerable.Range(0, 4).Select(i => files.AddFile(Bytes(5000 + i), $"{i}.bin", "application/octet-stream")).ToArray();
        await using var client = await ConnectAsync(files, request =>
        {
            if (State(request) is not null)
            {
                return Complete();
            }

            var result = UploadRequest(inputs[0].Id, "s1");
            var uploads = Uploads(result)["uploads"]!.AsArray();
            uploads.Clear();
            foreach (var input in inputs)
            {
                uploads.Add(new JsonObject { ["fileId"] = input.Id, ["path"] = "/up/" + input.Name, ["credentials"] = "omit" });
            }

            return result;
        });

        await CallAsync(client, new JsonObject { ["files"] = new JsonArray([.. inputs.Select(Node)]) });

        Assert.Equal(4, _storage.Requests.Count);
        Assert.Equal(2, _storage.MaxActive);
    }

    [Fact]
    public async Task FailedUpload_EndsTheCall_AndStopsTheOthers()
    {
        _storage.StatusFor = request => request.RequestUri!.AbsolutePath.EndsWith("/0.bin", StringComparison.Ordinal) ? HttpStatusCode.Forbidden : null;
        using var files = NewFilesClient(options => options.MaxConcurrentUploads = 1);
        var inputs = Enumerable.Range(0, 3).Select(i => files.AddFile(Bytes(5000 + i), $"{i}.bin", "application/octet-stream")).ToArray();
        await using var client = await ConnectAsync(files, request =>
        {
            var result = UploadRequest(inputs[0].Id, "s1");
            var uploads = Uploads(result)["uploads"]!.AsArray();
            uploads.Clear();
            foreach (var input in inputs)
            {
                uploads.Add(new JsonObject { ["fileId"] = input.Id, ["path"] = "/up/" + input.Name, ["credentials"] = "omit" });
            }

            return result;
        });

        var error = await Assert.ThrowsAsync<McpFileTransferException>(() => CallAsync(client, new JsonObject { ["files"] = new JsonArray([.. inputs.Select(Node)]) }));

        Assert.Contains("403", error.Message);
        Assert.Single(_storage.Requests);
        Assert.Single(_rounds);
    }

#if NET
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // no effect on .NET: the connection is always checked
    public async Task CreatedHandler_RefusesANameThatResolvesToLoopback_WhenItConnects(bool allowUncheckedConnections)
    {
        await using var storage = LoopbackStorage.Start();
        using var files = new McpFilesClient(new McpFilesClientOptions { ServerAddress = s_serverAddress, AllowUncheckedConnections = allowUncheckedConnections });
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");

        // A name passes validation; the connection resolves it and refuses the loopback address.
        await using var client = await ConnectAsync(files, request =>
            UploadRequest(file.Id, "s1", t => Url(t, $"https://localhost:{storage.Origin.Port}/up")));

        var error = await Assert.ThrowsAsync<McpFileTransferException>(() => CallAsync(client, new JsonObject { ["file"] = Node(file) }));

        Assert.Contains("'localhost' resolves to an address that is not globally reachable", error.Message);
        Assert.Empty(storage.Requests);
        Assert.Single(_rounds);
    }

    [Fact]
    public async Task CreatedHandler_SendsToAnAllowlistedLoopbackOrigin_WithoutCookies()
    {
        await using var storage = LoopbackStorage.Start();
        using var files = new McpFilesClient(new McpFilesClientOptions
        {
            ServerAddress = s_serverAddress,
            GetAuthorizationAsync = _ => new ValueTask<string?>("Bearer token"),
            AllowedOrigins = { storage.Origin.GetLeftPart(UriPartial.Authority) },
            DownloadHandler = async (context, cancellationToken) =>
            {
                foreach (var download in context.Downloads)
                {
                    using var destination = new MemoryStream();
                    await download.DownloadAsync(destination, cancellationToken);
                    Assert.Equal(new byte[] { 1, 2, 3 }, destination.ToArray());
                }
            },
        });
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request => State(request) is null
            ? UploadRequest(file.Id, "s1", t => Url(t, new Uri(storage.Origin, "up").ToString()))
            : Complete(Url(Download(), new Uri(storage.Origin, "down").ToString())));

        await CallAsync(client, new JsonObject { ["file"] = Node(file) });

        Assert.Equal(["PUT /up", "GET /down"], storage.Requests.Select(r => $"{r.Method} {r.Path}"));
        Assert.Equal(Bytes(5000), storage.Requests[0].Body);
        Assert.All(storage.Requests, r =>
        {
            Assert.Null(r.Headers["Cookie"]); // the storage set one on the first response
            Assert.Null(r.Headers["Authorization"]);
        });
    }

    [Fact]
    public async Task CreatedHandler_SendsNoTraceContext_AndRecordsNoTargetUrl()
    {
        await using var storage = LoopbackStorage.Start();
        var recorded = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var listener = new System.Diagnostics.ActivityListener
        {
            // As HTTP client instrumentation does. Other tests may send requests meanwhile, so look only at this storage's.
            ShouldListenTo = source => source.Name == "System.Net.Http",
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) => System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => recorded.Enqueue(string.Join(" ", activity.TagObjects.Select(t => t.Value))),
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);
        using var files = NewFilesClient(options =>
        {
            options.HttpMessageHandler = null;
            options.AllowedOrigins.Add(storage.Origin.GetLeftPart(UriPartial.Authority));
        });
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request => State(request) is null
            ? UploadRequest(file.Id, "s1", t => Url(t, new Uri(storage.Origin, "up").ToString()))
            : Complete(Url(Download(), new Uri(storage.Origin, "down").ToString())));

        using (var host = new System.Diagnostics.Activity("host").AddBaggage("tenant", "secret").Start())
        {
            await CallAsync(client, new JsonObject { ["file"] = Node(file) });
            await Assert.Single(Assert.Single(_offered).Downloads).DownloadAsync(new MemoryStream(), TestContext.Current.CancellationToken);
            Assert.Same(host, System.Diagnostics.Activity.Current);
        }

        Assert.Equal(["PUT /up", "GET /down"], storage.Requests.Select(r => $"{r.Method} {r.Path}"));
        Assert.All(storage.Requests, r => Assert.All(
            new[] { "traceparent", "tracestate", "baggage", "Correlation-Context", "Request-Id" }, name => Assert.Null(r.Headers[name])));
        Assert.DoesNotContain(recorded, tags => tags.Contains(storage.Origin.Authority));
    }

    [Fact]
    public async Task CreatedHandler_DoesNotFollowARedirect()
    {
        await using var storage = LoopbackStorage.Start();
        storage.RedirectTo = "/elsewhere";
        using var files = new McpFilesClient(new McpFilesClientOptions
        {
            ServerAddress = s_serverAddress,
            AllowedOrigins = { storage.Origin.GetLeftPart(UriPartial.Authority) },
        });
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request => UploadRequest(file.Id, "s1", t => Url(t, new Uri(storage.Origin, "up").ToString())));

        var error = await Assert.ThrowsAsync<McpFileTransferException>(() => CallAsync(client, new JsonObject { ["file"] = Node(file) }));

        Assert.Contains("answered 307", error.Message);

        // The redirect is never followed. A PUT may be resent after a network failure, so count no requests, only where they went.
        Assert.NotEmpty(storage.Requests);
        Assert.All(storage.Requests, request => Assert.Equal("PUT /up", $"{request.Method} {request.Path}"));
        Assert.Single(_rounds);
    }

    [Fact]
    public async Task CreatedHandler_BoundsADecompressedDownload_ByTheDeclaredSize()
    {
        // The declared size fits the compressed body, but it describes the decoded bytes, of which there are 4 KiB.
        await using var storage = LoopbackStorage.Start();
        storage.GzipBody = new byte[4096];
        var encodedSize = storage.EncodedGzipBody!.Length;
        using var files = NewFilesClient(options =>
        {
            options.HttpMessageHandler = null;
            options.AllowedOrigins.Add(storage.Origin.GetLeftPart(UriPartial.Authority));
        });
        var download = Assert.Single(await OfferAsync(files, Url(Download(d => { d["size"] = encodedSize; d.Remove("digest"); }), new Uri(storage.Origin, "down").ToString())));
        using var destination = new MemoryStream();

        var error = await Assert.ThrowsAsync<McpFileTransferException>(() => download.DownloadAsync(destination, TestContext.Current.CancellationToken));

        Assert.Contains($"exceeds its declared size of {encodedSize}", error.Message);
        Assert.Single(storage.Requests);
    }
#else
    [Theory]
    [InlineData(false, "AllowUncheckedConnections")]
    [InlineData(true, "globally reachable")] // opted in: the address is checked when the target is validated
    public async Task CreatedHandler_OnNetStandard_RefusesUrlTargetsThatAreNotAllowlisted(bool allowUncheckedConnections, string reason)
    {
        using var files = new McpFilesClient(new McpFilesClientOptions { ServerAddress = s_serverAddress, AllowUncheckedConnections = allowUncheckedConnections });
        var file = files.AddFile(Bytes(5000), "a.bin", "application/octet-stream");
        await using var client = await ConnectAsync(files, request => UploadRequest(file.Id, "s1", t => Url(t, "https://10.0.0.1/u")));

        var error = await Assert.ThrowsAsync<McpFileTransferException>(() => CallAsync(client, new JsonObject { ["file"] = Node(file) }));

        Assert.Contains(reason, error.Message);
        Assert.Single(_rounds);
    }
#endif

    private McpFilesClient NewFilesClient(Action<McpFilesClientOptions>? configure = null)
    {
        var options = new McpFilesClientOptions
        {
            ServerAddress = s_serverAddress,
            HttpMessageHandler = _storage,
            DownloadHandler = (context, _) =>
            {
                lock (_offered)
                {
                    _offered.Add(context);
                }

                return default;
            },
        };
        configure?.Invoke(options);
        return new(options);
    }

    /// <summary>Calls a tool whose result offers <paramref name="downloads"/>, and returns what the download handler received.</summary>
    private async Task<IReadOnlyList<McpFileDownload>> OfferAsync(McpFilesClient files, params JsonNode?[] downloads)
    {
        await using var client = await ConnectAsync(files, _ => Complete(downloads));
        var result = await CallAsync(client, []);
        Assert.Null(result.Meta?[McpFiles.ExtensionId]);
        return [.. _offered.SelectMany(c => c.Downloads)];
    }

    private async Task<McpClient> ConnectAsync(
        McpFilesClient files, Func<JsonRpcRequest, JsonObject> answer, McpClientOptions? options = null, Func<JsonRpcRequest, JsonObject>? listTools = null)
    {
        options ??= new McpClientOptions();
        files.Register(options);

        // Registered after the files filter, so it runs inside it and plays the server's tools/list and tools/call answers.
        options.RequestFilters.Add(next => (client, request, cancellationToken) =>
        {
            if (request.Method == RequestMethods.ToolsList)
            {
                _listings.Add((JsonObject?)request.Params?.DeepClone());
                return new ValueTask<JsonRpcResponse>(new JsonRpcResponse { Id = request.Id, Result = (listTools ?? (_ => Listing()))(request) });
            }

            if (request.Method != RequestMethods.ToolsCall)
            {
                return next(client, request, cancellationToken);
            }

            _rounds.Add((JsonObject)request.Params!.DeepClone());
            return new ValueTask<JsonRpcResponse>(new JsonRpcResponse { Id = request.Id, Result = answer(request) });
        });

        return await CreateMcpClientForServer(options);
    }

    private static async Task<CallToolResult> CallAsync(McpClient client, JsonObject arguments, string tool = "noop") =>
        await client.CallToolAsync(new CallToolRequestParams
        {
            Name = tool,
            Arguments = arguments.ToDictionary(p => p.Key, p => JsonDocument.Parse(p.Value!.ToJsonString()).RootElement.Clone()),
        }, TestContext.Current.CancellationToken);

    /// <summary>
    /// The tools the played server lists: <c>noop</c> takes files under several names, <c>take_file</c> one file and a
    /// note, <c>plain</c> and <c>export</c> no files, and <c>union_file</c>, <c>ref_file</c> and <c>nested_file</c> mark a
    /// file where the extension does not support it.
    /// </summary>
    private static JsonObject Listing()
    {
        static JsonObject File() => new() { ["type"] = "object", [McpFiles.SchemaKeyword] = new JsonObject() };
        static JsonObject Tool(string name, JsonObject properties) =>
            new() { ["name"] = name, ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = properties } };

        return new JsonObject
        {
            ["tools"] = new JsonArray(
                Tool("noop", new JsonObject
                {
                    ["file"] = File(),
                    ["files"] = new JsonObject { ["type"] = "array", ["items"] = File() },
                    ["own"] = File(),
                    ["small"] = File(),
                    ["large"] = File(),
                    ["attachment"] = File(),
                }),
                Tool("take_file", new JsonObject { ["file"] = File(), ["note"] = new JsonObject { ["type"] = "string" } }),
                Tool("plain", new JsonObject { ["file"] = new JsonObject { ["type"] = "object" } }),
                Tool("export", new JsonObject()),
                Tool("union_file", new JsonObject { ["file"] = new JsonObject { ["anyOf"] = new JsonArray(File(), new JsonObject { ["type"] = "null" }) } }),
                new JsonObject
                {
                    ["name"] = "ref_file",
                    ["inputSchema"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject { ["file"] = new JsonObject { ["$ref"] = "#/$defs/file" } },
                        ["$defs"] = new JsonObject { ["file"] = File() },
                    },
                },
                Tool("nested_file", new JsonObject
                {
                    ["wrapper"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["file"] = File() } },
                })),
        };
    }

    /// <summary>The <see cref="Listing"/> on a first page, and a tool <c>paged</c> with one file on a second.</summary>
    private static JsonObject TwoPages(JsonRpcRequest request)
    {
        if (request.Params?["cursor"] is null)
        {
            var first = Listing();
            first["nextCursor"] = "page2";
            return first;
        }

        var file = new JsonObject { ["type"] = "object", [McpFiles.SchemaKeyword] = new JsonObject() };
        return new JsonObject
        {
            ["tools"] = new JsonArray(new JsonObject
            {
                ["name"] = "paged",
                ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["file"] = file } },
            }),
        };
    }

    private static string? State(JsonRpcRequest request) => request.Params?["requestState"]?.GetValue<string>();

    private static JsonNode Node(FileInput file) => JsonSerializer.SerializeToNode(file, McpFilesJsonContext.Default.FileInput)!;

    private static JsonObject UploadRequest(string fileId, string requestState, Action<JsonObject>? changeTarget = null)
    {
        var target = new JsonObject { ["fileId"] = fileId, ["path"] = "/up/load", ["credentials"] = "omit" };
        changeTarget?.Invoke(target);
        return new()
        {
            ["resultType"] = "input_required",
            ["requestState"] = requestState,
            ["_meta"] = new JsonObject { [McpFiles.ExtensionId] = new JsonObject { ["uploads"] = new JsonArray(target) } },
        };
    }

    private static JsonObject Uploads(JsonObject uploadRequest) => uploadRequest["_meta"]![McpFiles.ExtensionId]!.AsObject();

    private static JsonObject Complete(params JsonNode?[] downloads)
    {
        var result = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "done" }) };
        if (downloads.Length > 0)
        {
            result["_meta"] = new JsonObject
            {
                ["other"] = 1,
                [McpFiles.ExtensionId] = new JsonObject { ["downloads"] = new JsonArray([.. downloads]) },
            };
        }

        return result;
    }

    private static void Replace(JsonObject target, string replacement)
    {
        var fileId = target["fileId"];
        target.Clear();
        target["fileId"] = fileId?.DeepClone();
        foreach (var member in JsonNode.Parse(replacement)!.AsObject().ToList())
        {
            target[member.Key] = member.Value?.DeepClone();
        }
    }

    private static JsonObject Url(JsonObject target, string url)
    {
        target.Remove("path");
        target["url"] = url;
        return target;
    }

    private static JsonObject Download(Action<JsonObject>? change = null)
    {
        var target = new JsonObject
        {
            ["name"] = "report.bin",
            ["mimeType"] = "application/octet-stream",
            ["size"] = 3,
            ["digest"] = new JsonObject { ["algorithm"] = McpFiles.Sha256, ["value"] = McpFiles.Base64Url(Sha256(new byte[] { 1, 2, 3 })) },
            ["path"] = "/downloads/report",
            ["credentials"] = "omit",
            ["expiresAt"] = "2099-01-01T00:00:00Z",
        };
        change?.Invoke(target);
        return target;
    }

    private static byte[] Sha256(byte[] bytes)
    {
        using var sha = SHA256.Create();
        return sha.ComputeHash(bytes);
    }

    private static byte[] Bytes(int count)
    {
        var bytes = new byte[count];
        new Random(count).NextBytes(bytes);
        return bytes;
    }

    [McpServerToolType]
    public sealed class Tools
    {
        [McpServerTool(Name = "noop")]
        public static string Noop() => "done";

        [McpServerTool(Name = "take_file")]
        public static string TakeFile(FileInput file, string? note = null) => $"{file.Id} {note}";
    }

    private sealed record Recorded(HttpMethod Method, Uri Uri, byte[]? Body, Dictionary<string, string> Headers);

    /// <summary>Plays the storage: answers every request with 200 (or <see cref="Status"/>) and three bytes, and records what it received.</summary>
    private sealed class Storage : HttpMessageHandler
    {
        public List<Recorded> Requests { get; } = [];

        public Uri? RedirectTo { get; set; }

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public Func<Task>? BeforeAnswer { get; set; }

        public TimeSpan Delay { get; set; }

        public Func<HttpRequestMessage, HttpStatusCode?>? StatusFor { get; set; }

        private int _active;

        public int MaxActive { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[]? body = null;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
#if NET
                foreach (var header in request.Headers.NonValidated)
                {
                    headers[header.Key] = header.Value.ToString();
                }
#else
                foreach (var header in request.Headers)
                {
                    headers[header.Key] = string.Join(", ", header.Value);
                }
#endif

                if (request.Content is not null)
                {
#if NET
                    foreach (var header in request.Content.Headers.NonValidated)
                    {
                        headers[header.Key] = header.Value.ToString();
                    }
#else
                    foreach (var header in request.Content.Headers)
                    {
                        headers[header.Key] = string.Join(", ", header.Value);
                    }
#endif

                    body = await request.Content.ReadAsByteArrayAsync();
                }
            }
            finally
            {
                lock (Requests)
                {
                    Requests.Add(new(request.Method, request.RequestUri!, body, headers));
                }
            }

            var active = Interlocked.Increment(ref _active);
            lock (Requests)
            {
                MaxActive = Math.Max(MaxActive, active);
            }

            try
            {
                if (BeforeAnswer is not null)
                {
                    await BeforeAnswer();
                }

                if (Delay > TimeSpan.Zero)
                {
                    await Task.Delay(Delay, cancellationToken);
                }
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }

            return new HttpResponseMessage(StatusFor?.Invoke(request) ?? Status)
            {
                Content = new ByteArrayContent([1, 2, 3]),
                RequestMessage = RedirectTo is null ? request : new HttpRequestMessage(HttpMethod.Get, RedirectTo),
            };
        }
    }

#if NET
    /// <summary>Real HTTP storage on 127.0.0.1, for the handler <see cref="McpFilesClient"/> creates.</summary>
    private sealed class LoopbackStorage : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _loop;

        private LoopbackStorage(int port)
        {
            Origin = new Uri($"http://127.0.0.1:{port}/");
            _listener.Prefixes.Add(Origin.ToString());
            _listener.Start();
            _loop = Task.Run(LoopAsync);
        }

        public Uri Origin { get; }

        public string? RedirectTo { get; set; }

        /// <summary>Gets or sets bytes to answer gzip-encoded instead of the three plain bytes.</summary>
        public byte[]? GzipBody
        {
            get;
            set
            {
                field = value;
                EncodedGzipBody = value is null ? null : Gzip(value);
            }
        }

        /// <summary>Gets the gzip encoding of <see cref="GzipBody"/>, as sent.</summary>
        public byte[]? EncodedGzipBody { get; private set; }

        public List<(string Method, string Path, byte[] Body, System.Collections.Specialized.NameValueCollection Headers)> Requests { get; } = [];

        public static LoopbackStorage Start()
        {
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return new LoopbackStorage(port);
        }

        public async ValueTask DisposeAsync()
        {
            // Close alone: after Stop, the managed listener's Close binds the port again to remove it, which fails when
            // another test has taken the port meanwhile.
            _listener.Close();
            await _loop;
        }

        private static byte[] Gzip(byte[] bytes)
        {
            using var compressed = new MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(compressed, System.IO.Compression.CompressionLevel.Optimal))
            {
                gzip.Write(bytes);
            }

            return compressed.ToArray();
        }

        private async Task LoopAsync()
        {
            while (true)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }

                using var body = new MemoryStream();
                await context.Request.InputStream.CopyToAsync(body);
                lock (Requests)
                {
                    Requests.Add((context.Request.HttpMethod, context.Request.Url!.AbsolutePath, body.ToArray(), new(context.Request.Headers)));
                }

                if (RedirectTo is not null)
                {
                    context.Response.StatusCode = 307;
                    context.Response.RedirectLocation = RedirectTo;
                    context.Response.Close();
                    continue;
                }

                var responseBody = EncodedGzipBody ?? [1, 2, 3];
                if (EncodedGzipBody is not null)
                {
                    context.Response.Headers["Content-Encoding"] = "gzip";
                }

                context.Response.StatusCode = 200;
                context.Response.Headers["Set-Cookie"] = "session=secret; Path=/";
                context.Response.ContentLength64 = responseBody.Length;
                await context.Response.OutputStream.WriteAsync(responseBody);
                context.Response.Close();
            }
        }
    }
#endif
}
