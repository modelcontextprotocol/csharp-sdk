using ModelContextProtocol.Protocol;
using System.Text.Json;

namespace ModelContextProtocol.Tests.Protocol;

#pragma warning disable MCPEXP001

public class McpServerCardTests
{
    private const string Card = """
        {
          "$schema": "https://static.modelcontextprotocol.io/schemas/v1/server-card.schema.json",
          "name": "com.example/mcp",
          "version": "1.0.0",
          "description": "Test card",
          "remotes": [
            {"type":"streamable-http","url":"https://example.com/mcp","extensionsInfo":{"example":{}}},
            {"type":"streamable-http","url":"https://{host}/mcp"}
          ]
        }
        """;

    [Fact]
    public void AcceptsValidCard()
    {
        using var document = JsonDocument.Parse(Card);
        McpServerCard.Validate(document.RootElement);
    }

    [Fact]
    public void AcceptsCardWithoutRemotes()
    {
        using var document = JsonDocument.Parse($$"""
            {"$schema":"{{McpServerCard.SchemaUri}}","name":"com.example/mcp","version":"1.0.0","description":"Test card"}
            """);
        McpServerCard.Validate(document.RootElement);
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
    [InlineData(",\"url\":\"https://example.com/card\",\"data\":{}")]
    [InlineData(",\"url\":\"/card\"")]
    public void CatalogRejectsInvalidCardEntries(string fields)
    {
        using var document = JsonDocument.Parse($$"""
            {"specVersion":"1.0","entries":[{"identifier":"urn:air:example.com:mcp:test","type":"{{McpServerCard.MediaType}}"{{fields}}}]}
            """);
        Assert.Throws<JsonException>(() => McpServerCard.ValidateCatalog(document.RootElement));
    }
}
