# stdio-to-HTTP Bridge Sample

Demonstrates forwarding MCP messages between a client that launches its servers over stdio and a
server that is reachable over Streamable HTTP.

```
MCP client  <-- stdin/stdout -->  StdioToHttpBridge  <-- Streamable HTTP -->  MCP server
```

Many MCP clients can connect to Streamable HTTP servers directly; prefer that when it is available.
A bridge is useful when a client or its environment only allows stdio servers, or when the
connection needs something the client can't configure, such as a custom header.

The bridge works on the `ITransport` layer, without an `McpClient` or `McpServer`. It doesn't
interpret tools, prompts, or resources, so it doesn't need to change when the server does.

## Run

Start an HTTP server, for example:

```bash
dotnet run --project samples/EverythingServer.Http/EverythingServer.Http.csproj --urls "http://localhost:3001"
```

Build the bridge, then configure the MCP client to launch it:

```bash
dotnet build samples/StdioToHttpBridge/StdioToHttpBridge.csproj
```

```json
{
  "mcpServers": {
    "everything-over-http": {
      "command": "dotnet",
      "args": [
        "run",
        "--no-build",
        "--project",
        "path/to/samples/StdioToHttpBridge/StdioToHttpBridge.csproj",
        "--",
        "http://localhost:3001"
      ],
      "env": {
        "MCP_API_KEY": "<optional key>"
      }
    }
  }
}
```

| Setting | Description |
|---|---|
| First argument, or `MCP_URL` | The MCP endpoint of the HTTP server. |
| `MCP_API_KEY` | Optional. Sent as the `X-API-Key` header. Change the header in `Program.cs` if your server expects another one. |

Use an `https` endpoint for anything other than local development, especially with an API key.

## Key files

- [`Program.cs`](Program.cs) — the entire sample: configuration, the two forwarding loops, error
  reporting, and shutdown.

## Notes

- **Requests are forwarded concurrently.** Sending a request over Streamable HTTP completes only when
  its response arrives. Waiting for it before reading the next stdio message would block cancellation,
  and would deadlock when the server sends an elicitation or sampling request during a tool call.
- **`initialize` and `server/discover` are the exception.** The HTTP transport learns the session ID
  and protocol version from them, so the bridge completes them before it forwards anything else.
- **HTTP failures become JSON-RPC errors.** Otherwise, the client would wait for a response that never
  arrives.
- **Logs go to stderr.** stdout is reserved for MCP messages.
- **The bridge exits when either side closes**, including when the HTTP session expires.

## Limitations

- Tools that declare `x-mcp-header` parameters can't be called with protocol version `2026-07-28` or
  later. Those calls need `Mcp-Param-*` headers derived from the tool's schema, which `McpClient` adds
  but a raw transport doesn't.
- OAuth isn't configured. See the [ProtectedMcpClient](../ProtectedMcpClient) sample for
  `HttpClientTransportOptions.OAuth`.
