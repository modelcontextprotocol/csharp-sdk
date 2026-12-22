using Microsoft.AspNetCore.Builder;
using ModelContextProtocol.AspNetCore.Tests.Utils;
using ModelContextProtocol.Protocol;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace ModelContextProtocol.AspNetCore.Tests;

#pragma warning disable MCPEXP001

public class McpServerCardEndpointTests(ITestOutputHelper output) : KestrelInMemoryTest(output)
{
    [Fact]
    public async Task ServesCatalogAndCardWithCorsAndConditionalCaching()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var card = JsonDocument.Parse($$"""
            {"$schema":"{{McpServerCard.SchemaUri}}","name":"com.example/test","version":"1.0.0","description":"Example","remotes":[{"type":"streamable-http","url":"https://example.com/mcp"}]}
            """);
        using var catalog = JsonDocument.Parse($$"""
            {"specVersion":"1.0","entries":[{"identifier":"urn:air:example.com:mcp:test","type":"{{McpServerCard.MediaType}}","url":"https://example.com/mcp/server-card"}]}
            """);

        await using var app = Builder.Build();
        app.MapMcpAiCatalog(catalog.RootElement);
        app.MapMcpServerCard("/mcp/server-card", card.RootElement);
        await app.StartAsync(cancellationToken);

        var origin = new Uri("http://localhost:5000");
        using var catalogResponse = await HttpClient.GetAsync(new Uri(origin, McpServerCard.CatalogPath), cancellationToken);
        Assert.Equal(McpServerCard.CatalogMediaType, catalogResponse.Content.Headers.ContentType?.MediaType);

        var cardUrl = new Uri(origin, "/mcp/server-card");
        using var cardResponse = await HttpClient.GetAsync(cardUrl, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, cardResponse.StatusCode);
        Assert.Equal(McpServerCard.MediaType, cardResponse.Content.Headers.ContentType?.MediaType);
        Assert.Equal("ETag", Assert.Single(cardResponse.Headers.GetValues("Access-Control-Expose-Headers")));
        Assert.True(cardResponse.Headers.CacheControl?.Public);
        Assert.Equal(TimeSpan.FromHours(1), cardResponse.Headers.CacheControl?.MaxAge);
        var etag = Assert.IsType<EntityTagHeaderValue>(cardResponse.Headers.ETag);

        using var conditional = new HttpRequestMessage(HttpMethod.Get, cardUrl);
        conditional.Headers.IfNoneMatch.Add(new EntityTagHeaderValue("\"other\""));
        conditional.Headers.IfNoneMatch.Add(new EntityTagHeaderValue(etag.Tag, isWeak: true));
        using var unchanged = await HttpClient.SendAsync(conditional, cancellationToken);
        Assert.Equal(HttpStatusCode.NotModified, unchanged.StatusCode);
        Assert.Equal(etag, unchanged.Headers.ETag);
        Assert.Empty(await unchanged.Content.ReadAsStringAsync(cancellationToken));

        using var preflight = new HttpRequestMessage(HttpMethod.Options, cardUrl);
        preflight.Headers.Add("Origin", "https://client.example");
        preflight.Headers.Add("Access-Control-Request-Method", "GET");
        preflight.Headers.Add("Access-Control-Request-Headers", "If-None-Match");
        using var allowed = await HttpClient.SendAsync(preflight, cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, allowed.StatusCode);
        Assert.Equal("*", Assert.Single(allowed.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.Equal("GET", Assert.Single(allowed.Headers.GetValues("Access-Control-Allow-Methods")));
        Assert.Contains("If-None-Match", string.Join(",", allowed.Headers.GetValues("Access-Control-Allow-Headers")));
    }

    [Fact]
    public async Task MapMcpServerCardRejectsCardWithoutRemotes()
    {
        using var card = JsonDocument.Parse($$"""
            {"$schema":"{{McpServerCard.SchemaUri}}","name":"com.example/test","version":"1.0.0","description":"Example"}
            """);

        await using var app = Builder.Build();
        Assert.Throws<JsonException>(() => app.MapMcpServerCard("/mcp/server-card", card.RootElement));
    }
}
