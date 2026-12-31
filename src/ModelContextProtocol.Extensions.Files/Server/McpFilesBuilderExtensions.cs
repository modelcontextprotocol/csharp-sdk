using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// Extension methods for <see cref="IMcpServerBuilder"/> to enable the MCP Files extension.
/// </summary>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public static class McpFilesBuilderExtensions
{
    /// <summary>
    /// Enables the server side of the draft MCP Files extension (<c>io.modelcontextprotocol/files</c>).
    /// </summary>
    /// <param name="builder">The server builder.</param>
    /// <param name="configure">Configures the extension.</param>
    /// <returns>The builder provided in <paramref name="builder"/>.</returns>
    /// <remarks>
    /// <para>
    /// Every <see cref="IMcpFile"/> or <see cref="FileInput"/> tool parameter (or array of them) becomes a file argument
    /// marked with <c>x-mcp-file</c>. Before the tool runs, a filter checks inline data, or answers with an upload request
    /// and confirms the staged bytes on the retry; the tool reads them with <see cref="IMcpFile.OpenReadAsync"/>, or
    /// through <see cref="McpToolFiles"/> for a <see cref="FileInput"/>. The filter runs before the Tasks extension's, so
    /// the upload request comes before task creation.
    /// </para>
    /// <para>
    /// A file tool that needs more input must throw <see cref="InputRequiredException"/> or return an
    /// <c>InputRequiredResult</c> rather than suspend in <c>ElicitAsync</c>. Keep <see cref="McpServerOptions.ScopeRequests"/> enabled. This method calls
    /// <c>AddDataProtection</c>, which protects <c>requestState</c>; with several instances, share the key ring.
    /// See the Files article in the docs for details.
    /// </para>
    /// <para>Only the first call for a service collection has an effect; later ones, and their <paramref name="configure"/>, are ignored.</para>
    /// </remarks>
    public static IMcpServerBuilder WithFiles(this IMcpServerBuilder builder, Action<McpFilesServerOptions>? configure = null)
    {
        Throw.IfNull(builder);

        // The filters must run once per call: a second set would answer the retry of the first with another upload request.
        if (builder.Services.Any(d => d.ServiceType == typeof(FilesMarker)))
        {
            return builder;
        }

        var options = new McpFilesServerOptions();
        configure?.Invoke(options);
        options.Validate(nameof(configure));

        builder.Services.AddSingleton<FilesMarker>();

        // Keeps any configuration the app already made (key persistence, application name, key encryption).
        builder.Services.AddDataProtection();
        builder.Services.AddScoped<McpToolFiles>();

        // One setup per service provider, shared by its configure and post-configure steps, with that provider's store
        // and Data Protection: a collection built into two providers gets two. A table rather than a keyed service, so
        // that containers without keyed services work too.
        var setups = new ConditionalWeakTable<IServiceProvider, McpFilesServerSetup>();
        McpFilesServerSetup GetSetup(IServiceProvider services) => setups.GetValue(services, provider => new McpFilesServerSetup(
            options,
            options.UploadStore ?? provider.GetService<McpFileUploadStore>(),
            provider.GetRequiredService<IDataProtectionProvider>(),
            provider.GetService<ILoggerFactory>()?.CreateLogger("ModelContextProtocol.Extensions.Files")));
        builder.Services.AddSingleton<IConfigureOptions<McpServerOptions>>(GetSetup);
        builder.Services.AddSingleton<IPostConfigureOptions<McpServerOptions>>(GetSetup);
        return builder;
    }

    /// <summary>Marks that <see cref="WithFiles"/> was called for the service collection.</summary>
    private sealed class FilesMarker;

    /// <summary>Registers <typeparamref name="TStore"/>, created by the service provider, as the server's upload store.</summary>
    /// <typeparam name="TStore">The store type; its constructor parameters are resolved from the service provider.</typeparam>
    /// <param name="builder">The server builder.</param>
    /// <returns>The builder provided in <paramref name="builder"/>.</returns>
    /// <remarks>
    /// The store is a singleton, registered as <typeparamref name="TStore"/> and as <see cref="McpFileUploadStore"/>; both
    /// resolve to the same instance. It replaces any upload store registered before.
    /// </remarks>
    public static IMcpServerBuilder WithUploadStore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStore>(
        this IMcpServerBuilder builder)
        where TStore : McpFileUploadStore
    {
        Throw.IfNull(builder);
        builder.Services.AddSingleton<TStore>();
        return ForwardStore<TStore>(builder);
    }

    /// <summary>Registers the store that <paramref name="factory"/> creates as the server's upload store.</summary>
    /// <typeparam name="TStore">The store type.</typeparam>
    /// <param name="builder">The server builder.</param>
    /// <param name="factory">Creates the store, once.</param>
    /// <returns>The builder provided in <paramref name="builder"/>.</returns>
    /// <remarks>
    /// The store is a singleton, registered as <typeparamref name="TStore"/> and as <see cref="McpFileUploadStore"/>; both
    /// resolve to the same instance. It replaces any upload store registered before.
    /// </remarks>
    public static IMcpServerBuilder WithUploadStore<TStore>(this IMcpServerBuilder builder, Func<IServiceProvider, TStore> factory)
        where TStore : McpFileUploadStore
    {
        Throw.IfNull(builder);
        Throw.IfNull(factory);
        builder.Services.AddSingleton(factory);
        return ForwardStore<TStore>(builder);
    }

    /// <summary>Makes <see cref="McpFileUploadStore"/> resolve to the registered <typeparamref name="TStore"/>, replacing an earlier store.</summary>
    private static IMcpServerBuilder ForwardStore<TStore>(IMcpServerBuilder builder)
        where TStore : McpFileUploadStore
    {
        builder.Services.RemoveAll<McpFileUploadStore>();
        builder.Services.AddSingleton<McpFileUploadStore>(services => services.GetRequiredService<TStore>());
        return builder;
    }
}
