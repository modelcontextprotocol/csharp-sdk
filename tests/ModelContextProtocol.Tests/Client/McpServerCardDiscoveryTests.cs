using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Tests.Utils;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace ModelContextProtocol.Tests.Client;

#pragma warning disable MCPEXP001

public class McpServerCardDiscoveryTests
{
    private static readonly Uri s_cardUrl = new("https://example.com/mcp/server-card");
    private const string Card = $$$$"""
        {
          "$schema":"{{{{McpServerCard.SchemaUri}}}}",
          "name":"com.example/mcp","version":"1.0.0","description":"Example",
          "remotes":[{"type":"streamable-http","url":"https://{host}/mcp","extensionsInfo":{"example":{}}}]
        }
        """;

    [Fact]
    public async Task FetchesCardAndRevalidatesWithEntityTag()
    {
        var tag = new EntityTagHeaderValue("\"v1\"");
        using var http = CreateClient(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(s_cardUrl, request.RequestUri);
            Assert.Equal(McpServerCard.MediaType, Assert.Single(request.Headers.Accept).MediaType);
            if (request.Headers.IfNoneMatch.Count != 0)
            {
                Assert.Equal(tag, Assert.Single(request.Headers.IfNoneMatch));
                return new(HttpStatusCode.NotModified);
            }

            var response = JsonResponse(Card);
            response.Headers.ETag = tag;
            response.Headers.CacheControl = new() { MaxAge = TimeSpan.FromHours(1) };
            return response;
        });
        var discovery = new McpServerCardDiscovery(http, redirectsDisabled: true);
        var cancellationToken = TestContext.Current.CancellationToken;

        var result = await discovery.FetchServerCardAsync(s_cardUrl, cancellationToken: cancellationToken);
        Assert.Equal("com.example/mcp", result.Card?.GetProperty("name").GetString());
        Assert.Equal(tag, result.EntityTag);
        Assert.Equal(TimeSpan.FromHours(1), result.CacheControl?.MaxAge);
        Assert.Equal(new Uri("https://example.com"), result.TrustedOrigin);

        var cached = await discovery.FetchServerCardAsync(s_cardUrl, result.EntityTag, cancellationToken);
        Assert.Null(cached.Card);
        Assert.Equal(tag, cached.EntityTag);
        Assert.Null(cached.TrustedOrigin);
    }

    [Theory]
    [InlineData("https://example.com", null, true, true)]
    [InlineData("https://example.com", null, false, false)]
    [InlineData("https://example.com", "https://example.com/redirected", true, false)]
    [InlineData("https://example.com", "https://other.example/card", true, false)]
    [InlineData("http://localhost", null, true, false)]
    public async Task TrustRequiresNonRedirectedHttps(string url, string? finalUrl, bool redirectsDisabled, bool trusted)
    {
        using var http = CreateClient(_ => JsonResponse(Card), finalUrl);
        var discovery = new McpServerCardDiscovery(http, redirectsDisabled);
        var (card, _, _, origin) = await discovery.FetchServerCardAsync(new(url), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(trusted, origin is not null);
        Assert.NotNull(card);
    }

    [Theory]
    [InlineData("https://EXAMPLE.com:443/mcp", true)]
    [InlineData("https://other.example/mcp", false)]
    [InlineData("https://example.com:8443/mcp", false)]
    [InlineData("http://example.com/mcp", false)]
    public void TrustUsesTheExpandedRemoteOrigin(string expandedUrl, bool trusted)
    {
        using var document = JsonDocument.Parse(Card);
        var remote = document.RootElement.GetProperty("remotes")[0];
        var url = new Uri(expandedUrl);
        Assert.Equal(trusted, McpServerCardDiscovery.GetTrustedExtensionsInfo(remote, url, new("https://example.com")) is not null);
        Assert.Null(McpServerCardDiscovery.GetTrustedExtensionsInfo(remote, url, null));
    }

    [Fact]
    public async Task RefusesNonLoopbackHttpBeforeSending()
    {
        using var http = CreateClient(_ => throw new InvalidOperationException("No request expected."));
        await Assert.ThrowsAsync<ArgumentException>(() => new McpServerCardDiscovery(http).FetchServerCardAsync(
            new("http://example.com/card"), cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(HttpStatusCode.Redirect)]
    [InlineData(HttpStatusCode.NotModified)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task RejectsUnexpectedStatus(HttpStatusCode status)
    {
        using var http = CreateClient(_ => new(status));
        await Assert.ThrowsAsync<HttpRequestException>(() => new McpServerCardDiscovery(http)
            .FetchServerCardAsync(s_cardUrl, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    public async Task RejectsInvalidCard(string json)
    {
        using var http = CreateClient(_ => JsonResponse(json));
        await Assert.ThrowsAnyAsync<JsonException>(() => new McpServerCardDiscovery(http)
            .FetchServerCardAsync(s_cardUrl, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("https://example.com", McpServerCard.CatalogPath)]
    [InlineData("https://example.com/custom/catalog.json", "/custom/catalog.json")]
    public async Task DiscoversCatalogEntriesAndIsolatesHostedFailures(string url, string catalogPath)
    {
        const string catalog = $$"""
            {"specVersion":"1.0","entries":[
                {"identifier":"other","type":"application/json","url":"https://example.com/ignored"},
                {"identifier":"missing","type":"{{McpServerCard.MediaType}}","url":"https://example.com/missing"},
                {"identifier":"inline","type":"{{McpServerCard.MediaType}}","data":{{Card}}},
                {"identifier":"hosted","type":"{{McpServerCard.MediaType}}","url":"https://example.com/mcp/server-card"}
            ]}
            """;
        using var http = CreateClient(request =>
        {
            if (request.RequestUri!.AbsolutePath == catalogPath)
            {
                Assert.Equal(McpServerCard.CatalogMediaType, Assert.Single(request.Headers.Accept).MediaType);
                return JsonResponse(catalog);
            }

            return request.RequestUri.AbsolutePath switch
            {
                "/missing" => new(HttpStatusCode.NotFound),
                "/mcp/server-card" => JsonResponse(Card),
                _ => throw new InvalidOperationException("Unexpected request.")
            };
        });
        var discovery = new McpServerCardDiscovery(http, redirectsDisabled: true);
        var cancellationToken = TestContext.Current.CancellationToken;
        var (document, _, _) = await discovery.FetchCatalogAsync(new(url), cancellationToken: cancellationToken);
        Assert.True(document.HasValue);

        var results = await discovery.DiscoverServerCardsAsync(document.Value, cancellationToken);
        Assert.Collection(results,
            missing =>
            {
                Assert.Equal("missing", missing.Identifier);
                Assert.Null(missing.Card);
                Assert.IsType<HttpRequestException>(missing.Error);
            },
            inline =>
            {
                Assert.Equal("inline", inline.Identifier);
                Assert.NotNull(inline.Card);
                Assert.Null(inline.TrustedOrigin);
            },
            hosted =>
            {
                Assert.Equal("hosted", hosted.Identifier);
                Assert.NotNull(hosted.Card);
                Assert.Equal(new Uri("https://example.com"), hosted.TrustedOrigin);
                Assert.Null(hosted.Error);
            });
    }

    [Fact]
    public async Task HttpClientTimeoutIsAnEntryError()
    {
        using var catalog = JsonDocument.Parse($$"""
            {"specVersion":"1.0","entries":[
                {"identifier":"hosted","type":"{{McpServerCard.MediaType}}","url":"https://example.com/mcp/server-card"}
            ]}
            """);
        using var http = new HttpClient(new MockHttpHandler
        {
            RequestHandler = _ => Task.FromException<HttpResponseMessage>(new TaskCanceledException()),
        });

        var results = await new McpServerCardDiscovery(http).DiscoverServerCardsAsync(catalog.RootElement, TestContext.Current.CancellationToken);
        Assert.IsAssignableFrom<OperationCanceledException>(Assert.Single(results).Error);
    }

    [Fact]
    public async Task CancellationDoesNotBecomeAnEntryError()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var catalog = JsonDocument.Parse($$"""
            {"specVersion":"1.0","entries":[
                {"identifier":"hosted","type":"{{McpServerCard.MediaType}}","url":"https://example.com/mcp/server-card"}
            ]}
            """);
        using var http = new HttpClient(new MockHttpHandler
        {
            RequestHandler = _ =>
            {
                cts.Cancel();
                return Task.FromCanceled<HttpResponseMessage>(cts.Token);
            },
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new McpServerCardDiscovery(http)
            .DiscoverServerCardsAsync(catalog.RootElement, cts.Token));
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private static HttpClient CreateClient(Func<HttpRequestMessage, HttpResponseMessage> respond, string? finalUrl = null) =>
        new(new MockHttpHandler
        {
            RequestHandler = request =>
            {
                var response = respond(request);
                if (finalUrl is not null)
                {
                    request.RequestUri = new(finalUrl);
                }

                response.RequestMessage = request;
                return Task.FromResult(response);
            },
        });
}
