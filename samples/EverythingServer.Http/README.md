# EverythingServer.Http

HTTP-based MCP server demonstrating all MCP capabilities using ASP.NET Core.

## Overview

This is the HTTP transport implementation of the EverythingServer sample. It demonstrates how to build an MCP server that communicates over HTTP with support for:

- Multiple concurrent sessions
- Resource subscriptions with per-session tracking
- Long-running operations with progress reporting
- Sampling (LLM integration)
- Logging level management
- OpenTelemetry integration

## Protocol Versions

This sample uses stateful Streamable HTTP (`SessionMode = HttpServerSessionMode.Stateful`) because sampling, resource subscriptions and the per-session background notifications all rely on a session. Starting with protocol version `2026-07-28`, Streamable HTTP no longer supports sessions, so this server only negotiates protocol versions up to `2025-11-25` and rejects `2026-07-28` requests.

- The C# SDK client falls back to `2025-11-25` automatically when `McpClientOptions.ProtocolVersion` is left unset. A client that pins `2026-07-28` fails to connect.
- Native `2026-07-28` support (MRTR and `subscriptions/listen`) is out of scope for this sample.

## Running the Server

```bash
dotnet run --project samples/EverythingServer.Http/EverythingServer.Http.csproj
```

By default (the `http` launch profile), the server listens on `http://localhost:3001`. Add `--launch-profile https` to also listen on `https://localhost:7133`.

You can configure the port and other settings in `appsettings.json` or via command-line arguments:

```bash
dotnet run --project samples/EverythingServer.Http/EverythingServer.Http.csproj --urls "http://localhost:3000"
```

## Testing the Server

Use the included `EverythingServer.http` file with VS Code's REST Client extension or similar tools to test the endpoints.

## Architecture

This project uses:
- `EverythingServer.Core` for shared MCP handlers
- ASP.NET Core for HTTP hosting
- `WithHttpTransport()` with `RunSessionHandler` for session management
- Background services started per session for subscriptions and logging updates

## Key Features

- **Session Management**: Each HTTP session maintains its own subscription list
- **Resource Subscriptions**: Clients can subscribe to resources and receive periodic updates
- **Logging Messages**: Periodic logging messages at various levels based on server's current logging level
- **Complete MCP Implementation**: All MCP capabilities demonstrated in one server
