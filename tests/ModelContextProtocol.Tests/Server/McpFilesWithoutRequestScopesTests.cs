using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Extensions.Files;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

#pragma warning disable MCPEXP006

namespace ModelContextProtocol.Tests.Server;

/// <summary>
/// Without request scopes, calls would share one <see cref="McpToolFiles"/>: tools that take it fail clearly, others work.
/// </summary>
public sealed class McpFilesWithoutRequestScopesTests(ITestOutputHelper testOutputHelper) : ClientServerTestBase(testOutputHelper, startServer: false)
{
    private const string Refusal = $"A file tool call needs a request scope of its own, for its {nameof(McpToolFiles)}";

    [Fact]
    public async Task ToolsWithoutFiles_Work_AndToolsWithFiles_FailEveryCall()
    {
        // The test host validates scopes, so the scoped McpToolFiles cannot be resolved from the root provider at all.
        ServiceCollection.Configure<McpServerOptions>(options => options.ScopeRequests = false);
        McpServerBuilder.WithFiles().WithTools<Tools>(McpFiles.SerializerOptions);
        StartServer();
        await using var client = await CreateMcpClientForServer();

        var plain = await client.CallToolAsync("plain", cancellationToken: TestContext.Current.CancellationToken);
        var first = await client.CallToolAsync("downloads", cancellationToken: TestContext.Current.CancellationToken);
        var second = await client.CallToolAsync("downloads", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("ok", Text(plain));
        Assert.True(first.IsError);
        Assert.True(second.IsError);
        Assert.Contains(MockLoggerProvider.LogMessages, m => m.Exception?.Message.StartsWith(Refusal, StringComparison.Ordinal) is true);
    }

    [Fact]
    public async Task SharedInstance_ServesOnlyTheFirstCall()
    {
        // A host that does not validate scopes hands every call the same instance, as a singleton does.
        McpServerBuilder.WithFiles().WithTools<Tools>(McpFiles.SerializerOptions);
        ServiceCollection.AddSingleton<McpToolFiles>();
        StartServer();
        await using var client = await CreateMcpClientForServer();

        var first = await client.CallToolAsync("downloads", cancellationToken: TestContext.Current.CancellationToken);
        var second = await client.CallToolAsync("downloads", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("no", Text(first));
        Assert.True(second.IsError);
        Assert.Contains(MockLoggerProvider.LogMessages, m => m.Exception?.Message.StartsWith(Refusal, StringComparison.Ordinal) is true);
    }

    [Fact]
    public async Task ToolsWithoutTheirMethodInMetadata_Run_ButASharedInstanceRefusesDownloads()
    {
        // The server cannot tell whether these tools take a McpToolFiles, so it must not refuse the one that does not.
        McpServerBuilder.WithFiles().WithTools([
            McpServerTool.Create(() => "ok", new() { Name = "plain", Metadata = [] }),
            McpServerTool.Create(
                (McpToolFiles files) =>
                {
                    files.AddDownload(new DownloadTarget { MimeType = "text/plain", Size = 1, Url = "https://server.example/d" });
                    return "offered";
                },
                new() { Name = "downloads", Metadata = [], Services = new ServiceCollection().AddSingleton<McpToolFiles>().BuildServiceProvider() })]);
        ServiceCollection.AddSingleton<McpToolFiles>();
        StartServer();
        using var filesClient = new McpFilesClient(new() { DownloadHandler = (_, _) => default });
        var options = new ModelContextProtocol.Client.McpClientOptions();
        filesClient.Register(options);
        await using var client = await CreateMcpClientForServer(options);

        for (var i = 0; i < 3; i++)
        {
            var plain = await client.CallToolAsync("plain", cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal("ok", Text(plain));
        }

        var downloads = await client.CallToolAsync("downloads", cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(downloads.IsError);
        Assert.Contains(MockLoggerProvider.LogMessages, m => m.Exception?.Message.Contains("is shared between calls") is true);
    }

    private static string Text(CallToolResult result) => McpFilesTestHelpers.Text(result);

    [McpServerToolType]
    public sealed class Tools
    {
        [McpServerTool(Name = "plain")]
        public static string Plain() => "ok";

        [McpServerTool(Name = "downloads")]
        public static string Downloads(McpToolFiles files) => files.ClientAcceptsDownloads ? "yes" : "no";
    }
}
