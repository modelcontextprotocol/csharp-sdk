using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;

namespace ModelContextProtocol.Tests.Client;

#pragma warning disable MCPEXP001

public class McpServerCardDiscoveryTests
{
    private delegate Task<(JsonElement? Document, EntityTagHeaderValue? EntityTag, CacheControlHeaderValue? CacheControl)> Fetch(
        HttpClient client, Uri url, bool catalog, EntityTagHeaderValue? entityTag, CancellationToken cancellationToken);

    private static readonly Fetch s_fetch = typeof(McpServerCardDiscovery)
        .GetMethod("FetchAsync", BindingFlags.NonPublic | BindingFlags.Static)!
        .CreateDelegate<Fetch>();

    private const string Card = """
        {
          "$schema": "https://static.modelcontextprotocol.io/schemas/v1/server-card.schema.json",
          "name": "com.example/mcp",
          "version": "1.0.0",
          "description": "Test card",
          "remotes": [
            {"type":"streamable-http","url":"https://example.com:443/mcp","extensionsInfo":{"example":{}}},
            {"type":"streamable-http","url":"https://elsewhere.example/mcp","extensionsInfo":{"example":{}}},
            {"type":"streamable-http","url":"https://{host}/mcp","extensionsInfo":{"example":{}}}
          ]
        }
        """;

    [Theory]
    [InlineData("https://example.com/start", true)]
    [InlineData("http://localhost/start", false)]
    public async Task HostedCardRetainsExtensionInfoOnlyForUnambiguousSameOriginHttps(string address, bool trusted)
    {
        using var client = new HttpClient(new MockHandler(request =>
        {
            Assert.Equal(McpServerCard.MediaType, Assert.Single(request.Headers.Accept).MediaType);
            return new(HttpStatusCode.OK) { Content = new StringContent(Card) };
        }));

        var (document, _, _) = await s_fetch(
            client, new Uri(address), catalog: false, null, TestContext.Current.CancellationToken);

        var remotes = document!.Value.GetProperty("remotes");
        Assert.Equal(trusted, remotes[0].TryGetProperty("extensionsInfo", out _));
        Assert.False(remotes[1].TryGetProperty("extensionsInfo", out _));
        Assert.False(remotes[2].TryGetProperty("extensionsInfo", out _));
    }

    [Fact]
    public async Task RedirectThroughAnotherOriginNeverRestoresTrustOrForwardsValidator()
    {
        EntityTagHeaderValue etag = new("\"card\"");
        using var client = new HttpClient(new MockHandler(request =>
        {
            var url = request.RequestUri!;
            if (url.AbsolutePath == "/start")
            {
                Assert.Equal(etag, Assert.Single(request.Headers.IfNoneMatch));
                return new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://other.example/redirect") } };
            }

            Assert.Empty(request.Headers.IfNoneMatch);
            return url.Host == "other.example"
                ? new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://example.com/card") } }
                : new(HttpStatusCode.OK) { Content = new StringContent(Card), Headers = { ETag = etag } };
        }));

        var (document, validator, _) = await s_fetch(
            client, new Uri("https://example.com/start"), catalog: false, etag, TestContext.Current.CancellationToken);

        Assert.Null(validator);
        Assert.False(document!.Value.GetProperty("remotes")[0].TryGetProperty("extensionsInfo", out _));
    }

    [Fact]
    public async Task SameOriginRedirectPreservesValidatorAndHandlesNotModified()
    {
        EntityTagHeaderValue etag = new("\"card\"", isWeak: true);
        using var client = new HttpClient(new MockHandler(request =>
        {
            Assert.Equal(etag, Assert.Single(request.Headers.IfNoneMatch));
            return request.RequestUri!.AbsolutePath == "/start"
                ? new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("/card", UriKind.Relative) } }
                : new(HttpStatusCode.NotModified);
        }));

        var (document, validator, _) = await s_fetch(
            client, new Uri("https://example.com/start"), catalog: false, etag, TestContext.Current.CancellationToken);

        Assert.Null(document);
        Assert.Equal(etag, validator);
    }

    [Fact]
    public async Task InlineCardExtensionInfoIsAlwaysRemoved()
    {
        using var client = new HttpClient(new MockHandler(_ => new(HttpStatusCode.OK)
        {
            Content = new StringContent($$"""
                {"specVersion":"1.0","entries":[{"identifier":"urn:air:example.com:mcp:test","type":"{{McpServerCard.MediaType}}","data":{{Card}}}]}
                """),
        }));

        var (document, _, _) = await s_fetch(
            client, new Uri("https://example.com/.well-known/ai-catalog.json"), catalog: true, null, TestContext.Current.CancellationToken);

        var remote = document!.Value.GetProperty("entries")[0].GetProperty("data").GetProperty("remotes")[0];
        Assert.False(remote.TryGetProperty("extensionsInfo", out _));
        Assert.Equal("https://example.com:443/mcp", remote.GetProperty("url").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"url\":\"https://example.com/card\",\"data\":{}")]
    [InlineData(",\"url\":\"/card\"")]
    public void CatalogRejectsInvalidCardEntries(string fields)
    {
        var catalog = $$"""
            {"specVersion":"1.0","entries":[{"identifier":"urn:air:example.com:mcp:test","type":"{{McpServerCard.MediaType}}"{{fields}}}]}
            """;
        using var document = JsonDocument.Parse(catalog);
        Assert.Throws<JsonException>(() => McpServerCard.ValidateCatalog(document.RootElement));
    }

    [Theory]
    [InlineData("\"type\":\"streamable-http\"", "\"type\":\"stdio\"")]
    [InlineData("\"extensionsInfo\":{\"example\":{}}", "\"extensionsInfo\":{\"example\":null}")]
    [InlineData("\"description\": \"Test card\"", "\"description\": \"Test card\", \"packages\":[]")]
    [InlineData("\"name\": \"com.example/mcp\"", "\"name\": \"not-namespaced\"")]
    public void RejectsInvalidCards(string valid, string invalid)
    {
        using var document = JsonDocument.Parse(Card.Replace(valid, invalid));
        Assert.Throws<JsonException>(() => McpServerCard.Validate(document.RootElement));
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"remotes\":[]")]
    [InlineData(",\"remotes\":{}")]
    public void RejectsCardsWithoutRemotes(string remotes)
    {
        using var document = JsonDocument.Parse($$"""
            {"$schema":"{{McpServerCard.SchemaUri}}","name":"com.example/mcp","version":"1.0.0","description":"Test card"{{remotes}}}
            """);
        Assert.Throws<JsonException>(() => McpServerCard.Validate(document.RootElement));
    }

    private sealed class MockHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
