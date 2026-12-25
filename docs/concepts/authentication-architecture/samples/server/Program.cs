using System.Security.Claims;
using AuthArchitecture;
using AuthArchitecture.Orders;
using AuthArchitecture.Tools;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using ModelContextProtocol.AspNetCore.Authentication;

var builder = WebApplication.CreateBuilder(args);

// <snippet_Schemes>
builder.Services.AddAuthentication(options =>
{
    // Existing endpoints keep authenticating with the API's scheme.
    options.DefaultScheme = AuthSchemes.Api;
})
// Each JWT scheme reads Authority, ValidAudiences, ValidIssuers and (for local
// development) SigningKeys from Authentication:Schemes:<scheme name>.
.AddJwtBearer(AuthSchemes.Api, ConfigureEntraClaims)
.AddJwtBearer(AuthSchemes.Mcp, ConfigureEntraClaims)
// The MCP handler serves the protected resource metadata document and adds
// resource_metadata to 401 challenges. It forwards authentication to the MCP
// JWT scheme rather than the default "Bearer".
.AddMcp(options =>
{
    options.ForwardAuthenticate = AuthSchemes.Mcp;
    options.ResourceMetadata = new()
    {
        AuthorizationServers = { builder.Configuration["Mcp:AuthorizationServer"]! },
        ScopesSupported = builder.Configuration.GetSection("Mcp:Scopes").Get<string[]>() ?? [],
    };
});

static void ConfigureEntraClaims(JwtBearerOptions options)
{
    // Keep Entra ID claim names as issued ("name", "roles") instead of mapping
    // them to the long WS-Federation claim types.
    options.MapInboundClaims = false;
    options.TokenValidationParameters.NameClaimType = "name";
    options.TokenValidationParameters.RoleClaimType = "roles";
}
// </snippet_Schemes>

// <snippet_Policies>
builder.Services.AddAuthorization(options =>
{
    // Only the MCP endpoint uses this policy. Authenticating through the MCP
    // handler means a missing or rejected token is challenged with
    // WWW-Authenticate: Bearer resource_metadata="...".
    options.AddPolicy(AuthPolicies.Mcp, policy => policy
        .AddAuthenticationSchemes(McpAuthenticationDefaults.AuthenticationScheme)
        .RequireAuthenticatedUser());
});
// </snippet_Policies>

// The business logic both front ends share.
builder.Services.AddSingleton<OrderStore>();

builder.Services.AddMcpServer()
    .WithHttpTransport()
    .AddAuthorizationFilters()
    .WithTools<OrderTools>();

var app = builder.Build();

app.UseAuthentication();
app.UseAuthorization();

// <snippet_Endpoints>
// Existing API: default policy, default (API) scheme.
var api = app.MapGroup("/api").RequireAuthorization();
api.MapGet("/orders", (ClaimsPrincipal user, OrderStore orders) =>
    orders.GetOrdersFor(user.Identity!.Name!));

// MCP endpoint: its own policy and scheme.
app.MapMcp("/mcp").RequireAuthorization(AuthPolicies.Mcp);
// </snippet_Endpoints>

app.Run();

// WebApplicationFactory<TEntryPoint> needs a public entry point.
public partial class Program;
