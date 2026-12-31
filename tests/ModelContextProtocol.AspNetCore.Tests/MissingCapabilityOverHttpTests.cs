using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.AspNetCore.Tests.Utils;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ModelContextProtocol.Tests.Utils;
using System.Text.Json.Nodes;

namespace ModelContextProtocol.AspNetCore.Tests;

/// <summary>
/// The server answers SEP-2575 errors such as -32021 with HTTP 400 and an SSE body; the client must still surface
/// them as typed protocol exceptions rather than <see cref="HttpRequestException"/>.
/// </summary>
public class MissingCapabilityOverHttpTests(ITestOutputHelper testOutputHelper) : KestrelInMemoryTest(testOutputHelper)
{
    [Fact]
    public async Task MissingRequiredClientCapability_FromATool_IsTypedOnTheClient()
    {
        Builder.Services.AddMcpServer().WithHttpTransport().WithTools([McpServerTool.Create(
            string () => throw new MissingRequiredClientCapabilityException(
                new ClientCapabilities { Extensions = new Dictionary<string, object> { ["com.example/needed"] = new JsonObject() } },
                "needs com.example/needed"),
            new() { Name = "needs_extension" })]);
        await using var app = Builder.Build();
        app.MapMcp();
        await app.StartAsync(TestContext.Current.CancellationToken);

        await using var transport = new HttpClientTransport(new() { Endpoint = new("http://localhost:5000") }, HttpClient, LoggerFactory);
        await using var client = await TestMcpClient.CreateAsync(transport, loggerFactory: LoggerFactory, cancellationToken: TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAsync<MissingRequiredClientCapabilityException>(
            () => client.CallToolAsync("needs_extension", cancellationToken: TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(McpErrorCode.MissingRequiredClientCapability, exception.ErrorCode);
        Assert.True(exception.RequiredCapabilities.Extensions?.ContainsKey("com.example/needed"));
    }
}
