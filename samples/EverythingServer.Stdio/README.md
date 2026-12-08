# EverythingServer.Stdio

Stdio-based MCP server demonstrating all MCP capabilities using standard input/output communication.

## Overview

This is the stdio transport implementation of the EverythingServer sample. It demonstrates how to build an MCP server that communicates via standard input/output (stdio), which is the most common way to integrate MCP servers with desktop applications and AI assistants.

## Features

The stdio server includes all the same capabilities as the HTTP version:

- Tools (add, echo, long-running operations, etc.)
- Prompts (simple and complex with arguments)
- Resources with subscriptions
- Sampling (LLM integration)
- Logging level management
- Progress reporting
- OpenTelemetry integration

## Protocol Versions

The server negotiates protocol versions up to `2026-07-28`, but the resource subscription and logging level demonstrations use methods that the `2026-07-28` revision removed, so they only work on `2025-11-25` and earlier:

- `resources/subscribe` and `resources/unsubscribe` are rejected on `2026-07-28` (the replacement is `subscriptions/listen` with `resourceSubscriptions`).
- `logging/setLevel` is rejected on `2026-07-28` (the replacement is the per-request `_meta/io.modelcontextprotocol/logLevel` field).
- `subscriptions/listen` grants list-changed notifications, but not `resourceSubscriptions`: the SDK doesn't yet deliver `notifications/resources/updated` on a listen stream ([#1930](https://github.com/modelcontextprotocol/csharp-sdk/issues/1930)), so the server removes them from the request before the SDK acknowledges it (`WithholdListenResourceSubscriptions` in `EverythingServer.Core`). The server still advertises `resources.subscribe` in `server/discover`.

To exercise these demonstrations, pin the client to `2025-11-25`, for example with `McpClientOptions.ProtocolVersion = "2025-11-25"` in the C# SDK. Tools, including sampling through `sampleLLM`, work on both revisions. Native `2026-07-28` support (MRTR and `subscriptions/listen`) is out of scope for this sample.

## Running the Server

```bash
dotnet run --project samples/EverythingServer.Stdio/EverythingServer.Stdio.csproj
```

The server will read JSON-RPC messages from stdin and write responses to stdout. All diagnostic logging is sent to stderr to avoid interfering with the MCP protocol.

OpenTelemetry traces, metrics and logs are exported over OTLP only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set (for example, `http://localhost:4317` for a local collector). Without it, nothing is exported, so the process exits promptly when the client closes stdin.

## Using with MCP Clients

To use this server with an MCP client, configure it to launch the executable:

```json
{
  "mcpServers": {
    "everything-server": {
      "command": "dotnet",
      "args": [
        "run",
        "--project",
        "path/to/samples/EverythingServer.Stdio/EverythingServer.Stdio.csproj"
      ]
    }
  }
}
```

Or if you've published the application:

```json
{
  "mcpServers": {
    "everything-server": {
      "command": "path/to/EverythingServer.Stdio"
    }
  }
}
```

## Architecture

This project uses:
- `EverythingServer.Core` for shared MCP handlers
- Microsoft.Extensions.Hosting for the host builder
- `WithStdioServerTransport()` for stdio communication
- Hosted background services for subscriptions and logging updates
- Console logging configured to write to stderr

## Key Differences from HTTP Version

- **Single Session**: Stdio servers typically handle one session per process
- **Hosted Services**: Background services are registered as hosted services instead of being started per-session
- **Logging**: All logs go to stderr to keep stdout clean for MCP protocol messages
