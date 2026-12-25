using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace AuthArchitecture.Tests;

public class AuthArchitectureTests : IClassFixture<WebApplicationFactory<Program>>
{
    private const string Issuer = "https://issuer.test";
    private const string ApiAudience = "api-client-id";
    private const string McpAudience = "mcp-client-id";

    // Symmetric signing key in the same shape `dotnet user-jwts` writes to configuration.
    private static readonly byte[] SigningKey = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    private readonly WebApplicationFactory<Program> _factory;

    public AuthArchitectureTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Authentication:Schemes:Api:ValidIssuers:0"] = Issuer,
                    ["Authentication:Schemes:Api:ValidAudiences:0"] = ApiAudience,
                    ["Authentication:Schemes:Api:SigningKeys:0:Issuer"] = Issuer,
                    ["Authentication:Schemes:Api:SigningKeys:0:Value"] = Convert.ToBase64String(SigningKey),
                    ["Authentication:Schemes:McpBearer:ValidIssuers:0"] = Issuer,
                    ["Authentication:Schemes:McpBearer:ValidAudiences:0"] = McpAudience,
                    ["Authentication:Schemes:McpBearer:SigningKeys:0:Issuer"] = Issuer,
                    ["Authentication:Schemes:McpBearer:SigningKeys:0:Value"] = Convert.ToBase64String(SigningKey),
                    ["Mcp:AuthorizationServer"] = Issuer,
                    ["Mcp:Scopes:0"] = "api://mcp-client-id/mcp.tools",
                })));
    }

    [Fact]
    public async Task Api_AcceptsApiToken()
    {
        using var client = CreateClient(CreateToken(ApiAudience, "Alice"));

        var orders = await client.GetFromJsonAsync<JsonElement>("/api/orders", TestContext.Current.CancellationToken);

        Assert.Equal(2, orders.GetArrayLength());
    }

    [Fact]
    public async Task Api_RejectsMcpToken()
    {
        using var client = CreateClient(CreateToken(McpAudience, "Alice"));

        using var response = await client.GetAsync("/api/orders", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ApiAudience)]
    public async Task Mcp_RejectsMissingOrApiToken_WithResourceMetadataChallenge(string? audience)
    {
        using var client = CreateClient(audience is null ? null : CreateToken(audience, "Alice"));

        using var response = await client.PostAsync("/mcp", JsonContent.Create(new { }), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var challenge = Assert.Single(response.Headers.WwwAuthenticate);
        Assert.Equal("Bearer", challenge.Scheme);
        Assert.Contains("resource_metadata=\"http://localhost/.well-known/oauth-protected-resource/mcp\"", challenge.Parameter);
    }

    [Fact]
    public async Task Mcp_ServesProtectedResourceMetadata()
    {
        using var client = CreateClient(token: null);

        var metadata = await client.GetFromJsonAsync<JsonElement>(
            "/.well-known/oauth-protected-resource/mcp", TestContext.Current.CancellationToken);

        Assert.Equal("http://localhost/mcp", metadata.GetProperty("resource").GetString());
        Assert.Equal(Issuer, metadata.GetProperty("authorization_servers")[0].GetString());
    }

    [Fact]
    public async Task Mcp_InjectsCallerIntoTools()
    {
        await using var mcp = await ConnectAsync(CreateToken(McpAudience, "Alice"));

        var result = await mcp.CallToolAsync("whoami", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("Alice", Assert.Single(result.Content.OfType<TextContentBlock>()).Text);
    }

    [Fact]
    public async Task Mcp_HidesAdminToolWithoutRole()
    {
        await using var mcp = await ConnectAsync(CreateToken(McpAudience, "Bob"));

        var tools = await mcp.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["get_my_orders", "whoami"], tools.Select(t => t.Name).Order());
        await Assert.ThrowsAsync<McpProtocolException>(async () =>
            await mcp.CallToolAsync("cancel_order", new Dictionary<string, object?> { ["orderId"] = 2 },
                cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Mcp_AllowsAdminToolWithRole()
    {
        await using var mcp = await ConnectAsync(CreateToken(McpAudience, "Carol", "Orders.Admin"));

        var tools = await mcp.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(tools, t => t.Name == "cancel_order");
    }

    private HttpClient CreateClient(string? token)
    {
        var client = _factory.CreateClient();
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private async Task<McpClient> ConnectAsync(string token)
    {
        var httpClient = CreateClient(token);
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(httpClient.BaseAddress!, "/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp,
            },
            httpClient,
            ownsHttpClient: true);

        return await McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
    }

    private static string CreateToken(string audience, string name, params string[] roles)
    {
        var claims = new Dictionary<string, object> { ["name"] = name };
        if (roles.Length > 0)
        {
            claims["roles"] = roles;
        }

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = audience,
            Claims = claims,
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(SigningKey), SecurityAlgorithms.HmacSha256),
        });
    }
}
