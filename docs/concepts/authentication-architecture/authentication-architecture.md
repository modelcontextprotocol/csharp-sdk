---
title: Adding MCP to an Authenticated App
author: gitshrini
description: How to add an MCP endpoint to an ASP.NET Core app that already has authentication, including separate JWT schemes, Entra ID app registrations, and tool authorization.
uid: authentication-architecture
---

# Adding MCP to an Authenticated App

Most MCP servers built with ASP.NET Core don't start from an empty project. They are added to an app that already has a REST API, an authentication setup, and an app registration in an identity provider such as Microsoft Entra ID. This article covers the decisions that come up in that situation:

- Whether the MCP endpoint should live in the same app as the existing API.
- How to run a separate JWT bearer scheme for MCP next to the API's scheme.
- Whether MCP clients should use the API's app registration or a dedicated one.
- How to control which tools a caller can see and call.

It doesn't cover the OAuth flow between an MCP client and the authorization server. For how a server advertises its protected resource metadata and how clients discover it, see the [ProtectedMcpServer sample](https://github.com/modelcontextprotocol/csharp-sdk/tree/main/samples/ProtectedMcpServer). For reading the caller's identity inside tools, see [Identity and Role Propagation](xref:identity).

The code in this article comes from a [sample app](https://github.com/modelcontextprotocol/csharp-sdk/tree/main/docs/concepts/authentication-architecture/samples) with an `/api/orders` endpoint and an MCP endpoint at `/mcp` in the same project, plus integration tests for each behavior described here.

## One project or two

Calling `MapMcp()` in the app that already hosts your controllers or minimal API endpoints is the simplest option, and it's usually the right place to start:

- The tools call the same services the API uses, through the same dependency injection container.
- There is one deployment, one set of configuration, and one place to look when something fails.

Moving MCP into its own host makes sense when one of these applies:

- **Scaling.** MCP traffic from agents can be bursty and long-running in a way the API's traffic isn't. A separate host scales on its own.
- **Blast radius.** A tool that misbehaves, or a dependency added only for MCP, can't take the API down with it.
- **Release cadence.** Tool descriptions and schemas tend to change more often than a versioned REST contract.
- **Network exposure.** The MCP endpoint might need to be reachable from places the API isn't, or the other way around.

If you split, move the business logic into a class library that both hosts reference. Keep the authentication setup in each host, because each host validates tokens for its own audience. The sample keeps everything in one project but puts the shared logic in `OrderStore`, which both `/api/orders` and the MCP tools use.

## Two JWT bearer schemes side by side

The API and the MCP endpoint should not accept the same tokens. A token issued for your REST API shouldn't work against the MCP endpoint, and a token issued to an MCP client shouldn't work against the API. That's also why the MCP authorization spec asks servers to validate that a token was issued for them specifically. In ASP.NET Core that means two JWT bearer schemes with different audiences.

[!code-csharp[](samples/server/Program.cs?name=snippet_Schemes)]

A few things to note:

- `AddJwtBearer(name)` binds `Authority`, `ValidAudiences`, `ValidIssuers`, and `SigningKeys` from `Authentication:Schemes:<name>`. Each scheme gets its own section, so each has its own audience:

  ```json
  {
    "Authentication": {
      "Schemes": {
        "Api": {
          "Authority": "https://login.microsoftonline.com/<tenant-id>/v2.0",
          "ValidAudiences": [ "<api-client-id>" ]
        },
        "McpBearer": {
          "Authority": "https://login.microsoftonline.com/<tenant-id>/v2.0",
          "ValidAudiences": [ "<mcp-client-id>" ]
        }
      }
    }
  }
  ```

- `AddMcp()` registers the MCP authentication handler. It doesn't validate tokens itself. It serves the protected resource metadata document at `/.well-known/oauth-protected-resource/<path>` and adds `resource_metadata` to the `WWW-Authenticate` header on a 401. For authentication it forwards to the scheme in `ForwardAuthenticate`, which defaults to `"Bearer"`. When your JWT scheme for MCP has a different name, set `ForwardAuthenticate` to it.
- `DefaultScheme` stays on the API's scheme, so existing endpoints that call `RequireAuthorization()` or use `[Authorize]` behave exactly as before.

Then add a policy that authenticates through the MCP handler, and apply it only to the MCP endpoint:

[!code-csharp[](samples/server/Program.cs?name=snippet_Policies)]

[!code-csharp[](samples/server/Program.cs?name=snippet_Endpoints)]

Because the MCP policy lists its own authentication scheme, the authorization middleware authenticates `/mcp` requests with that scheme only. The result of the default scheme is replaced, so a valid API token doesn't authenticate the caller at `/mcp`. When authentication fails, the challenge goes through the MCP handler, which is what makes the client see `resource_metadata` and start the OAuth flow. If the policy listed the JWT scheme directly, the challenge would be a plain `WWW-Authenticate: Bearer` with no metadata URL.

> [!NOTE]
> You don't need a policy scheme with a `ForwardDefaultSelector` for this. A selector that inspects the token's `aud` claim works, but it reads the token before it's validated and spreads the routing decision across two places. Choosing the scheme per endpoint keeps it next to `MapMcp()`.

## Entra ID app registrations

There are two reasonable setups.

**One registration, separate scopes.** Add a scope such as `mcp.tools` to the API's existing registration and list it in `ScopesSupported`. MCP clients request that scope. This is the smallest change, but tokens for the API and for MCP have the same audience, the API's client ID. Separate JWT schemes can't tell them apart by audience, so you need to check the `scp` claim on each side instead, and a token with both scopes works against both.

**A dedicated registration for MCP.** Register the MCP endpoint as its own application with its own scopes and app roles. Tokens for MCP carry its client ID as the audience, so the scheme setup above keeps the two apart without any extra checks. Consent, app roles, and Conditional Access policies can also be managed separately for agents. The sample assumes this setup, and it's the better fit once the MCP endpoint is used outside your own team.

Either way, keep these in mind:

- With v2.0 access tokens, `aud` is the application's client ID. With v1.0 tokens, it's the Application ID URI. Put the value your tokens actually carry in `ValidAudiences`. The `requestedAccessTokenVersion` setting in the app manifest controls which version is issued.
- Entra ID determines the token's audience from the requested scope, not from the server URL. List full scope values such as `api://<client-id>/mcp.tools` in `ScopesSupported`, so clients request a scope that maps to your registration.
- If the MCP endpoint needs to call downstream APIs as the user, use the on-behalf-of flow from the MCP registration. Don't forward the incoming token.

## Authorization inside tools

Endpoint authorization decides whether a caller can reach `/mcp` at all. Inside the endpoint, use app roles or scopes to decide which tools each caller gets. With `AddAuthorizationFilters()`, `[Authorize]` attributes on tools remove those tools from `tools/list` for callers who don't meet the requirement, and reject `tools/call` for them:

[!code-csharp[](samples/server/Tools/OrderTools.cs?name=snippet_Tools)]

The sample maps the `name` and `roles` claims as Entra ID issues them (`MapInboundClaims = false`), so `[Authorize(Roles = "Orders.Admin")]` matches the app role name from the registration.

Tool-level `[Authorize]` evaluates the user that the endpoint already authenticated. An `AuthenticationSchemes` value on a tool's attribute doesn't trigger another authentication, so put scheme selection on the endpoint, as shown earlier. For more on `ClaimsPrincipal` injection and filters, see [Identity and Role Propagation](xref:identity) and [Filters](xref:filters).

## Local development and testing

`dotnet user-jwts` creates signed tokens for local development and writes the issuer, audience, and signing key into the scheme's configuration in `appsettings.Development.json` and user secrets. Create one token per scheme:

```bash
dotnet user-jwts create --scheme Api --audience <api-client-id> --claim name=Alice
dotnet user-jwts create --scheme McpBearer --audience <mcp-client-id> --claim name=Alice --claim roles=Orders.Admin
```

Two details matter here:

- `--name` and `--role` add `unique_name` and `role` claims. The sample keeps Entra ID's claim names (`name` and `roles`), so it passes them with `--claim` instead.
- `user-jwts` only writes `ValidAudiences` and `ValidIssuer`. If `Authority` is set in a configuration file that's still loaded in development, the JWT handler tries to download signing keys from it and rejects the local tokens. The sample keeps the Entra ID settings out of `appsettings.json` for that reason. Put them in environment-specific configuration or in your deployment settings.

The sample's tests use the same configuration shape with an in-memory signing key and `WebApplicationFactory`. They check that each endpoint rejects the other's tokens, that `/mcp` challenges with `resource_metadata`, that `ClaimsPrincipal` is injected into tools, and that role-protected tools are filtered. For more on testing an MCP server this way, see [Transports](xref:transports).
