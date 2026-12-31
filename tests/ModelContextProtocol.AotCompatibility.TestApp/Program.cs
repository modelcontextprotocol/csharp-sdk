using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Apps;
using ModelContextProtocol.Extensions.Files;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ModelContextProtocol.Tests.Utils;
using System.IO.Pipelines;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

Pipe clientToServerPipe = new(), serverToClientPipe = new();
const string FallbackUri = "skill://aot-fallback/SKILL.md";

var expectedMeta = JsonNode.Parse("""{"example.com/aot":{"values":["native",42,true]}}""")!.AsObject();
var metadata = new List<object> { "local-aot-metadata" };
var createOptions = new McpServerSkillPackageCreateOptions
{
    Uri = "skill://aot/SKILL.md",
    Metadata = metadata,
    Meta = expectedMeta,
};
var package = McpServerSkillPackage.Create(
    [McpServerSkillFile.FromText("SKILL.md", "---\nname: aot\ndescription:\n  An AOT-published skill.\nmetadata:\n  note: >\n    First\n    \tCode\n    Last\n---\n")], createOptions);
var primitive = package.Skill;
var services = new ServiceCollection();

// Files: a real Data Protection key ring (XML keys persisted to disk) and a file-system upload store whose url targets
// the client's handler below plays the server's upload route for.
var filesDirectory = Path.Combine(Path.GetTempPath(), "mcp-aot-files", Guid.NewGuid().ToString("N"));
var uploadUrl = new Uri("https://files.aot.example/mcp/files/uploads");
services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(filesDirectory, "keys")));
var catalogTracker = new AotCatalogTracker();
services.AddSingleton(catalogTracker);
services.AddScoped<AotCatalogDependency>();
services.AddMcpServer()
    .WithStreamServerTransport(clientToServerPipe.Reader.AsStream(), serverToClientPipe.Writer.AsStream())
    .WithTools<AotTools>()
    .WithTools(
    [
        new ForwardingAotTool(McpServerTool.Create(AotTools.Echo, new() { Name = "ForwardingEcho", UseStructuredContent = true })),
        new OverridingAotTool(McpServerTool.Create(AotTools.Echo, new() { Name = "OverridingEcho", UseStructuredContent = true })),
    ])
    .WithMcpApps()
    .WithFiles(options => options.MaxInlineBytes = 16)
    .WithFileSystemUploadStore(Path.Combine(filesDirectory, "staging"), store => store.UploadUrl = uploadUrl)
    .WithTools<AotFileTools>(McpFiles.SerializerOptions)
    .WithSkillPackages([package]).WithSkills(options =>
    {
        options.ListSkillsHandler = (_, _) => new(new ListSkillsResult());
        options.GetSkillHandler = (context, _) =>
        {
            if (context.MatchedPrimitive is not null || context.Params.Uri != FallbackUri)
            {
                throw new Exception("Unexpected custom get fallback context.");
            }

            var fallback = new Skill
            {
                Uri = FallbackUri,
                Frontmatter = new JsonObject { ["name"] = "aot-fallback", ["description"] = "An AOT fallback skill." },
                Resources = SkillResources.Dynamic,
                Meta = expectedMeta,
            };
            return new(new GetSkillResult { Skill = fallback, TimeToLive = TimeSpan.FromMinutes(1), CacheScope = CacheScope.Public });
        };

        options.GetSkillFilters.Add(next => (context, cancellationToken) =>
        {
            _ = context.Services!.GetRequiredService<AotCatalogDependency>();
            if (context.MatchedPrimitive?.Id == primitive.Id &&
                (!ReferenceEquals(context.MatchedPrimitive, primitive) || primitive.Metadata is not ["local-aot-metadata"]))
            {
                throw new Exception("The get filter did not receive the matched primitive metadata.");
            }

            return next(context, cancellationToken);
        });
    });

await using var serviceProvider = services.BuildServiceProvider(validateScopes: true);
var server = serviceProvider.GetRequiredService<McpServer>();
_ = server.RunAsync();

// Connect a client using a stream-based transport over the same in-memory pipe.
var uploadStore = serviceProvider.GetRequiredService<FileSystemMcpFileUploadStore>();
using var filesClient = new McpFilesClient(new()
{
    AllowedOrigins = { uploadUrl.GetLeftPart(UriPartial.Authority) },
    HttpMessageHandler = new AotUploadRoute(uploadStore, uploadUrl),
});
var clientOptions = TestMcpClient.CreateOptions();
filesClient.Register(clientOptions);
await using McpClient client = await TestMcpClient.CreateAsync(
    new StreamClientTransport(clientToServerPipe.Writer.AsStream(), serverToClientPipe.Reader.AsStream()), clientOptions);

// List all tools.
var tools = await client.ListToolsAsync();
var echo = tools.FirstOrDefault(t => t.Name == "Echo");
if (echo is null)
{
    throw new Exception("Expected the Echo tool.");
}

var ui = echo.ProtocolTool.Meta?["ui"]?.AsObject();
if (ui?["resourceUri"]?.GetValue<string>() != "ui://aot/echo")
{
    throw new Exception($"Unexpected app UI metadata: {ui}");
}

var result = await echo.InvokeAsync(new() { ["arg"] = "Hello World" });
if (result is null || !result.ToString()!.Contains("Echo: Hello World"))
{
    throw new Exception($"Unexpected result: {result}");
}

foreach (string name in new[] { "ForwardingEcho", "OverridingEcho" })
{
    var delegatedResult = await client.CallToolAsync(name, new Dictionary<string, object?> { ["arg"] = "Hello World" });
    if (delegatedResult.StructuredContent?.GetString() != "Echo: Hello World")
    {
        throw new Exception($"Unexpected delegated result for {name}.");
    }
}

// List, get, and verify a skill.
var skills = await client.ListSkillsAsync();
if (skills.Count != 1 || skills[0].Name != "aot")
{
    throw new Exception($"Unexpected skills listing: {skills.Count} entries.");
}

if (!JsonNode.DeepEquals(expectedMeta, skills[0].Meta))
{
    throw new Exception("Unexpected skill entry metadata in the listing.");
}

var skillResult = await client.GetSkillAsync(new GetSkillRequestParams { Uri = "SKILL://AOT/SKILL.md" });
if (skillResult.ResultType != "complete" ||
    skillResult.TimeToLive != TimeSpan.Zero ||
    skillResult.CacheScope != CacheScope.Private)
{
    throw new Exception("Unexpected skill cache hints.");
}

var skill = skillResult.Skill;
if (!JsonNode.DeepEquals(expectedMeta, skill.Meta))
{
    throw new Exception("Unexpected skill entry metadata in the lookup.");
}

if (skill.Description != "An AOT-published skill." ||
    skill.Frontmatter["metadata"]?["note"]?.GetValue<string>() != "First\n\tCode\nLast\n")
{
    throw new Exception("Unexpected skill frontmatter.");
}

var skillFile = await client.ReadSkillResourceAsync(skill, skill.Uri);
if (skillFile.Contents is not [TextResourceContents { Text: var skillText }] || !skillText.Contains("name: aot"))
{
    throw new Exception("Unexpected skill content.");
}

var fallbackResult = await client.GetSkillAsync(new GetSkillRequestParams { Uri = FallbackUri });
if (fallbackResult.Skill.Uri != FallbackUri ||
    fallbackResult.Skill.Name != "aot-fallback" ||
    !JsonNode.DeepEquals(expectedMeta, fallbackResult.Skill.Meta) ||
    fallbackResult.ResultType != "complete" ||
    fallbackResult.TimeToLive != TimeSpan.FromMinutes(1) ||
    fallbackResult.CacheScope != CacheScope.Public)
{
    throw new Exception("Unexpected custom get fallback result.");
}

if (catalogTracker.Created != 2 || catalogTracker.Disposed != 2)
{
    throw new Exception("Unexpected request-service lifetimes for registered get and custom fallback.");
}

// Call a file tool with an inline file and with one uploaded out of band, then redeem tickets directly.
try
{
    foreach (var size in new[] { 8, 4096 })
    {
        var bytes = new byte[size];
        new Random(size).NextBytes(bytes);
        var file = filesClient.AddFile(bytes, "data.bin", "application/octet-stream");
        var fileResult = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = "aot_file",
            Arguments = new Dictionary<string, JsonElement> { ["file"] = JsonSerializer.SerializeToElement(file, McpFilesJsonContext.Default.FileInput) },
        });
        if (fileResult.IsError is true || fileResult.Content is not [TextContentBlock { Text: var fileText }] || fileText != $"{size} {Convert.ToHexString(SHA256.HashData(bytes))}")
        {
            throw new Exception($"Unexpected file tool result for {size} bytes.");
        }
    }

    var upload = new McpFileUpload
    {
        UploadId = "abcdefghijklmnopqrstuv",
        Size = 3,
        MimeType = "text/plain",
        ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30),
        TargetExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
    };
    var uploadTarget = await uploadStore.CreateTargetAsync(upload, CancellationToken.None);
    if (uploadTarget.Url != uploadUrl.AbsoluteUri || uploadTarget.Path is not null || uploadTarget.Headers?[FileSystemMcpFileUploadStore.TicketHeaderName] is not { } ticket)
    {
        throw new Exception("Expected the upload url as the target, with the ticket in a header.");
    }

    if (await uploadStore.ReceiveAsync(ticket + "A", new MemoryStream([1, 2, 3]), 3) != 404 ||
        await uploadStore.ReceiveAsync(ticket, new MemoryStream([1, 2, 3]), 3) != 201)
    {
        throw new Exception("Unexpected upload ticket handling.");
    }
}
finally
{
    if (Directory.Exists(filesDirectory))
    {
        Directory.Delete(filesDirectory, recursive: true);
    }
}

// Files client: one instance per server; a stdio server has no MCP address. Add a file and read back its metadata.
using (var standaloneFiles = new McpFilesClient(new McpFilesClientOptions { DownloadHandler = (_, _) => default }))
{
    var standaloneFilesOptions = new McpClientOptions();
    standaloneFiles.Register(standaloneFilesOptions);
    if (McpFiles.GetSettings(standaloneFilesOptions.Capabilities?.Extensions)?["download"] is not JsonObject)
    {
        throw new Exception("Unexpected files client registration.");
    }

    var filePath = Path.Combine(Path.GetTempPath(), $"mcp-aot-{Guid.NewGuid():N}.txt");
    await File.WriteAllTextAsync(filePath, "hello");
    try
    {
        var added = await standaloneFiles.AddFileAsync(filePath);
        var addedJson = System.Text.Json.JsonSerializer.SerializeToNode(added, McpFilesJsonContext.Default.FileInput)!;
        if (addedJson["size"]?.GetValue<long>() != 5 || addedJson["mimeType"]?.GetValue<string>() != "text/plain" ||
            addedJson["digest"]?["algorithm"]?.GetValue<string>() != McpFiles.Sha256 || !standaloneFiles.RemoveFile(added))
        {
            throw new Exception("Unexpected added file metadata.");
        }
    }
    finally
    {
        File.Delete(filePath);
    }
}

Console.WriteLine("Success!");

[McpServerToolType]
internal sealed class AotTools
{
    [McpServerTool(Name = "Echo", UseStructuredContent = true)]
    [McpAppUi(ResourceUri = "ui://aot/echo")]
    public static string Echo(string arg) => $"Echo: {arg}";
}

internal sealed class AotFileTools
{
    [McpServerTool(Name = "aot_file")]
    public static async Task<string> ReadFile(IMcpFile file, CancellationToken cancellationToken)
    {
        using var stream = await file.OpenReadAsync(cancellationToken);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, cancellationToken);
        return $"{copy.Length} {Convert.ToHexString(SHA256.HashData(copy.ToArray()))}";
    }
}

/// <summary>Plays the server's upload route: <c>PUT {upload url}</c> with the ticket header, to the store.</summary>
internal sealed class AotUploadRoute(FileSystemMcpFileUploadStore store, Uri uploadUrl) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Put || request.RequestUri != uploadUrl || request.Content is null)
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        request.Headers.TryGetValues(FileSystemMcpFileUploadStore.TicketHeaderName, out var tickets);
        var status = await store.ReceiveAsync(
            tickets?.FirstOrDefault(), await request.Content.ReadAsStreamAsync(cancellationToken), request.Content.Headers.ContentLength, cancellationToken);
        return new HttpResponseMessage((HttpStatusCode)status);
    }
}

internal sealed class AotCatalogTracker
{
    public int Created;
    public int Disposed;
}

internal sealed class AotCatalogDependency : IAsyncDisposable
{
    private readonly AotCatalogTracker _tracker;

    public AotCatalogDependency(AotCatalogTracker tracker)
    {
        _tracker = tracker;
        Interlocked.Increment(ref tracker.Created);
    }

    public async ValueTask DisposeAsync()
    {
        await Task.Yield();
        Interlocked.Increment(ref _tracker.Disposed);
    }
}

internal class ForwardingAotTool(McpServerTool inner) : DelegatingMcpServerTool(inner);

internal sealed class OverridingAotTool(McpServerTool inner) : ForwardingAotTool(inner)
{
    public override ValueTask<CallToolResult> InvokeAsync(
        RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default) =>
        base.InvokeAsync(request, cancellationToken);
}
