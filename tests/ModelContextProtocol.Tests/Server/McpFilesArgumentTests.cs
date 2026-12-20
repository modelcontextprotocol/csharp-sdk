using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Files;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using static ModelContextProtocol.Tests.Server.McpFilesTestHelpers;

#pragma warning disable MCPEXP002, MCPEXP006

namespace ModelContextProtocol.Tests.Server;

/// <summary>
/// Tools that take <see cref="IMcpFile"/> instead of <see cref="FileInput"/> and <see cref="McpToolFiles"/>: the
/// same schema and checks, and the argument opens the confirmed bytes itself.
/// </summary>
public sealed class McpFilesArgumentTests : McpFilesTestBase
{
    public McpFilesArgumentTests(ITestOutputHelper testOutputHelper) : base(testOutputHelper)
    {
        WithFiles(new FileSystemMcpFileUploadStore(Staging, DataProtection) { UploadUrl = UploadUrl })
            .WithTools<ArgumentTools>(ToolSerializerOptions);
        WithTasks();
        StartServer();
    }

    [Fact]
    public async Task Argument_ExposesTheMetadata_AndASafeName()
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        var file = files.AddFile(RandomBytes(50), "../reports/q4?.csv", "text/csv");

        var result = await client.CallToolAsync(Call("describe_argument", file), TestContext.Current.CancellationToken);

        Assert.Equal($"{file.Id}|../reports/q4?.csv|q4.csv|text/csv|50|{file.Digest!.Value}", Text(result));
    }

    [Theory]
    [InlineData("read_array")]
    [InlineData("read_list")]
    public async Task Arguments_InAnArray_OpenTheirOwnBytes(string tool)
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        var small = RandomBytes(50);
        var large = RandomBytes(5000);
        FileInput[] inputs = [files.AddFile(small, "small.bin", "application/octet-stream"), files.AddFile(large, "large.bin", "application/octet-stream")];

        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = tool,
            Arguments = new Dictionary<string, JsonElement> { ["files"] = JsonSerializer.SerializeToElement(inputs, McpFilesJsonContext.Default.FileInputArray) },
        }, TestContext.Current.CancellationToken);

        Assert.Equal(Describe(small) + "," + Describe(large), Text(result));
        Assert.Single(Transfers);
    }

    [Fact]
    public async Task Arguments_TellWhetherTheyArrivedInline()
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        FileInput[] inputs = [files.AddFile(RandomBytes(50), "small.bin", "application/octet-stream"), files.AddFile(RandomBytes(5000), "large.bin", "application/octet-stream")];

        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = "inline_flags",
            Arguments = new Dictionary<string, JsonElement> { ["files"] = JsonSerializer.SerializeToElement(inputs, McpFilesJsonContext.Default.FileInputArray) },
        }, TestContext.Current.CancellationToken);

        Assert.Equal("True,False", Text(result));
        Assert.Single(Transfers);
    }

    [Fact]
    public async Task Argument_GetsTheSameSchema_AsAFileInput()
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        var argument = tools.Single(t => t.Name == "restricted_argument").ProtocolTool.InputSchema.GetProperty("properties").GetProperty("file");
        var input = tools.Single(t => t.Name == "restricted_input").ProtocolTool.InputSchema.GetProperty("properties").GetProperty("file");
        Assert.Equal(input.GetRawText(), argument.GetRawText());
        Assert.Equal(Required("restricted_input"), Required("restricted_argument"));
        Assert.Equal("""{"accept":["text/csv"],"maxSize":100}""", argument.GetProperty(McpFiles.SchemaKeyword).GetRawText());

        var array = tools.Single(t => t.Name == "read_array").ProtocolTool.InputSchema.GetProperty("properties").GetProperty("files");
        Assert.Equal("array", array.GetProperty("type").GetString());
        Assert.True(array.GetProperty("items").TryGetProperty(McpFiles.SchemaKeyword, out _));

        Assert.Equal("The report to import.", tools.Single(t => t.Name == "described_argument").ProtocolTool.InputSchema.GetProperty("properties").GetProperty("file").GetProperty("description").GetString());

        string Required(string tool) => tools.Single(t => t.Name == tool).ProtocolTool.InputSchema.GetProperty("required").GetRawText();
    }

    [Theory]
    [InlineData("application/pdf", 50, "is not an accepted type: text/csv")]
    [InlineData("text/csv", 500, "the tool accepts at most 100")]
    public async Task Restrictions_OfTheAttribute_AreChecked_BeforeTheToolRuns(string mimeType, int size, string error)
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var result = await client.CallToolAsync(Call("restricted_argument", files.AddFile(new byte[size], "a", mimeType)), TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains(error, Text(result));
        Assert.Empty(Transfers);
    }

    [Theory]
    [InlineData("read_argument", 50)]
    [InlineData("read_argument", 5000)]
    [InlineData("read_input", 50)]
    [InlineData("read_input", 5000)]
    public async Task Argument_OrFileInput_OpensTheConfirmedBytes(string tool, int size)
    {
        // read_input takes a FileInput and opens it through McpToolFiles, the way for tools not created from a method.
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        var bytes = RandomBytes(size);

        var result = await client.CallToolAsync(Call(tool, files.AddFile(bytes, "a.bin", "application/octet-stream")), TestContext.Current.CancellationToken);

        Assert.Equal(Describe(bytes), Text(result));
        Assert.Equal(size > 100 ? 1 : 0, Transfers.Count);
    }

    [Theory]
    [InlineData("read_argument")]
    [InlineData("read_input")]
    public async Task Argument_OrFileInput_OpensTheConfirmedBytes_WhenATaskRunsTheTool(string tool)
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        var bytes = RandomBytes(5000);

        var created = await client.CallToolAsTaskAsync(Call(tool, files.AddFile(bytes, "a.bin", "application/octet-stream")), TestContext.Current.CancellationToken);
        Assert.True(created.IsTask);

        var completed = Assert.IsType<CompletedTaskResult>(await WaitForTaskAsync(client, created.TaskCreated!.TaskId));
        Assert.Equal(Describe(bytes), Text(ToolResult(completed)));
        Assert.Empty(StagedFiles());
    }

    [Fact]
    public async Task Argument_AndToolFiles_WorkInOneTool()
    {
        // A tool that reads a file and offers a download takes both.
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        var bytes = RandomBytes(5000);

        var result = await client.CallToolAsync(Call("read_and_check_downloads", files.AddFile(bytes, "a.bin", "application/octet-stream")), TestContext.Current.CancellationToken);

        Assert.Equal(Describe(bytes) + "|downloads: False", Text(result));
    }

    [Theory]
    [InlineData("nested_argument", """{"wrapper":{"file":{"id":"f","mimeType":"text/plain","size":2,"data":"aGk="}}}""")]
    [InlineData("dictionary_argument", """{"files":{"a":{"id":"f","mimeType":"text/plain","size":2,"data":"aGk="}}}""")]
    public async Task Argument_NestedInAnObject_IsRefused_AndTheToolDoesNotRun(string tool, string arguments)
    {
        // The server checks only top-level file arguments; a nested IMcpFile has no checked file to bind to.
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = tool,
            Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arguments, ToolSerializerOptions),
        }, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.False(Probe.Started.Task.IsCompleted);
        AssertRefusedBinding();
    }

    [Fact]
    public async Task Argument_NestedInAnObject_CannotBorrowACheckedFile_WithOtherMetadata()
    {
        // The nested file reuses the id of the checked top-level file but claims another type and size. (The files client
        // refuses to send one of its own files nested, so both are written by hand.)
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        var file = new FileInput { Id = "f", MimeType = "text/csv", Size = 2, Data = "aGk=" };
        var nested = new FileInput { Id = "f", MimeType = "text/html", Size = 3 };

        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = "borrowing_argument",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["file"] = JsonSerializer.SerializeToElement(file, McpFilesJsonContext.Default.FileInput),
                ["wrapper"] = JsonSerializer.SerializeToElement(new { file = nested }, ToolSerializerOptions),
            },
        }, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.False(Probe.Started.Task.IsCompleted);
        AssertRefusedBinding();
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"file":null}""")]
    public async Task OptionalArgument_LeftOut_IsNull(string arguments)
    {
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);

        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = "optional_argument",
            Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arguments, ToolSerializerOptions),
        }, TestContext.Current.CancellationToken);

        Assert.Equal("none", Text(result));
    }

    [Fact]
    public async Task Argument_IsWritten_WithoutItsData()
    {
        // The tool serializes the bound file, as a log of its arguments would; the inline bytes stay out.
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        var file = files.AddFile(RandomBytes(50), "a.bin", "application/octet-stream");

        var result = await client.CallToolAsync(Call("write_argument", file), TestContext.Current.CancellationToken);

        Assert.Empty(Transfers); // sent inline

        Assert.Equal(
            JsonSerializer.Serialize(new FileInput { Id = file.Id, Name = file.Name, MimeType = file.MimeType, Size = file.Size, Digest = file.Digest }, McpFilesJsonContext.Default.FileInput),
            Text(result));
    }

    [Fact]
    public async Task Argument_InAContextCapturedDuringTheCall_DoesNotBindAfterIt()
    {
        // A timer or background loop started while the tool runs captures its execution context.
        using var files = NewFilesClient();
        await using var client = await CreateClientAsync(files);
        var file = files.AddFile(RandomBytes(50), "a.bin", "application/octet-stream");

        var result = await client.CallToolAsync(Call("capture_context", file), TestContext.Current.CancellationToken);
        Assert.Equal(file.Id, Text(result));

        var json = JsonSerializer.Serialize(file, McpFilesJsonContext.Default.FileInput);
        Exception? error = null;
        ExecutionContext.Run(Probe.Captured!, _ =>
            error = Record.Exception(() => JsonSerializer.Deserialize(json, McpFilesJsonContext.Default.IMcpFile)), null);
        Assert.IsType<JsonException>(error);
    }

    [Fact]
    public void Argument_OutsideACall_DoesNotBind()
    {
        var error = Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize("""{"id":"f1","mimeType":"text/plain","size":1,"data":"YQ"}""", McpFilesJsonContext.Default.IMcpFile));

        Assert.Contains("f1", error.Message);
    }

    [Fact]
    public void OtherImplementation_IsWritten_AsItsMetadata()
    {
        IMcpFile file = new TestFile();

        Assert.Equal("""{"id":"f1","name":"a.txt","mimeType":"text/plain","size":3}""", JsonSerializer.Serialize(file, McpFilesJsonContext.Default.IMcpFile));
    }

    private static readonly JsonSerializerOptions ToolSerializerOptions = new(McpFiles.SerializerOptions)
    {
        TypeInfoResolver = JsonTypeInfoResolver.Combine(McpFiles.SerializerOptions.TypeInfoResolver, new DefaultJsonTypeInfoResolver()),
    };

    /// <summary>An <see cref="IMcpFile"/> as a test of a tool might implement it.</summary>
    private sealed class TestFile : IMcpFile
    {
        public string Id => "f1";
        public string? Name => "a.txt";
        public string SafeName => "a.txt";
        public string MimeType => "text/plain";
        public long Size => 3;
        public FileDigest? Digest => null;
        public bool IsInline => true;
        public ValueTask<Stream> OpenReadAsync(CancellationToken cancellationToken = default) => new(new MemoryStream([1, 2, 3]));
    }

    public sealed class Wrapper
    {
        public IMcpFile? File { get; set; }
    }

    [McpServerToolType]
    public sealed class ArgumentTools
    {
        [McpServerTool(Name = "read_argument")]
        public static Task<string> ReadArgument(IMcpFile file, CancellationToken cancellationToken) => McpFilesTestTools.SaveFile(file, cancellationToken);

        [McpServerTool(Name = "read_input")]
        public static Task<string> ReadInput(FileInput file, McpToolFiles files, CancellationToken cancellationToken) =>
            McpFilesTestTools.SaveInput(file, files, cancellationToken);

        [McpServerTool(Name = "capture_context")]
        public static string CaptureContext(IMcpFile file, ToolProbe probe)
        {
            probe.Captured = ExecutionContext.Capture();
            return file.Id;
        }

        [McpServerTool(Name = "optional_argument")]
        public static string OptionalArgument(IMcpFile? file = null) => file?.Id ?? "none";

        [McpServerTool(Name = "write_argument")]
        public static string WriteArgument(IMcpFile file) => JsonSerializer.Serialize(file, McpFilesJsonContext.Default.IMcpFile);

        [McpServerTool(Name = "described_argument")]
        public static string DescribedArgument([Description("The report to import.")] IMcpFile file) => file.Id;

        [McpServerTool(Name = "describe_argument")]
        public static string DescribeArgument(IMcpFile file) =>
            $"{file.Id}|{file.Name}|{file.SafeName}|{file.MimeType}|{file.Size}|{file.Digest?.Value}";

        [McpServerTool(Name = "inline_flags")]
        public static string InlineFlags(IMcpFile[] files) => string.Join(",", files.Select(f => f.IsInline));

        [McpServerTool(Name = "read_array")]
        public static async Task<string> ReadArray(IMcpFile[] files, CancellationToken cancellationToken) =>
            string.Join(",", await Task.WhenAll(files.Select(f => McpFilesTestTools.SaveFile(f, cancellationToken))));

        [McpServerTool(Name = "read_list")]
        public static async Task<string> ReadList(IReadOnlyList<IMcpFile> files, CancellationToken cancellationToken) =>
            string.Join(",", await Task.WhenAll(files.Select(f => McpFilesTestTools.SaveFile(f, cancellationToken))));

        [McpServerTool(Name = "restricted_argument")]
        public static Task<string> RestrictedArgument([McpFile(Accept = ["text/csv"], MaxSize = 100)] IMcpFile file, CancellationToken cancellationToken) =>
            McpFilesTestTools.SaveFile(file, cancellationToken);

        [McpServerTool(Name = "restricted_input")]
        public static Task<string> RestrictedInput([McpFile(Accept = ["text/csv"], MaxSize = 100)] FileInput file, McpToolFiles files, CancellationToken cancellationToken) =>
            McpFilesTestTools.SaveInput(file, files, cancellationToken);

        [McpServerTool(Name = "nested_argument")]
        public static string NestedArgument(Wrapper wrapper, ToolProbe probe) => Ran(probe);

        [McpServerTool(Name = "dictionary_argument")]
        public static string DictionaryArgument(Dictionary<string, IMcpFile> files, ToolProbe probe) => Ran(probe);

        [McpServerTool(Name = "borrowing_argument")]
        public static string BorrowingArgument(IMcpFile file, Wrapper wrapper, ToolProbe probe) => Ran(probe);

        private static string Ran(ToolProbe probe)
        {
            probe.Started.TrySetResult(true);
            return "ran";
        }

        [McpServerTool(Name = "read_and_check_downloads")]
        public static async Task<string> ReadAndCheckDownloads(IMcpFile file, McpToolFiles files, CancellationToken cancellationToken) =>
            await McpFilesTestTools.SaveFile(file, cancellationToken) + "|downloads: " + files.ClientAcceptsDownloads;
    }
}
