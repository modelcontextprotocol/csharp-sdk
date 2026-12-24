using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace ModelContextProtocol.Tests.Configuration;

public class McpServerBuilderTypeForwardingTests
{
    [Fact]
    public void IMcpServerBuilder_IsDefinedInCore_AndForwardedFromModelContextProtocol()
    {
        Assert.Same(typeof(McpServer).Assembly, typeof(IMcpServerBuilder).Assembly);

        // Code compiled against older ModelContextProtocol versions references IMcpServerBuilder
        // in the ModelContextProtocol assembly, so it must resolve through the type forwarder.
        var forwarded = typeof(McpServerServiceCollectionExtensions).Assembly
            .GetType("Microsoft.Extensions.DependencyInjection.IMcpServerBuilder", throwOnError: true);
        Assert.Same(typeof(IMcpServerBuilder), forwarded);
    }
}
