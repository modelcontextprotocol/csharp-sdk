using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Extensions.Files;
using ModelContextProtocol.Server;
using System.Text.Json.Nodes;

#pragma warning disable MCPEXP006

namespace ModelContextProtocol.Tests.Server;

/// <summary>How the server is set up: its upload store in the service collection, repeated registration, tools that share a name, and the defaults of its options.</summary>
public sealed class McpFilesRegistrationTests : IDisposable
{
    private readonly string _staging = Path.Combine(Path.GetTempPath(), "mcp-files-registration-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_staging))
        {
            Directory.Delete(_staging, recursive: true);
        }
    }

    [Fact]
    public void WithFileSystemUploadStore_RegistersOneStore_UnderBothTypes()
    {
        using var services = Build(builder => builder.WithFileSystemUploadStore(_staging, store => store.PathPrefix = "/uploads"));

        var store = services.GetRequiredService<FileSystemMcpFileUploadStore>();
        Assert.Same(store, services.GetRequiredService<McpFileUploadStore>());
        Assert.Equal("/uploads", store.PathPrefix);
        Assert.True(AdvertisesUploads(services));
    }

    [Fact]
    public void StoreRegisteredOnlyUnderItsOwnType_IsNotUsed()
    {
        using var services = Build(builder => builder.Services.AddSingleton(provider =>
            new FileSystemMcpFileUploadStore(_staging, provider.GetRequiredService<IDataProtectionProvider>())));

        Assert.False(AdvertisesUploads(services)); // inline only
    }

    [Fact]
    public void WithUploadStore_CreatesTheStoreFromServices_AndReplacesAnEarlierOne()
    {
        using var services = Build(builder => builder
            .WithFileSystemUploadStore(_staging)
            .WithUploadStore<CustomStore>());

        var store = services.GetRequiredService<CustomStore>();
        Assert.Same(store, services.GetRequiredService<McpFileUploadStore>());
        Assert.NotNull(store.DataProtection);
        Assert.True(AdvertisesUploads(services));
    }

    [Fact]
    public void EachServiceProvider_GetsItsOwnSetup_WithItsOwnStore()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddMcpServer().WithFiles().WithFileSystemUploadStore(_staging);
        using var first = services.BuildServiceProvider();
        using var second = services.BuildServiceProvider();

        var firstSetup = Setup(first);
        var secondSetup = Setup(second);

        Assert.NotSame(firstSetup, secondSetup);
        Assert.Same(first.GetRequiredService<McpFileUploadStore>(), StoreOf(firstSetup));
        Assert.Same(second.GetRequiredService<McpFileUploadStore>(), StoreOf(secondSetup));
        Assert.NotSame(StoreOf(firstSetup), StoreOf(secondSetup));
    }

    [Fact]
    public void WithFiles_CalledAgain_ChangesNothing()
    {
        using var services = Build(builder => builder.WithFiles(options => options.MaxInlineBytes = 7));

        _ = Setup(services); // one setup, so one set of filters
        var settings = Assert.IsType<JsonObject>(services.GetRequiredService<IOptions<McpServerOptions>>().Value.Capabilities!.Extensions![McpFiles.ExtensionId]);
        Assert.Equal(new McpFilesServerOptions().MaxInlineBytes, settings["maxInlineBytes"]!.GetValue<long>());
    }

    [Fact]
    public void ToolsWithTheSameNameAndSignature_KeepTheirOwnRestrictions()
    {
        using var services = Build(builder => builder.WithTools([
            McpServerTool.Create(([McpFile(MaxSize = 16, Accept = ["image/png"])] IMcpFile file) => "small", ToolOptions())]));
        var tools = services.GetRequiredService<IOptions<McpServerOptions>>().Value.ToolCollection!;
        var small = Assert.Single(tools);
        Assert.Equal("""{"accept":["image/png"],"maxSize":16}""", Keyword(small));

        // Replaced at run time by a tool that differs only in its attribute.
        Assert.True(tools.Remove(small));
        var large = McpServerTool.Create(([McpFile(MaxSize = 32)] IMcpFile file) => "large", ToolOptions());
        tools.Add(large);

        Assert.Equal("""{"maxSize":32}""", Keyword(large));

        static McpServerToolCreateOptions ToolOptions() => new() { Name = "same", SerializerOptions = McpFiles.SerializerOptions };
        static string Keyword(McpServerTool tool) =>
            tool.ProtocolTool.InputSchema.GetProperty("properties").GetProperty("file").GetProperty(McpFiles.SchemaKeyword).GetRawText();
    }

    [Fact]
    public void ServerOptions_DefaultToValuesSafeForUntrustedClients()
    {
        var options = new McpFilesServerOptions();

        Assert.Equal(100L * 1024 * 1024, options.MaxFileSize);
        Assert.False(options.TrustUnverifiedMediaTypes);
    }

    /// <summary>The files setup of a provider: one instance for both its configure and its post-configure step.</summary>
    private static object Setup(IServiceProvider services)
    {
        var configure = Assert.Single(services.GetServices<IConfigureOptions<McpServerOptions>>(), o => o.GetType().Name == "McpFilesServerSetup");
        var postConfigure = Assert.Single(services.GetServices<IPostConfigureOptions<McpServerOptions>>(), o => o.GetType().Name == "McpFilesServerSetup");
        Assert.Same(configure, postConfigure);
        return configure;
    }

    private static object? StoreOf(object setup) =>
        setup.GetType().GetField("_store", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(setup);

    private static ServiceProvider Build(Action<IMcpServerBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        var builder = services.AddMcpServer().WithFiles();
        configure(builder);
        return services.BuildServiceProvider();
    }

    /// <summary>Whether the server found a store: only then does it advertise the extension's <c>upload</c> setting.</summary>
    private static bool AdvertisesUploads(IServiceProvider services)
    {
        var options = services.GetRequiredService<IOptions<McpServerOptions>>().Value;
        return options.Capabilities?.Extensions?[McpFiles.ExtensionId] is JsonObject settings && settings["upload"] is JsonObject;
    }

    private sealed class CustomStore(IDataProtectionProvider dataProtection) : McpFileUploadStore
    {
        public IDataProtectionProvider DataProtection { get; } = dataProtection;

        public override ValueTask<UploadTarget> CreateTargetAsync(McpFileUpload upload, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override ValueTask<Stream?> OpenAsync(McpFileUpload upload, CancellationToken cancellationToken) => new((Stream?)null);

        public override ValueTask<bool> IsConsumedAsync(string requestStateId, CancellationToken cancellationToken) => new(false);

        public override ValueTask<bool> TryConsumeAsync(string requestStateId, DateTimeOffset expiresAt, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
