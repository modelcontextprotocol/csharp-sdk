using System.ComponentModel;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.AspNetCore.Tests.Utils;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Files;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ModelContextProtocol.Tests.Utils;

#pragma warning disable MCPEXP002, MCPEXP006

namespace ModelContextProtocol.AspNetCore.Tests;

public sealed class FilesIntegrationTests(ITestOutputHelper testOutputHelper) : KestrelInMemoryTest(testOutputHelper), IAsyncDisposable
{
    private const string McpAddress = "http://localhost:5000/mcp";
    private static readonly byte[] s_downloadBytes = RandomNumberGenerator.GetBytes(3000);

    private readonly string _staging = Path.Combine(Path.GetTempPath(), "mcp-files-tests", Guid.NewGuid().ToString("N"));
    private readonly List<string> _httpLog = [];
    private WebApplication? _app;

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }

        if (Directory.Exists(_staging))
        {
            Directory.Delete(_staging, recursive: true);
        }
    }

    [Fact]
    public async Task Server_AdvertisesSettings_AndMarksFileArguments()
    {
        await StartServerAsync();
        using var files = NewFilesClient();
        await using var client = await ConnectAsync(files);

        var settings = McpFiles.GetSettings(client.ServerCapabilities);
        Assert.NotNull(settings);
        Assert.IsType<JsonObject>(settings["upload"]);
        Assert.Equal(1024, settings["maxInlineBytes"]!.GetValue<long>());

        var tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        var schema = tools.Single(t => t.Name == "save_pdf").ProtocolTool.InputSchema;
        var file = schema.GetProperty("properties").GetProperty("file");
        var descriptor = file.GetProperty(McpFiles.SchemaKeyword);
        Assert.Equal("application/pdf", descriptor.GetProperty("accept")[0].GetString());
        Assert.Equal(100_000, descriptor.GetProperty("maxSize").GetInt64());
        Assert.Equal(["id", "mimeType", "size"], file.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
        // McpToolFiles comes from the request services, not from the arguments.
        var saveFile = tools.Single(t => t.Name == "save_file").ProtocolTool.InputSchema.GetProperty("properties");
        Assert.True(saveFile.TryGetProperty("file", out _));
        Assert.False(saveFile.TryGetProperty("files", out _));

        var many = tools.Single(t => t.Name == "count_files").ProtocolTool.InputSchema.GetProperty("properties").GetProperty("files");
        Assert.Equal("array", many.GetProperty("type").GetString());
        Assert.True(many.GetProperty("items").TryGetProperty(McpFiles.SchemaKeyword, out _));
    }

    [Fact]
    public async Task SmallFile_TravelsInline_InOneCall()
    {
        await StartServerAsync();
        using var files = NewFilesClient();
        await using var client = await ConnectAsync(files);
        var bytes = RandomNumberGenerator.GetBytes(500);

        var result = await CallAsync(client, "save_file", files.AddFile(bytes, "small.bin", "application/octet-stream"));

        Assert.Equal(Describe(bytes), Text(result));
        Assert.Equal(1, CountMcpPosts("tools/call"));
        Assert.DoesNotContain(_httpLog, l => l.StartsWith("PUT", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LargeFile_TravelsOutOfBand_AndTheToolSeesTheBytes()
    {
        await StartServerAsync();
        using var files = NewFilesClient();
        await using var client = await ConnectAsync(files);
        var bytes = RandomNumberGenerator.GetBytes(200_000);

        var result = await CallAsync(client, "save_file", files.AddFile(bytes, "large.bin", "application/octet-stream"));

        Assert.Equal(Describe(bytes), Text(result));
        Assert.Equal(2, CountMcpPosts("tools/call"));
        Assert.Single(_httpLog, l => l == "PUT /mcp/files/uploads");
        Assert.Empty(Directory.EnumerateFiles(_staging));
    }

    [Fact]
    public async Task LocalFile_TravelsOutOfBand_WhenPreferred()
    {
        await StartServerAsync();
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(_staging, "src")).FullName, "notes.txt");
        await File.WriteAllTextAsync(path, "hello", TestContext.Current.CancellationToken);
        using var files = NewFilesClient(o => o.PreferOutOfBand = true);
        await using var client = await ConnectAsync(files);
        var input = await files.AddFileAsync(path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("text/plain", input.MimeType);
        var result = await CallAsync(client, "save_file", input);

        Assert.Equal(Describe("hello"u8.ToArray()), Text(result));
        Assert.Equal(2, CountMcpPosts("tools/call"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("mcpu2.not-a-ticket")]
    public async Task UploadRoute_WithoutAValidTicketHeader_IsNotFound(string? ticket)
    {
        await StartServerAsync();
        using var request = new HttpRequestMessage(HttpMethod.Put, "http://localhost:5000/mcp/files/uploads") { Content = new ByteArrayContent([1, 2, 3]) };
        if (ticket is not null)
        {
            request.Headers.TryAddWithoutValidation(FileSystemMcpFileUploadStore.TicketHeaderName, ticket);
        }

        using var response = await HttpClient.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.True(!Directory.Exists(_staging) || !Directory.EnumerateFiles(_staging).Any());
    }

    [Fact]
    public async Task SeveralFiles_MixInlineAndOutOfBand()
    {
        await StartServerAsync();
        using var files = NewFilesClient();
        await using var client = await ConnectAsync(files);
        FileInput[] inputs =
        [
            files.AddFile(RandomNumberGenerator.GetBytes(600), "a", "application/octet-stream"),
            files.AddFile(RandomNumberGenerator.GetBytes(600), "b", "application/octet-stream"),
            files.AddFile(ReadOnlyMemory<byte>.Empty, "empty", "text/plain"),
        ];

        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = "count_files",
            Arguments = new Dictionary<string, JsonElement> { ["files"] = JsonSerializer.SerializeToElement(inputs, FilesJson.Default.FileInputArray) },
        }, TestContext.Current.CancellationToken);

        // 600 bytes fit the 1024-byte budget once: one file inline, one out of band, the empty one needs no transfer.
        Assert.Equal("3 files, 1200 bytes", Text(result));
        Assert.Single(_httpLog, l => l.StartsWith("PUT", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WrongType_IsAnError_BeforeAnyUpload()
    {
        await StartServerAsync();
        using var files = NewFilesClient();
        await using var client = await ConnectAsync(files);

        var result = await CallAsync(client, "save_pdf", files.AddFile(new byte[5000], "x.png", "image/png"));

        Assert.True(result.IsError);
        Assert.Contains("not an accepted type", Text(result));
        Assert.DoesNotContain(_httpLog, l => l.StartsWith("PUT", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ContentThatDoesNotMatchTheDeclaredType_IsAnError()
    {
        await StartServerAsync();
        using var files = NewFilesClient();
        await using var client = await ConnectAsync(files);

        var inline = await CallAsync(client, "save_pdf", files.AddFile("not a pdf"u8.ToArray(), "x.pdf", "application/pdf"));
        var outOfBand = await CallAsync(client, "save_pdf", files.AddFile(new byte[5000], "y.pdf", "application/pdf"));

        Assert.True(inline.IsError);
        Assert.Contains("does not match its declared type", Text(inline));
        Assert.True(outOfBand.IsError);
        Assert.Contains("does not match its declared type", Text(outOfBand));
    }

    [Fact]
    public async Task FileOverMaxSize_IsAnError()
    {
        await StartServerAsync();
        using var files = NewFilesClient();
        await using var client = await ConnectAsync(files);

        var result = await CallAsync(client, "save_pdf", files.AddFile(new byte[100_001], "big.pdf", "application/pdf"));

        Assert.True(result.IsError);
        Assert.Contains("at most 100000", Text(result));
    }

    [Fact]
    public async Task InlineOnlyServer_RejectsFilesThatDoNotFit()
    {
        await StartServerAsync(useStore: false);
        using var files = NewFilesClient();
        await using var client = await ConnectAsync(files);
        Assert.Null(McpFiles.GetSettings(client.ServerCapabilities)!["upload"]);

        var inline = await CallAsync(client, "save_file", files.AddFile(new byte[10], "a", "application/octet-stream"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CallAsync(client, "save_file", files.AddFile(new byte[2000], "b", "application/octet-stream")));

        Assert.NotEqual(true, inline.IsError);
        Assert.Contains("out-of-band", error.Message);
    }

    [Fact]
    public async Task MetadataOnlyCall_WithoutUploadSetting_IsMissingCapability()
    {
        await StartServerAsync();
        await using var client = await ConnectAsync(files: null, declareInlineOnly: true);

        var exception = await Assert.ThrowsAsync<MissingRequiredClientCapabilityException>(() => client.CallToolAsync(new CallToolRequestParams
        {
            Name = "save_file",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["file"] = JsonSerializer.SerializeToElement(new FileInput { Id = "f1", MimeType = "text/plain", Size = 5 }, McpFilesJsonContext.Default.FileInput),
            },
        }, TestContext.Current.CancellationToken).AsTask());

        var required = McpFiles.GetSettings(exception.RequiredCapabilities.Extensions);
        Assert.IsType<JsonObject>(required?["upload"]);
    }

    [Fact]
    public async Task UsedRequestState_IsRejected()
    {
        await StartServerAsync();
        using var files = NewFilesClient();
        string? requestState = null;
        JsonNode? arguments = null;
        await using var client = await ConnectAsync(files, configure: options => options.RequestFilters.Add(next => async (c, request, ct) =>
        {
            var response = await next(c, request, ct);
            if (response.Result?["resultType"]?.GetValue<string>() == "input_required")
            {
                requestState = response.Result["requestState"]!.GetValue<string>();
                arguments = request.Params!["arguments"]!.DeepClone();
            }

            return response;
        }));

        var result = await CallAsync(client, "save_file", files.AddFile(new byte[5000], "a", "application/octet-stream"));
        Assert.NotEqual(true, result.IsError);
        Assert.NotNull(requestState);

        var replay = await Assert.ThrowsAsync<McpProtocolException>(() => client.SendRequestAsync(new JsonRpcRequest
        {
            Method = RequestMethods.ToolsCall,
            Params = new JsonObject { ["name"] = "save_file", ["arguments"] = arguments, ["requestState"] = requestState },
        }, TestContext.Current.CancellationToken));
        Assert.Equal(McpErrorCode.InvalidParams, replay.ErrorCode);
    }

    [Fact]
    public async Task TamperedRequestState_IsRejected()
    {
        await StartServerAsync();
        using var files = NewFilesClient();
        await using var client = await ConnectAsync(files, configure: options => options.RequestFilters.Add(next => async (c, request, ct) =>
        {
            if (request.Params?["requestState"] is JsonValue state)
            {
                var text = state.GetValue<string>();
                request.Params["requestState"] = text[..^2] + (text[^2] == 'A' ? "BB" : "AA");
            }

            return await next(c, request, ct);
        }));

        var error = await Assert.ThrowsAsync<McpProtocolException>(() =>
            CallAsync(client, "save_file", files.AddFile(new byte[5000], "a", "application/octet-stream")));
        Assert.Equal(McpErrorCode.InvalidParams, error.ErrorCode);
    }

    [Fact]
    public async Task Download_IsHandedToTheHandler_AndVerified_ButNeverReachesTheResult()
    {
        await StartServerAsync();
        var received = new List<byte[]>();
        McpFileDownload? offered = null;
        using var files = NewFilesClient(o => o.DownloadHandler = async (context, cancellationToken) =>
        {
            Assert.Equal("export", context.ToolName);
            offered = Assert.Single(context.Downloads);
            Assert.Equal(("report.bin", s_downloadBytes.Length), (offered.Name, offered.Size));
            using var destination = new MemoryStream();
            await offered.DownloadAsync(destination, cancellationToken);
            received.Add(destination.ToArray());
        });
        await using var client = await ConnectAsync(files);

        var result = await client.CallToolAsync("export", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(s_downloadBytes, Assert.Single(received));
        Assert.Null(result.Meta?[McpFiles.ExtensionId]);
        Assert.Single(_httpLog, l => l == "GET /mcp/files/downloads/report");

        // The default AIFunction marshaling of the result carries no target either.
        var tool = (await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken)).Single(t => t.Name == "export");
        var marshaled = await tool.InvokeAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.DoesNotContain("downloads", JsonSerializer.Serialize(marshaled, McpJsonUtilities.DefaultOptions));
        Assert.Equal(2, received.Count);
    }

    [Fact]
    public async Task Download_IsNotOffered_WithoutADownloadHandler()
    {
        await StartServerAsync();
        using var files = NewFilesClient();
        await using var client = await ConnectAsync(files);

        var result = await client.CallToolAsync("export", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Null(result.Meta?[McpFiles.ExtensionId]);
        Assert.Equal("download not accepted", Text(result));
    }

    [Theory]
    [InlineData("""{"fileId":"f","url":"http://example.com/u","credentials":"omit"}""", "https")]
    [InlineData("""{"fileId":"f","url":"https://user:pw@example.com/u","credentials":"omit"}""", "userinfo")]
    [InlineData("""{"fileId":"f","url":"https://10.0.0.1/u","credentials":"omit"}""", "globally reachable")]
    [InlineData("""{"fileId":"f","path":"/a/../b","credentials":"omit"}""", "path is not valid")]
    [InlineData("""{"fileId":"f","path":"/a","url":"https://example.com","credentials":"omit"}""", "exactly one")]
    [InlineData("""{"fileId":"f","path":"/a","credentials":"omit","headers":{"Authorization":"x"}}""", "forbidden")]
    [InlineData("""{"fileId":"f","path":"/a","credentials":"omit","headers":{"X-Forwarded-Host":"x"}}""", "forbidden on path")]
    [InlineData("""{"fileId":"f","url":"https://example.com/u","credentials":"include"}""", "another origin")]
    [InlineData("""{"fileId":"f","path":"/a","credentials":"omit","extra":1}""", "unknown member")]
    [InlineData("""{"fileId":"f","path":"/a","method":"PUT","form":{"fields":[],"fileField":"file"},"credentials":"omit"}""", "form needs POST")]
    [InlineData("""{"fileId":"f","path":"/a","method":"DELETE","credentials":"omit"}""", "not allowed")]
    public async Task Client_RejectsUnsafeTargets(string target, string reason)
    {
        await StartServerAsync();
        using var files = NewFilesClient();
        await using var client = await ConnectAsync(files, configure: options => options.RequestFilters.Add(next => async (c, request, ct) =>
        {
            var response = await next(c, request, ct);
            if (response.Result?["_meta"]?[McpFiles.ExtensionId]?["uploads"] is JsonArray uploads)
            {
                var replacement = JsonNode.Parse(target)!;
                replacement["fileId"] = uploads[0]!["fileId"]!.GetValue<string>();
                uploads[0] = replacement;
            }

            return response;
        }));

        var error = await Assert.ThrowsAsync<McpFileTransferException>(() =>
            CallAsync(client, "save_file", files.AddFile(new byte[5000], "a", "application/octet-stream")));

        Assert.Contains(reason, error.Message);
        Assert.DoesNotContain(_httpLog, l => l.StartsWith("PUT", StringComparison.Ordinal));
    }

    private async Task StartServerAsync(bool useStore = true)
    {
        // A persisted key ring, as a server with more than one instance configures it.
        Builder.Services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(_staging, "keys")))
            .SetApplicationName("mcp-files-integration-tests");

        var mcp = Builder.Services
            .AddMcpServer()
            .WithHttpTransport()
            .WithFiles(options => options.MaxInlineBytes = 1024)
            .WithTools<FileTools>(serializerOptions: McpFiles.SerializerOptions);

        // As the docs do: the upload route below resolves the same store under its own type.
        if (useStore)
        {
            mcp.WithFileSystemUploadStore(_staging);
        }

        _app = Builder.Build();
        _app.Use(async (context, next) =>
        {
            var line = $"{context.Request.Method} {context.Request.Path}";
            if (context.Request.Method == "POST" && context.Request.Path == "/mcp")
            {
                context.Request.EnableBuffering();
                var body = await JsonNode.ParseAsync(context.Request.Body);
                context.Request.Body.Position = 0;
                line += " " + body?["method"]?.GetValue<string>();
            }

            lock (_httpLog)
            {
                _httpLog.Add(line);
            }

            await next(context);
        });
        _app.MapMcp("/mcp");
        if (useStore)
        {
            // As the docs do: a constant path, with the ticket in a header, so that it stays out of request logs.
            _app.MapPut("/mcp/files/uploads", async (HttpContext context, FileSystemMcpFileUploadStore uploads) =>
            {
                context.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = null;
                return Results.StatusCode(await uploads.ReceiveAsync(
                    context.Request.Headers[FileSystemMcpFileUploadStore.TicketHeaderName], context.Request.Body, context.Request.ContentLength, context.RequestAborted));
            });
        }

        _app.MapGet("/mcp/files/downloads/report", () => Results.Bytes(s_downloadBytes, "application/octet-stream"));
        await _app.StartAsync(TestContext.Current.CancellationToken);
    }

    private McpFilesClient NewFilesClient(Action<McpFilesClientOptions>? configure = null)
    {
        // The transfers reach the in-memory Kestrel too, through a handler that follows no redirects, keeps no cookies and uses no proxy.
        var options = new McpFilesClientOptions
        {
            ServerAddress = new Uri(McpAddress),
            HttpMessageHandler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectCallback = SocketsHttpHandler.ConnectCallback },
        };
        configure?.Invoke(options);
        return new McpFilesClient(options);
    }

    private async Task<McpClient> ConnectAsync(
        McpFilesClient? files, bool declareInlineOnly = false, Action<McpClientOptions>? configure = null)
    {
        // Filters registered after the files filter run inside it: they see its requests and the server's responses first.
        var options = TestMcpClient.CreateOptions();
        files?.Register(options);
        if (declareInlineOnly)
        {
            options.Capabilities = new ClientCapabilities { Extensions = new Dictionary<string, object> { [McpFiles.ExtensionId] = new JsonObject() } };
        }

        configure?.Invoke(options);

        var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(McpAddress) }, HttpClient, LoggerFactory);
        return await TestMcpClient.CreateAsync(transport, options, LoggerFactory, TestContext.Current.CancellationToken);
    }

    private static async Task<CallToolResult> CallAsync(McpClient client, string tool, FileInput file) =>
        await client.CallToolAsync(new CallToolRequestParams
        {
            Name = tool,
            Arguments = new Dictionary<string, JsonElement> { ["file"] = JsonSerializer.SerializeToElement(file, McpFilesJsonContext.Default.FileInput) },
        }, TestContext.Current.CancellationToken);

    private int CountMcpPosts(string method)
    {
        lock (_httpLog)
        {
            return _httpLog.Count(l => l == $"POST /mcp {method}");
        }
    }

    private static string Text(CallToolResult result) => Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;

    private static string Describe(byte[] bytes) => $"{bytes.Length}:{Convert.ToHexString(SHA256.HashData(bytes))}";

    [McpServerToolType]
    public sealed class FileTools
    {
        [McpServerTool(Name = "save_file"), Description("Stores a file.")]
        public static async Task<string> SaveFile(IMcpFile file, CancellationToken cancellationToken)
        {
            await using var stream = await file.OpenReadAsync(cancellationToken);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellationToken);
            return Describe(buffer.ToArray());
        }

        [McpServerTool(Name = "save_pdf")]
        public static string SavePdf([McpFile(Accept = ["application/pdf"], MaxSize = 100_000)] IMcpFile file) => $"saved {file.Name}";

        [McpServerTool(Name = "count_files")]
        public static async Task<string> CountFiles(IMcpFile[] files, CancellationToken cancellationToken)
        {
            long total = 0;
            foreach (var file in files)
            {
                await using var stream = await file.OpenReadAsync(cancellationToken);
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, cancellationToken);
                total += buffer.Length;
            }

            return $"{files.Length} files, {total} bytes";
        }

        [McpServerTool(Name = "export")]
        public static string Export(McpToolFiles files)
        {
            if (!files.ClientAcceptsDownloads)
            {
                return "download not accepted";
            }

            files.AddDownload(new DownloadTarget
            {
                Name = "report.bin",
                MimeType = "application/octet-stream",
                Size = s_downloadBytes.Length,
                Digest = new FileDigest { Value = McpFiles.Base64Url(SHA256.HashData(s_downloadBytes)) },
                Path = "/files/downloads/report",
            });
            return "exported report.bin";
        }
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(FileInput[]))]
internal sealed partial class FilesJson : System.Text.Json.Serialization.JsonSerializerContext;
