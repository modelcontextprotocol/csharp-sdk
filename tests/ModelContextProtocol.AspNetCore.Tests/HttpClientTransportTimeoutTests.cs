using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ModelContextProtocol.Tests.Utils;
using System.Reflection;

namespace ModelContextProtocol.AspNetCore.Tests;

public class HttpClientTransportTimeoutTests(ITestOutputHelper outputHelper) : LoggedTest(outputHelper), IAsyncLifetime
{
    private const string Unanswered = "unanswered";

    private readonly TaskCompletionSource _toolStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<string> _toolResult = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WebApplication _app = null!;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        // The HttpClient that the transport creates can't use the in-memory connections of KestrelInMemoryTest.
        var builder = WebApplication.CreateEmptyBuilder(new());
        builder.WebHost.UseKestrelCore().UseUrls("http://127.0.0.1:0");
        builder.Services.AddRoutingCore();
        builder.Services.AddMcpServer().WithHttpTransport().WithTools([McpServerTool.Create(
            async (CancellationToken cancellationToken) =>
            {
                _toolStarted.TrySetResult();
                return await _toolResult.Task.WaitAsync(cancellationToken);
            },
            new() { Name = "quiet" })]);

        _app = builder.Build();
        _app.Use((context, next) =>
            context.Request.Path == $"/{Unanswered}" ||
            context.Request.Headers["Mcp-Method"] == Unanswered ||
            context.Request.Headers["Mcp-Name"] == Unanswered
                ? Task.Delay(Timeout.Infinite, context.RequestAborted)
                : next(context));
        _app.MapMcp();
        await _app.StartAsync(CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        Dispose();
    }

    [Theory]
    [InlineData(HttpTransportMode.AutoDetect)]
    [InlineData(HttpTransportMode.StreamableHttp)]
    public async Task QuietToolCall_OutlastsHttpClientTimeout_WithDefaultHttpClient(HttpTransportMode transportMode)
    {
        await using var transport = CreateTransportWithDefaultHttpClient(TimeSpan.FromSeconds(1), transportMode);
        await using var client = await TestMcpClient.CreateAsync(transport, loggerFactory: LoggerFactory, cancellationToken: CancellationToken);
        Assert.Equal("2026-07-28", client.NegotiatedProtocolVersion);

        var toolCall = client.CallToolAsync("quiet", cancellationToken: CancellationToken).AsTask();
        await _toolStarted.Task.WaitAsync(TestConstants.DefaultTimeout, CancellationToken);

        // Notifications still time out. This one starts after the tool call, so the tool call has been waiting for longer.
        await AssertHttpClientTimeoutAsync(() => client.SendNotificationAsync(Unanswered, CancellationToken));

        _toolResult.SetResult("done");
        var result = await toolCall.WaitAsync(TestConstants.DefaultTimeout, CancellationToken);
        Assert.Equal("done", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    [Fact]
    public async Task DisposingTransport_EndsWaitingToolCall_WithDefaultHttpClient()
    {
        // Longer than the wait below, so that only disposing the transport can end the call.
        await using var transport = CreateTransportWithDefaultHttpClient(2 * TestConstants.DefaultTimeout);
        await using var client = await TestMcpClient.CreateAsync(transport, loggerFactory: LoggerFactory, cancellationToken: CancellationToken);

        var toolCall = client.CallToolAsync("quiet", cancellationToken: CancellationToken).AsTask();
        await _toolStarted.Task.WaitAsync(TestConstants.DefaultTimeout, CancellationToken);

        await transport.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => toolCall.WaitAsync(TestConstants.DefaultTimeout, CancellationToken));
    }

    [Fact]
    public async Task UnansweredRequest_TimesOut_WithProvidedHttpClient()
    {
        using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
        await using var transport = new HttpClientTransport(CreateTransportOptions(Unanswered), httpClient, LoggerFactory);

        await AssertHttpClientTimeoutAsync(() => TestMcpClient.CreateAsync(transport, loggerFactory: LoggerFactory, cancellationToken: CancellationToken));
    }

    [Fact]
    public async Task UnansweredToolCall_TimesOut_WithDefaultHttpClient_OnEarlierProtocolVersion()
    {
        // Here the timeout also applies to connecting, so leave enough time for that on a slow machine.
        await using var transport = CreateTransportWithDefaultHttpClient(TimeSpan.FromSeconds(5));
        var options = TestMcpClient.CreateOptions();
        options.ProtocolVersion = "2025-11-25";
        await using var client = await TestMcpClient.CreateAsync(transport, options, LoggerFactory, CancellationToken);

        await AssertHttpClientTimeoutAsync(() => client.CallToolAsync(Unanswered, cancellationToken: CancellationToken).AsTask());
    }

    private HttpClientTransport CreateTransportWithDefaultHttpClient(TimeSpan timeout, HttpTransportMode transportMode = HttpTransportMode.AutoDetect)
    {
        var transport = new HttpClientTransport(CreateTransportOptions("", transportMode), LoggerFactory);

        // Shorten the default timeout of 100 seconds so that the tests don't have to wait for it, on every client that has it.
        var httpClients = typeof(HttpClientTransport).GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .Select(field => field.GetValue(transport))
            .OfType<HttpClient>()
            .Where(httpClient => httpClient.Timeout == TimeSpan.FromSeconds(100))
            .ToList();
        Assert.NotEmpty(httpClients);
        httpClients.ForEach(httpClient => httpClient.Timeout = timeout);

        return transport;
    }

    private HttpClientTransportOptions CreateTransportOptions(string path, HttpTransportMode transportMode = HttpTransportMode.AutoDetect) => new()
    {
        Endpoint = new Uri(new Uri(_app.Urls.Single()), path),
        TransportMode = transportMode,
    };

    private static async Task AssertHttpClientTimeoutAsync(Func<Task> action)
    {
        var exception = await Assert.ThrowsAsync<TaskCanceledException>(() => action().WaitAsync(TestConstants.DefaultTimeout, CancellationToken));
        Assert.IsType<TimeoutException>(exception.InnerException);
        Assert.Contains("HttpClient.Timeout", exception.Message);
    }
}
