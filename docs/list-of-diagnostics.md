---
uid: list-of-diagnostics
---

# List of Diagnostics Produced by MCP C# SDK

This document provides information about each of the diagnostics produced by the MCP C# SDK analyzers and source generators.

## Analyzer diagnostics

Analyzer diagnostic IDs are in the format `MCP###`.

| Diagnostic ID | Description                                                       |
|:--------------|:------------------------------------------------------------------|
| `MCP001`      | Invalid XML documentation for MCP method                          |
| `MCP002`      | MCP method must be partial to generate `[Description]` attributes |

## Experimental APIs

Experimental diagnostic IDs are in the format `MCPEXP###`.

As new functionality is introduced to this SDK, new in-development APIs are marked as being experimental. Experimental APIs offer no compatibility guarantees and can change without notice. They are usually published in order to gather feedback before finalizing a design.

You may use experimental APIs in your application, but we advise against using these APIs in production scenarios as they may not be fully tested nor fully reliable. Additionally, we strongly recommend that library authors do not publish versions of their libraries that depend on experimental APIs as this will quite possibly lead to future breaking changes and diamond problems.

If you use experimental APIs, you will get one of the diagnostics shown below. The diagnostic is there to let you know you're using such an API so that you can avoid accidentally depending on experimental features. You can suppress these diagnostics if desired.

| Diagnostic ID | Description |
| :------------ | :---------- |
| `MCPEXP001` | Experimental APIs tied to MCP specification features. Reuse this ID for newly introduced experimental spec features, and add feature-specific messages/URLs in `Experimentals`. |
| `MCPEXP002` | Experimental SDK extensibility APIs used to implement features in standalone packages without requiring Core to understand those features. For example, the Tasks package uses these APIs to extend the SDK while keeping the Tasks concept out of Core. This includes `McpClient`/`McpServer` subclassing, custom request handlers, alternate handlers and filters, client request filters (`McpClientOptions.RequestFilters`), Trace log redactors (`McpLogRedaction`), outgoing request interception, and `RunSessionHandler`. It also covers `McpClientTool.WithResultMarshaling`, which is experimental while its delegate signature, its relationship to `ReturnJsonSchema`, and its error signaling are validated by host feedback. These APIs remain experimental until additional extensibility scenarios validate the design. |
| `MCPEXP003` | Experimental MCP Apps extension APIs. MCP Apps is the first official MCP extension (`io.modelcontextprotocol/ui`), enabling servers to deliver interactive UIs inside AI clients (see [MCP Apps specification](https://github.com/modelcontextprotocol/ext-apps/blob/main/specification/2026-01-26/apps.mdx)). |
| `MCPEXP005` | Experimental MCP Skills extension APIs (`io.modelcontextprotocol/skills`). The extension and its C# APIs are subject to change. |
| `MCPEXP006` | Experimental MCP Files extension APIs (`io.modelcontextprotocol/files`): file arguments, inline and out-of-band uploads, and downloads. The [extension specification](https://github.com/modelcontextprotocol/experimental-ext-file-uploads/blob/de5d3fb0e82cbc6ed3c5f2644704f6d81897106b/specification/draft/file-uploads.md) is a draft and its C# APIs are subject to change. |

The experimental `McpServerRequestHandler.Handler` property now uses
`McpRequestHandler<JsonNode?, JsonNode?>` rather than
`Func<JsonRpcRequest, CancellationToken, ValueTask<JsonNode?>>`. This is an intentional **source- and
binary-breaking change** to the `MCPEXP002` extensibility API, not a compatibility adapter. Extension packages
compiled against the previous property signature must be rebuilt against the updated Core package, even when
their handler lambda still compiles without source changes. Explicitly typed handler methods must change their
first parameter from `JsonRpcRequest` to `RequestContext<JsonNode?>`.

Read operation arguments from `context.Params`. Composed handlers can replace this value without changing
`context.JsonRpcRequest.Params`; the raw request remains available through `context.JsonRpcRequest` for
envelope and transport information. Handlers also receive the request-bound `context.Server` and
`context.Services`, and use the same service scope lifecycle as built-in handlers, honoring
`McpServerOptions.ScopeRequests`. They still control JSON serialization and bypass the typed request filters.

### MCPEXP005

All public APIs in `ModelContextProtocol.Extensions.Skills` are experimental and subject to change.
SEP-2640 is Final, but the [Skills extension specification](https://github.com/modelcontextprotocol/ext-skills/blob/main/specification/beta/skills.mdx)
is Beta under the [extension lifecycle](https://modelcontextprotocol.io/seps/3392-extension-lifecycle).
Suppress `MCPEXP005` specifically in projects that intentionally consume these APIs, for example:

```xml
<NoWarn>$(NoWarn);MCPEXP005</NoWarn>
```

This diagnostic is separate from the `MCPEXP002` Core extensibility APIs used to implement the extension.

### MCPEXP006

All public APIs in `ModelContextProtocol.Extensions.Files` are experimental. The Files extension is an experimental draft of the File Uploads Working Group and is not yet part of the MCP specification. Suppress `MCPEXP006` specifically in projects that intentionally consume these APIs:

```xml
<NoWarn>$(NoWarn);MCPEXP006</NoWarn>
```

## Obsolete APIs

Obsolete diagnostic IDs are in the format `MCP9###`.

When APIs are marked as obsolete, a diagnostic is emitted to warn users that the API will be removed in a future version. Diagnostic IDs are never reused, even after an obsolete API has been removed, to avoid suppressing warnings for different APIs.

| Diagnostic ID | Status | Description |
| :------------ | :----- | :---------- |
| `MCP9001` | In place | The `EnumSchema` and `LegacyTitledEnumSchema` APIs are deprecated as of specification version 2025-11-25. Use the current schema APIs instead. |
| `MCP9002` | Removed | The `AddXxxFilter` extension methods on `IMcpServerBuilder` (for example, `AddListToolsFilter`, `AddCallToolFilter`, `AddIncomingMessageFilter`) were superseded by `WithRequestFilters()` and `WithMessageFilters()`. |
| `MCP9003` | In place | The `RequestContext<TParams>(McpServer, JsonRpcRequest)` constructor is obsolete. Use the overload that accepts a `parameters` argument: `RequestContext<TParams>(McpServer, JsonRpcRequest, TParams)`. |
| `MCP9004` | In place | <xref:ModelContextProtocol.AspNetCore.HttpServerTransportOptions.EnableLegacySse> opts into the legacy SSE transport which has no built-in HTTP-level backpressure. Use Streamable HTTP instead. See [Stateless and Stateful — Legacy SSE transport](xref:stateless#legacy-sse-transport) for details. |
| `MCP9005` | In place | The Roots, Sampling, and Logging features are deprecated as of specification version 2026-07-28 and may be removed in a future version. See [SEP-2577](https://github.com/modelcontextprotocol/modelcontextprotocol/pull/2577) for more information. |
| `MCP9006` | In place | The stateful Streamable HTTP configuration knobs on <xref:ModelContextProtocol.AspNetCore.HttpServerTransportOptions> — `EventStreamStore`, `SessionMigrationHandler`, `PerSessionExecutionContext`, `IdleTimeout`, and `MaxIdleSessionCount` — only apply when the request is served with a session. Starting with the `2026-07-28` protocol revision, Streamable HTTP no longer supports sessions, and the SDK now defaults `SessionMode` to `HttpServerSessionMode.Stateless`. These options remain available for back-compat with the legacy stateful Streamable HTTP transport but new code should target the stateless path. |
| `MCP9007` | In place | `AuthorizationRedirectDelegate` and `ClientOAuthOptions.AuthorizationRedirectDelegate` are retained for source and binary compatibility but cannot provide the authorization-response state or RFC 9207 issuer. State and issuer validation are skipped when these APIs are used. Use `ClientOAuthOptions.AuthorizationCallbackHandler` for response-bound, issuer-aware authorization flows. |
