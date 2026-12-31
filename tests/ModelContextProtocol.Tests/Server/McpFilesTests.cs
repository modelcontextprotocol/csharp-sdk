using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Files;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.Text.Json;
using System.Text.Json.Nodes;
using static ModelContextProtocol.Tests.Server.McpFilesTestHelpers;

#pragma warning disable MCPEXP002, MCPEXP006

namespace ModelContextProtocol.Tests.Server;

/// <summary>
/// Files extension over an in-memory transport. Uploads go to <see cref="FileSystemMcpFileUploadStore"/> through an
/// <see cref="HttpMessageHandler"/>, so these tests also cover the .NET Standard build on .NET Framework.
/// </summary>
public sealed class McpFilesTests : McpFilesTestBase
{
    public McpFilesTests(ITestOutputHelper testOutputHelper) : base(testOutputHelper)
    {
        WithFiles(new FileSystemMcpFileUploadStore(Staging, DataProtection) { UploadUrl = UploadUrl })
            .WithTools<FileTools>(McpFiles.SerializerOptions)
            .WithTools([
                SchemaTool("schema_file", $$"""{ "type": "object", "properties": { "file": {{FileSchemaJson}} } }"""),
                SchemaTool("schema_files", $$"""{ "type": "object", "properties": { "file": { "type": "array", "items": {{FileSchemaJson}} } } }"""),
                SchemaTool("file_and_items", $$"""{ "type": "object", "properties": { "file": { "type": "array", "x-mcp-file": {}, "items": {{FileSchemaJson}} } } }"""),
                SchemaTool("nested_file", NestedFileSchema),
                SchemaTool("optional_file", OptionalFileSchema),
                SchemaTool("file_or_files", FileOrFilesSchema),
                SchemaTool("file_or_link", FileOrLinkSchema)]);
        WithTasks();

        // Inside the files filter: refuses one tool after the upload, as the Tasks filter does for a missing opt-in.
        McpServerBuilder.Services.Configure<McpServerOptions>(options =>
            options.Filters.Request.CallToolWithAlternateFilters.Add((request, next, cancellationToken) =>
                request.Params?.Name == "refused_file"
                    ? throw new McpProtocolException("Refused.", McpErrorCode.InvalidRequest)
                    : next(request, cancellationToken)));
        StartServer();
    }

    [Theory]
    [InlineData(50, 0)]
    [InlineData(5000, 1)]
    public async Task File_ReachesTheTool(int size, int expectedTransfers)
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        var bytes = RandomBytes(size);

        var result = await client.CallToolAsync(Call("save_file", files.AddFile(bytes, "data.bin", "application/octet-stream")), TestContext.Current.CancellationToken);

        Assert.Equal(Describe(bytes), Text(result));
        Assert.Equal(expectedTransfers, Transfers.Count);
    }

    [Fact]
    public async Task ChangedBytes_FailTheDigestCheck()
    {
        using var files = NewFilesClient(corrupt: true);
        await using var client = await CreateClientAsync(files);

        var result = await client.CallToolAsync(Call("save_file", files.AddFile(new byte[5000], "data.bin", "application/octet-stream")), TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("digest", Text(result));
    }

    [Fact]
    public async Task TaskResult_FromTasksGet_HasItsDownloadTargetsRemoved_AndHandedToTheHandler()
    {
        var offered = new List<McpFileDownloadContext>();
        using var files = NewFilesClient(options => options.DownloadHandler = (context, _) => { offered.Add(context); return default; });
        await using var client = await CreateClientAsync(files);

        var created = await client.CallToolAsTaskAsync(new CallToolRequestParams { Name = "offer_download" }, TestContext.Current.CancellationToken);
        Assert.True(created.IsTask);

        var task = Assert.IsType<CompletedTaskResult>(await WaitForTaskAsync(client, created.TaskCreated!.TaskId));
        var result = ToolResult(task);
        Assert.Equal("offered", Text(result));
        Assert.Null(result.Meta?[McpFiles.ExtensionId]); // the target never reaches the caller
        Assert.DoesNotContain("sig=secret", task.Result.GetRawText());

        var context = Assert.Single(offered);
        Assert.Null(context.ToolName); // a task result does not name its tool
        Assert.Equal("report.txt", Assert.Single(context.Downloads).Name);
    }

    [Fact]
    public async Task CompletedTask_PolledAgain_OffersItsDownloadsOnlyOnce()
    {
        var offered = 0;
        using var files = NewFilesClient(options => options.DownloadHandler = (_, _) => { Interlocked.Increment(ref offered); return default; });
        await using var client = await CreateClientAsync(files);

        var created = await client.CallToolAsTaskAsync(new CallToolRequestParams { Name = "offer_download" }, TestContext.Current.CancellationToken);
        Assert.IsType<CompletedTaskResult>(await WaitForTaskAsync(client, created.TaskCreated!.TaskId));

        // Reading the result again repeats it, targets included: the handler must not run again, and the targets must
        // still not reach the caller.
        for (var i = 0; i < 2; i++)
        {
            var again = Assert.IsType<CompletedTaskResult>(await client.GetTaskAsync(created.TaskCreated.TaskId, TestContext.Current.CancellationToken));
            Assert.DoesNotContain("sig=secret", again.Result.GetRawText());
        }

        Assert.Equal(1, offered);
    }

    [Fact]
    public async Task CompletedTask_WhoseDownloadHandlerFailed_IsOfferedAgainOnTheNextTasksGet()
    {
        var offered = 0;
        using var files = NewFilesClient(options => options.DownloadHandler = (_, _) => Interlocked.Increment(ref offered) == 1
            ? throw new IOException("The disk is full.")
            : default);
        await using var client = await CreateClientAsync(files);

        var created = await client.CallToolAsTaskAsync(new CallToolRequestParams { Name = "offer_download" }, TestContext.Current.CancellationToken);

        // The tasks/get that first sees the completed task fails with the handler's exception.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(Utils.TestConstants.DefaultTimeout);
        while (true)
        {
            try
            {
                Assert.IsNotType<CompletedTaskResult>(await client.GetTaskAsync(created.TaskCreated!.TaskId, timeout.Token));
                await Task.Delay(10, timeout.Token);
            }
            catch (IOException)
            {
                break;
            }
        }

        Assert.IsType<CompletedTaskResult>(await client.GetTaskAsync(created.TaskCreated!.TaskId, TestContext.Current.CancellationToken));
        Assert.IsType<CompletedTaskResult>(await client.GetTaskAsync(created.TaskCreated.TaskId, TestContext.Current.CancellationToken));
        Assert.Equal(2, offered); // once failed, once succeeded, then no more
    }

    [Fact]
    public async Task ToolThatAsksForInput_AfterAnUpload_SeesOnlyItsOwnRequestState()
    {
        using var files = NewFilesClient();
        var options = new McpClientOptions();
        options.Handlers.ElicitationHandler = (_, _) => new ValueTask<ElicitResult>(new ElicitResult { Action = "accept" });
        await using var client = await CreateClientAsync(files, options);
        var bytes = RandomBytes(5000);

        var result = await client.CallToolAsync(Call("ask_file", files.AddFile(bytes, "data.bin", "application/octet-stream")), TestContext.Current.CancellationToken);

        Assert.Equal("accept " + Describe(bytes), Text(result));
        Assert.Equal([null, "asked"], Probe.RequestStates); // never the files extension's own requestState
        Assert.Single(Transfers); // no second upload request
        Assert.Empty(StagedFiles());
    }

    [Fact]
    public async Task RetryArguments_AreComparedByValue()
    {
        using var files = NewFilesClient();
        var options = new McpClientOptions();
        files.Register(options);

        // Inside the files filter: respell the retry's arguments without changing their values.
        options.RequestFilters.Add(next => (client, request, cancellationToken) =>
        {
            if (request.Params?["requestState"] is not null && request.Params["arguments"] is JsonObject arguments)
            {
                arguments["n"] = JsonNode.Parse("10e-1");
                arguments["huge"] = JsonNode.Parse("1.0e400");
                arguments["text"] = JsonNode.Parse("\"\\u0041\"");
            }

            return next(client, request, cancellationToken);
        });
        await using var client = await CreateMcpClientForServer(options);
        var bytes = RandomBytes(5000);

        var call = Call("save_file", files.AddFile(bytes, "data.bin", "application/octet-stream"));
        call.Arguments!["n"] = JsonDocument.Parse("1").RootElement;
        call.Arguments["huge"] = JsonDocument.Parse("1e400").RootElement;
        call.Arguments["text"] = JsonDocument.Parse("\"A\"").RootElement;
        call.Arguments["giant"] = JsonDocument.Parse("1e99999999999999999999").RootElement; // hashed as spelled

        var result = await client.CallToolAsync(call, TestContext.Current.CancellationToken);

        Assert.Equal(Describe(bytes), Text(result));
    }

    [Fact]
    public async Task ChangedRetryArguments_AreRejected()
    {
        using var files = NewFilesClient();
        var options = new McpClientOptions();
        files.Register(options);
        options.RequestFilters.Add(next => (client, request, cancellationToken) =>
        {
            if (request.Params?["requestState"] is not null && request.Params["arguments"] is JsonObject arguments)
            {
                arguments["n"] = 2;
            }

            return next(client, request, cancellationToken);
        });
        await using var client = await CreateMcpClientForServer(options);

        var call = Call("save_file", files.AddFile(new byte[5000], "data.bin", "application/octet-stream"));
        call.Arguments!["n"] = JsonDocument.Parse("1").RootElement;
        var error = await Assert.ThrowsAsync<McpProtocolException>(() => client.CallToolAsync(call, TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(McpErrorCode.InvalidParams, error.ErrorCode);
    }

    [Fact]
    public async Task StagedBytes_AreDeleted_WhenALaterFilterRefusesTheCall()
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var error = await Assert.ThrowsAsync<McpProtocolException>(() =>
            client.CallToolAsync(Call("refused_file", files.AddFile(new byte[5000], "data.bin", "application/octet-stream")), TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(McpErrorCode.InvalidRequest, error.ErrorCode);
        Assert.Single(Transfers);
        Assert.Empty(StagedFiles());
    }

    [Fact]
    public async Task RequiredDigest_IsEnforced_ForInlineData()
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        var schema = tools.Single(t => t.Name == "save_signed").ProtocolTool.InputSchema.GetProperty("properties").GetProperty("file");
        Assert.Contains("digest", schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()));

        var withoutDigest = new FileInput { Id = "f", MimeType = "text/plain", Size = 2, Data = Convert.ToBase64String("hi"u8.ToArray()) };
        var result = await client.CallToolAsync(Call("save_signed", withoutDigest), TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("needs a digest", Text(result));
    }

    [Theory]
    [InlineData("""{"id":"f","mimeType":"application/octet-stream","size":3,"data":""}""", "has 0 bytes of data but declares size 3")]
    [InlineData("""{"id":"f","mimeType":"application/octet-stream","size":3,"data":"aGk="}""", "has 2 bytes of data but declares size 3")]
    [InlineData("""{"id":"f","mimeType":"application/octet-stream","size":2,"data":"aGk=","digest":{"algorithm":"sha-256","value":"47DEQpj8HBSa-_TImW-5JCeuQeRkm5NMpJWZG3hSuFU"}}""", "does not match its data")]
    [InlineData("""{"id":"f","mimeType":"application/octet-stream","size":0,"digest":{"algorithm":"sha-256","value":"j0NDRmSPa5bfid2pAcUXaxCm2Dlh3TwayItZstwyeqQ"}}""", "does not match an empty file")]
    [InlineData("""{"id":"f","mimeType":"application/octet-stream","size":2,"data":"aGk=","digest":"j0NDRmSPa5bfid2pAcUXaxCm2Dlh3TwayItZstwyeqQ"}""", "must be {")]
    [InlineData("""{"id":"f","mimeType":"application/octet-stream","size":2,"data":"aGk=","digest":{"algorithm":"sha-512","value":"j0NDRmSPa5bfid2pAcUXaxCm2Dlh3TwayItZstwyeqQ"}}""", "must be {")]
    [InlineData("""{"id":"f","mimeType":"application/octet-stream","size":2,"data":"aGk=","digest":{"algorithm":"sha-256"}}""", "must be {")]
    [InlineData("""{"id":"f","mimeType":"application/octet-stream","size":2,"data":"aGk=","digest":{"algorithm":"sha-256","value":42}}""", "must be {")]
    public async Task FileArgument_ThatFailsItsChecks_FailsTheCall_WithoutAnUpload(string file, string error)
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var result = await client.CallToolAsync(Call("save_file", file), TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains(error, Text(result));
        Assert.Empty(Transfers);
    }

    [Fact]
    public async Task InlineData_WithAMatchingDigest_ReachesTheTool()
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var empty = await client.CallToolAsync(Call("save_file", """{"id":"e","mimeType":"application/octet-stream","size":0,"digest":{"algorithm":"sha-256","value":"47DEQpj8HBSa-_TImW-5JCeuQeRkm5NMpJWZG3hSuFU"}}"""), TestContext.Current.CancellationToken);
        var hi = await client.CallToolAsync(Call("save_file", """{"id":"f","mimeType":"application/octet-stream","size":2,"data":"aGk=","digest":{"algorithm":"sha-256","value":"j0NDRmSPa5bfid2pAcUXaxCm2Dlh3TwayItZstwyeqQ"}}"""), TestContext.Current.CancellationToken);

        Assert.Equal(Describe([]), Text(empty));
        Assert.Equal(Describe("hi"u8.ToArray()), Text(hi));
    }

    [Theory]
    [InlineData("image/png", "x.png", "plain text", true)]
    [InlineData("text/plain", "x.txt", "plain text", false)]
    [InlineData("image/png", "x.txt", "\u0089PNG\r\n\u001a\n", false)]
    public async Task Content_IsSniffed_AgainstTheDeclaredType(string mimeType, string name, string content, bool isError)
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var bytes = content.Select(c => (byte)c).ToArray();
        var result = await client.CallToolAsync(Call("save_image_or_text", files.AddFile(bytes, name, mimeType)), TestContext.Current.CancellationToken);

        Assert.Equal(isError, result.IsError is true);
    }

    [Fact]
    public async Task FilesRequestState_OnAToolWithoutFiles_IsRejected()
    {
        using var files = NewFilesClient();
        var options = new McpClientOptions();
        files.Register(options);

        // Inside the files filter: send the retry, with the upload request's requestState, to another tool.
        options.RequestFilters.Add(next => (client, request, cancellationToken) =>
        {
            if (request.Params?["requestState"] is not null && request.Params is JsonObject parameters)
            {
                parameters["name"] = "plain";
                parameters["arguments"] = new JsonObject();
            }

            return next(client, request, cancellationToken);
        });
        await using var client = await CreateMcpClientForServer(options);

        var error = await Assert.ThrowsAsync<McpProtocolException>(() =>
            client.CallToolAsync(Call("save_file", files.AddFile(new byte[5000], "data.bin", "application/octet-stream")), TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(McpErrorCode.InvalidParams, error.ErrorCode);
    }

    [Fact]
    public async Task BytesThatDidNotArrive_FailTheCall_WithoutRunningTheTool()
    {
        using var files = NewFilesClient(discard: true);
        await using var client = await CreateClientAsync(files);

        var result = await client.CallToolAsync(Call("save_file", files.AddFile(new byte[5000], "data.bin", "application/octet-stream")), TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("have not arrived", Text(result));
    }

    [Theory]
    [InlineData("application/x-anything", "data.bin")]
    [InlineData("image/png", "x.png")] // the content is not a PNG: not sniffed
    public async Task AcceptAnyType_AcceptsEveryFile_WithoutSniffingTheContent(string mimeType, string name)
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        var bytes = "not a png"u8.ToArray();

        var result = await client.CallToolAsync(Call("save_any", files.AddFile(bytes, name, mimeType)), TestContext.Current.CancellationToken);

        Assert.Equal(Describe(bytes), Text(result));
    }

    [Theory]
    [InlineData(50)]
    [InlineData(5000)]
    public async Task SchemaTool_WithATopLevelFile_ChecksAndUploadsTheFile(int size)
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        var bytes = RandomBytes(size);

        var result = await client.CallToolAsync(Call("schema_file", files.AddFile(bytes, "data.bin", "application/octet-stream")), TestContext.Current.CancellationToken);

        Assert.Equal(Describe(bytes), Text(result));
        Assert.Equal(size > 100 ? 1 : 0, Transfers.Count);
    }

    [Fact]
    public async Task SchemaTool_WithFilesInItems_TakesAnArrayOfFiles()
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        var first = RandomBytes(20);
        var second = RandomBytes(30);

        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = "schema_files",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["file"] = JsonSerializer.SerializeToElement(
                    new[] { files.AddFile(first, "a.bin", "application/octet-stream"), files.AddFile(second, "b.bin", "application/octet-stream") },
                    McpFilesJsonContext.Default.FileInputArray),
            },
        }, TestContext.Current.CancellationToken);

        Assert.Equal(Describe(first) + "," + Describe(second), Text(result));
    }

    [Theory]
    [InlineData("optional_file")]
    [InlineData("file_or_files")]
    [InlineData("file_or_link")]
    public async Task SchemaTool_WithAFileInAUnion_IsUnsupported(string tool)
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        // The server refuses every call without running the tool, even one that takes another branch.
        var refused = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = tool,
            Arguments = new Dictionary<string, JsonElement> { ["file"] = JsonDocument.Parse("\"no file\"").RootElement },
        }, TestContext.Current.CancellationToken);
        Assert.True(refused.IsError);
        Assert.Contains("did not run", Text(refused));

        // The client does not fill an added file there, so the call fails before anything is sent.
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.CallToolAsync(Call(tool, files.AddFile(new byte[50], "a.bin", "application/octet-stream")), TestContext.Current.CancellationToken).AsTask());
        Assert.Contains(McpFiles.SchemaKeyword, error.Message);
        Assert.Empty(Transfers);
    }

    [Fact]
    public async Task SchemaTool_WithTheKeywordOnAPropertyAndItsItems_IsUnsupported()
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        // The client fills the top-level position; the server refuses the call without running the tool.
        var refused = await client.CallToolAsync(Call("file_and_items", files.AddFile(new byte[50], "a.bin", "application/octet-stream")), TestContext.Current.CancellationToken);

        Assert.True(refused.IsError);
        Assert.Contains("did not run", Text(refused));
    }

    [Theory]
    [InlineData("""{"id":"a","mimeType":"image/png","size":8,"data":"iVBORw0KGgo=","ID":"b","MIMETYPE":"text/html"}""")]
    [InlineData("""{"id":"a","mimeType":"image/png","size":8,"data":"iVBORw0KGgo=","DATA":"PHNjcmlwdD4="}""")]
    [InlineData("""{"id":"a","mimeType":"image/png","size":8,"data":"iVBORw0KGgo=","digest":{"algorithm":"sha-256","value":"x","Value":"y"}}""")]
    public async Task FileMembers_InAnotherLetterCase_FailTheCall(string image)
    {
        // The tool binds FileInput without regard to case: a member the filter did not read must not reach it.
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = "pair",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["image"] = JsonDocument.Parse(image).RootElement,
                ["other"] = JsonDocument.Parse("""{"id":"b","mimeType":"text/html","size":8,"data":"PHNjcmlwdD4="}""").RootElement,
            },
        }, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("misspelled member", Text(result));
    }

    [Fact]
    public async Task EmptyFile_OfATypeWithASignature_FailsTheSniff()
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var result = await client.CallToolAsync(Call("save_image_or_text", new FileInput { Id = "f", MimeType = "image/png", Size = 0 }), TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("does not match its declared type", Text(result));
    }

    [Fact]
    public async Task RequestState_DoesNotRevealItsPayload()
    {
        using var files = NewFilesClient();
        var options = new McpClientOptions();
        files.Register(options);

        // Outside the files filter: the upload request as the client receives it.
        string? requestState = null;
        options.RequestFilters.Insert(0, next => async (client, request, cancellationToken) =>
        {
            var response = await next(client, request, cancellationToken);
            requestState ??= response.Result?["requestState"]?.GetValue<string>();
            return response;
        });
        await using var client = await CreateMcpClientForServer(options);

        await client.CallToolAsync(Call("save_file", files.AddFile(new byte[5000], "data.bin", "application/octet-stream")), TestContext.Current.CancellationToken);

        Assert.NotNull(requestState);
        Assert.StartsWith("mcpf1.", requestState);
        var body = requestState.Substring("mcpf1.".Length).Replace('-', '+').Replace('_', '/');
        var bytes = Convert.FromBase64String(body.PadRight(body.Length + (4 - body.Length % 4) % 4, '='));
        Assert.DoesNotContain("save_file", System.Text.Encoding.UTF8.GetString(bytes)); // the tool name it binds is encrypted
    }

    [Fact]
    public async Task FailedRetry_ConsumesTheRequestState()
    {
        using var files = NewFilesClient(discard: true);
        var options = new McpClientOptions();
        files.Register(options);

        // Inside the files filter: once the retry has failed, send the same retry again.
        Exception? resent = null;
        options.RequestFilters.Add(next => async (client, request, cancellationToken) =>
        {
            var response = await next(client, request, cancellationToken);
            if (request.Params?["requestState"] is not null && resent is null)
            {
                var again = new JsonRpcRequest { Method = request.Method, Params = request.Params.DeepClone(), Context = request.Context };
                resent = await Record.ExceptionAsync(() => next(client, again, cancellationToken).AsTask());
            }

            return response;
        });
        await using var client = await CreateMcpClientForServer(options);

        var result = await client.CallToolAsync(Call("save_file", files.AddFile(new byte[5000], "data.bin", "application/octet-stream")), TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(McpErrorCode.InvalidParams, Assert.IsType<McpProtocolException>(resent).ErrorCode);
    }

    [Fact]
    public async Task SchemaTool_AdvertisesTheServersMaxFileSize()
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        var file = tools.Single(t => t.Name == "schema_file").ProtocolTool.InputSchema.GetProperty("properties").GetProperty("file");

        Assert.Equal(new McpFilesServerOptions().MaxFileSize, file.GetProperty(McpFiles.SchemaKeyword).GetProperty("maxSize").GetInt64());
    }

    [Theory]
    [InlineData("""{"maxSize":5.0}""", "at most 5")]
    [InlineData("""{"maxSize":5e0}""", "at most 5")]
    [InlineData("""{"maxSize":5.5}""", "cannot read")]
    [InlineData("""{"maxSize":"5"}""", "cannot read")]
    [InlineData("""{"maxSize":0}""", "cannot read")]
    [InlineData("""{"maxSize":-1}""", "cannot read")]
    [InlineData("""{"maxSize":null}""", "cannot read")]
    [InlineData("""{"maxSize":1e40}""", "cannot read")]
    [InlineData("""{"accept":"image/png"}""", "cannot read")]
    [InlineData("""{"accept":["image/png",1]}""", "cannot read")]
    [InlineData("""{"accept":["image/png"]}""", "not an accepted type")]
    public async Task SchemaTool_LimitsApply_InAnySpelling_AndUnreadableOnesFailClosed(string keyword, string error)
    {
        var tools = ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<McpServerOptions>>().Value.ToolCollection!;
        tools.Add(SchemaTool("limited", FileOnlySchema.Replace("\"x-mcp-file\": {}", "\"x-mcp-file\": " + keyword)));
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var result = await client.CallToolAsync(Call("limited", files.AddFile(new byte[50], "a.bin", "application/octet-stream")), TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains(error, Text(result));
    }

    [Fact]
    public async Task SchemaTool_WithAFileWhereTheServerCannotFindIt_DoesNotRun()
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = "nested_file",
            Arguments = new Dictionary<string, JsonElement> { ["wrapper"] = JsonDocument.Parse("""{"file":{"id":"f","mimeType":"text/plain","size":2,"data":"aGk="}}""").RootElement },
        }, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("did not run", Text(result));
    }

    private const string OptionalFileSchema = """
        {
          "type": "object",
          "properties": {
            "file": {
              "anyOf": [
                {
                  "type": "object",
                  "x-mcp-file": {},
                  "properties": { "id": { "type": "string" }, "mimeType": { "type": "string" }, "size": { "type": "integer" }, "data": { "type": "string" } },
                  "required": ["id", "mimeType", "size"]
                },
                { "type": "string" }
              ]
            }
          }
        }
        """;

    private const string FileSchemaJson = """
        {
          "type": "object",
          "x-mcp-file": {},
          "properties": { "id": { "type": "string" }, "mimeType": { "type": "string" }, "size": { "type": "integer" }, "data": { "type": "string" } },
          "required": ["id", "mimeType", "size"]
        }
        """;

    private const string FileOnlySchema = $$"""
        { "type": "object", "properties": { "file": {{FileSchemaJson}} } }
        """;

    private const string FileOrFilesSchema = $$"""
        { "type": "object", "properties": { "file": { "anyOf": [ {{FileSchemaJson}}, { "type": "array", "items": {{FileSchemaJson}} } ] } } }
        """;

    private const string FileOrLinkSchema = $$"""
        { "type": "object", "properties": { "file": { "anyOf": [ {{FileSchemaJson}}, { "type": "object", "properties": { "url": { "type": "string" } } } ] } } }
        """;

    private const string NestedFileSchema = """
        {
          "type": "object",
          "properties": {
            "wrapper": {
              "type": "object",
              "properties": { "file": { "type": "object", "x-mcp-file": {} } }
            }
          }
        }
        """;

    /// <summary>A tool not built from a method with <see cref="FileInput"/> parameters: only its schema marks the file.</summary>
    private static McpServerTool SchemaTool(string name, string schema)
    {
        var tool = McpServerTool.Create(
            async (RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken) =>
            {
                var files = context.Services!.GetRequiredService<McpToolFiles>();
                var value = context.Params!.Arguments!["file"];
                var inputs = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToList() : [value];

                var descriptions = new List<string>();
                foreach (var input in inputs)
                {
                    descriptions.Add(await McpFilesTestTools.SaveInput(input.Deserialize(McpFilesJsonContext.Default.FileInput)!, files, cancellationToken));
                }

                return string.Join(",", descriptions);
            },
            new() { Name = name });
        tool.ProtocolTool.InputSchema = JsonDocument.Parse(schema).RootElement.Clone();
        return tool;
    }

    [McpServerToolType]
    public sealed class FileTools
    {
        [McpServerTool(Name = "offer_download")]
        public static string OfferDownload(McpToolFiles files)
        {
            files.AddDownload(new DownloadTarget { Name = "report.txt", MimeType = "text/plain", Size = 5, Url = UploadOrigin + "/downloads/report.txt?sig=secret" });
            return "offered";
        }

        [McpServerTool(Name = "save_any")]
        public static Task<string> SaveAny([McpFile(Accept = ["*/*"])] IMcpFile file, CancellationToken cancellationToken) =>
            McpFilesTestTools.SaveFile(file, cancellationToken);

        [McpServerTool(Name = "refused_file")]
        public static string RefusedFile(IMcpFile file) => "unreachable";

        [McpServerTool(Name = "save_signed")]
        public static Task<string> SaveSigned([McpFile(RequireDigest = true)] IMcpFile file, CancellationToken cancellationToken) =>
            McpFilesTestTools.SaveFile(file, cancellationToken);

        [McpServerTool(Name = "pair")]
        public static async Task<string> Pair(
            [McpFile(Accept = ["image/png"], MaxSize = 16)] IMcpFile image, IMcpFile other, CancellationToken cancellationToken) =>
            image.Id + "|" + image.MimeType + "|" + await McpFilesTestTools.SaveFile(image, cancellationToken);

        [McpServerTool(Name = "save_image_or_text")]
        public static Task<string> SaveImageOrText([McpFile(Accept = ["image/png", "text/plain"])] IMcpFile file, CancellationToken cancellationToken) =>
            McpFilesTestTools.SaveFile(file, cancellationToken);
    }
}
