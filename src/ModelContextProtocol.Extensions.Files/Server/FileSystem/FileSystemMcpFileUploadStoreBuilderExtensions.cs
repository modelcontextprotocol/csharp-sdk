using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// Extension methods for <see cref="IMcpServerBuilder"/> to use a <see cref="FileSystemMcpFileUploadStore"/>.
/// </summary>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public static class FileSystemMcpFileUploadStoreBuilderExtensions
{
    /// <summary>
    /// Registers a <see cref="FileSystemMcpFileUploadStore"/> that stages uploads in <paramref name="directory"/>, as the
    /// server's upload store.
    /// </summary>
    /// <param name="builder">The server builder.</param>
    /// <param name="directory">The staging directory, used only by this store; created if it does not exist.</param>
    /// <param name="configure">Configures the store, for example its <see cref="FileSystemMcpFileUploadStore.PathPrefix"/>.</param>
    /// <returns>The builder provided in <paramref name="builder"/>.</returns>
    /// <remarks>
    /// The store protects its upload tickets with the application's Data Protection key ring. It is registered with
    /// <see cref="McpFilesBuilderExtensions.WithUploadStore{TStore}(IMcpServerBuilder, Func{IServiceProvider, TStore})"/>:
    /// as <see cref="FileSystemMcpFileUploadStore"/>, which the upload route resolves to call
    /// <see cref="FileSystemMcpFileUploadStore.ReceiveAsync"/>, and as <see cref="McpFileUploadStore"/>, which the server
    /// uses. Both resolve to the same instance.
    /// </remarks>
    public static IMcpServerBuilder WithFileSystemUploadStore(
        this IMcpServerBuilder builder, string directory, Action<FileSystemMcpFileUploadStore>? configure = null)
    {
        Throw.IfNull(builder);
        Throw.IfNullOrWhiteSpace(directory);

        builder.Services.AddDataProtection();
        return builder.WithUploadStore(services =>
        {
            var store = new FileSystemMcpFileUploadStore(directory, services.GetRequiredService<IDataProtectionProvider>());
            configure?.Invoke(store);
            return store;
        });
    }
}
