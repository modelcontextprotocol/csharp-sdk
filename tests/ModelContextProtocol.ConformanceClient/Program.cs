using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Web;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

// This program expects the following command-line arguments:
// 1. The client conformance test scenario to run (e.g., "tools_call")
// 2. The endpoint URL (e.g., "http://localhost:3001")

if (args.Length < 2)
{
    Console.WriteLine("Usage: dotnet run --project ModelContextProtocol.ConformanceClient.csproj <scenario> [endpoint]");
    return 1;
}

var scenario = args[0];
var endpoint =  args[1];

if (scenario == "auth/2025-03-26-oauth-endpoint-fallback")
{
    // Only the trusted legacy conformance fixture opts into metadata-free endpoint discovery.
    AppContext.SetSwitch("ModelContextProtocol.Authentication.AllowLegacyOAuthMetadataFallback", true);
}

McpClientOptions options = new()
{
    ClientInfo = new()
    {
        Name = "ConformanceClient",
        Version = "1.0.0"
    },
    Handlers = new()
    {
        ElicitationHandler = (request, ct) =>
        {
            // Accept with empty content; the SDK applies schema defaults automatically.
            return new ValueTask<ElicitResult>(new ElicitResult { Action = "accept", Content = new Dictionary<string, System.Text.Json.JsonElement>() });
        },
    },
};

// The default client now prefers the 2026-07-28 protocol (probing with server/discover and
// falling back to an initialize handshake). The "initialize" and "sse-retry" scenarios
// specifically exercise the initialize handshake and SSE resumability (removed in the
// 2026-07-28 protocol) and strictly expect initialize as the first message. The alpha.9
// json-schema-ref-no-deref server also uses a bundled Node transport that rejects the draft
// protocol header before tools/list. Pin these scenarios to the latest stable version.
if (scenario is "initialize" or "sse-retry" or "json-schema-ref-no-deref")
{
    options.ProtocolVersion = "2025-11-25";
}

var consoleLoggerFactory = LoggerFactory.Create(builder =>
{
    builder.AddConsole();
});

// Configure OAuth callback port via environment or pick an ephemeral port.
var callbackPortEnv = Environment.GetEnvironmentVariable("OAUTH_CALLBACK_PORT");
int callbackPort = 0;
if (!string.IsNullOrEmpty(callbackPortEnv) && int.TryParse(callbackPortEnv, out var parsedPort))
{
    callbackPort = parsedPort;
}

if (callbackPort == 0)
{
    var tcp = new TcpListener(IPAddress.Loopback, 0);
    tcp.Start();
    callbackPort = ((IPEndPoint)tcp.LocalEndpoint).Port;
    tcp.Stop();
}

var clientRedirectUri = new Uri($"http://localhost:{callbackPort}/callback");

// Read conformance context for scenarios that provide additional data (e.g., pre-registered credentials).
var conformanceContext = Environment.GetEnvironmentVariable("MCP_CONFORMANCE_CONTEXT");
var parsedConformanceContext = ConformanceContext.Parse(conformanceContext);
var preRegisteredClientId = parsedConformanceContext?.GetString("client_id");
var preRegisteredClientSecret = parsedConformanceContext?.GetString("client_secret");

var oauthOptions = new ModelContextProtocol.Authentication.ClientOAuthOptions
{
    RedirectUri = clientRedirectUri,
    // Configure the metadata document URI for CIMD.
    ClientMetadataDocumentUri = new Uri("https://conformance-test.local/client-metadata.json"),
    AuthorizationCallbackHandler = HandleAuthorizationUrlAsync,
};

if (preRegisteredClientId is not null)
{
    // Use pre-registered credentials instead of DCR.
    oauthOptions.ClientId = preRegisteredClientId;
    oauthOptions.ClientSecret = preRegisteredClientSecret;
}
else
{
    oauthOptions.DynamicClientRegistration = new()
    {
        ClientName = "ProtectedMcpClient",
    };
}

var endpointUri = new Uri(endpoint);
HttpClientTransport clientTransport;
if (scenario is "auth/client-credentials-basic" or "auth/client-credentials-jwt")
{
    var context = parsedConformanceContext
        ?? throw new InvalidOperationException($"Scenario '{scenario}' requires MCP_CONFORMANCE_CONTEXT.");
    var accessToken = await ConformanceOAuthHelpers.AcquireClientCredentialsTokenAsync(
        endpointUri,
        context,
        usePrivateKeyJwt: scenario == "auth/client-credentials-jwt",
        CancellationToken.None);
    clientTransport = new HttpClientTransport(
        new()
        {
            Endpoint = endpointUri,
            TransportMode = HttpTransportMode.StreamableHttp,
        },
        ConformanceOAuthHelpers.CreateBearerHttpClient(accessToken),
        consoleLoggerFactory,
        ownsHttpClient: true);
}
else if (scenario == "auth/enterprise-managed-authorization")
{
    var context = parsedConformanceContext
        ?? throw new InvalidOperationException($"Scenario '{scenario}' requires MCP_CONFORMANCE_CONTEXT.");
    var accessToken = await ConformanceOAuthHelpers.AcquireEnterpriseTokenAsync(
        endpointUri,
        context,
        consoleLoggerFactory,
        CancellationToken.None);
    clientTransport = new HttpClientTransport(
        new()
        {
            Endpoint = endpointUri,
            TransportMode = HttpTransportMode.StreamableHttp,
        },
        ConformanceOAuthHelpers.CreateBearerHttpClient(accessToken),
        consoleLoggerFactory,
        ownsHttpClient: true);
}
else if (scenario == "auth/wif-jwt-bearer")
{
    var context = parsedConformanceContext
        ?? throw new InvalidOperationException($"Scenario '{scenario}' requires MCP_CONFORMANCE_CONTEXT.");
    var accessToken = await ConformanceOAuthHelpers.AcquireWorkloadIdentityTokenAsync(
        endpointUri,
        context,
        CancellationToken.None);
    clientTransport = new HttpClientTransport(
        new()
        {
            Endpoint = endpointUri,
            TransportMode = HttpTransportMode.StreamableHttp,
        },
        ConformanceOAuthHelpers.CreateBearerHttpClient(accessToken),
        consoleLoggerFactory,
        ownsHttpClient: true);
}
else
{
    clientTransport = new HttpClientTransport(new()
    {
        Endpoint = endpointUri,
        TransportMode = HttpTransportMode.StreamableHttp,
        OAuth = oauthOptions,
    }, loggerFactory: consoleLoggerFactory);
}

try
{
    await using var mcpClient = await McpClient.CreateAsync(clientTransport, options, loggerFactory: consoleLoggerFactory);

    bool success = true;

    switch (scenario)
    {
        case "tools_call":
        {
            var tools = await mcpClient.ListToolsAsync();
            Console.WriteLine($"Available tools: {string.Join(", ", tools.Select(t => t.Name))}");

            // Call the "add_numbers" tool
            var toolName = "add_numbers";
            Console.WriteLine($"Calling tool: {toolName}");
            var result = await mcpClient.CallToolAsync(toolName: toolName, arguments: new Dictionary<string, object?>
            {
                { "a", 5 },
                { "b", 10 }
            });
            success &= !(result.IsError == true);
            break;
        }
        case "elicitation-sep1034-client-defaults":
        {
            var tools = await mcpClient.ListToolsAsync();
            Console.WriteLine($"Available tools: {string.Join(", ", tools.Select(t => t.Name))}");
            var toolName = "test_client_elicitation_defaults";
            Console.WriteLine($"Calling tool: {toolName}");
            var result = await mcpClient.CallToolAsync(toolName: toolName, arguments: new Dictionary<string, object?>());
            success &= !(result.IsError == true);
            break;
        }
        case "sse-retry":
        {
            var tools = await mcpClient.ListToolsAsync();
            Console.WriteLine($"Available tools: {string.Join(", ", tools.Select(t => t.Name))}");
            var toolName = "test_reconnection";
            Console.WriteLine($"Calling tool: {toolName}");
            var result = await mcpClient.CallToolAsync(toolName: toolName, arguments: new Dictionary<string, object?>());
            success &= !(result.IsError == true);
            break;
        }
        case "auth/scope-step-up":
        {
            // Just testing that we can authenticate and list tools
            var tools = await mcpClient.ListToolsAsync();
            Console.WriteLine($"Available tools: {string.Join(", ", tools.Select(t => t.Name))}");

            // Call the "test_tool" tool
            var toolName = "test-tool";
            Console.WriteLine($"Calling tool: {toolName}");
            var result = await mcpClient.CallToolAsync(toolName: toolName, arguments: new Dictionary<string, object?>
            {
                { "foo", "bar" },
            });
            success &= !(result.IsError == true);
            break;
        }
        case "auth/scope-retry-limit":
        {
            // Try to list tools - this triggers the auth flow that always fails with 403.
            // The test validates the client doesn't retry indefinitely.
            try
            {
                await mcpClient.ListToolsAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Expected auth failure: {ex.Message}");
            }
            break;
        }
        case "auth/authorization-server-migration":
        {
            await mcpClient.ListToolsAsync();
            await mcpClient.ListToolsAsync();
            break;
        }
        case "auth/client-credentials-basic":
        case "auth/client-credentials-jwt":
        case "auth/enterprise-managed-authorization":
        case "auth/wif-jwt-bearer":
        {
            await mcpClient.ListToolsAsync();
            break;
        }
        case "http-standard-headers":
        {
            // List and call tools to test Mcp-Method and Mcp-Name headers
            var tools = await mcpClient.ListToolsAsync();
            Console.WriteLine($"Available tools: {string.Join(", ", tools.Select(t => t.Name))}");

            var tool = tools.FirstOrDefault(t => t.Name == "test_headers");
            if (tool is not null)
            {
                Console.WriteLine("Calling tool: test_headers");
                var result = await mcpClient.CallToolAsync(toolName: "test_headers", arguments: new Dictionary<string, object?>());
                success &= !(result.IsError == true);
            }

            // List and get prompts to test Mcp-Method and Mcp-Name headers
            var prompts = await mcpClient.ListPromptsAsync();
            Console.WriteLine($"Available prompts: {string.Join(", ", prompts.Select(p => p.Name))}");

            foreach (var prompt in prompts)
            {
                Console.WriteLine($"Getting prompt: {prompt.Name}");
                try
                {
                    await mcpClient.GetPromptAsync(prompt.Name);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Prompt get error (expected for test): {ex.Message}");
                }
            }

            // List and read resources to test Mcp-Name with params.uri
            var resources = await mcpClient.ListResourcesAsync();
            Console.WriteLine($"Available resources: {string.Join(", ", resources.Select(r => r.Uri))}");

            foreach (var resource in resources)
            {
                Console.WriteLine($"Reading resource: {resource.Uri}");
                try
                {
                    await mcpClient.ReadResourceAsync(resource.Uri);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Resource read error (expected for test): {ex.Message}");
                }
            }
            break;
        }
        case "http-custom-headers":
        {
            // List tools to discover x-mcp-header annotations (populates tool cache)
            var tools = await mcpClient.ListToolsAsync();
            Console.WriteLine($"Available tools: {string.Join(", ", tools.Select(t => t.Name))}");

            // Parse conformance context for tool calls
            if (!string.IsNullOrEmpty(conformanceContext))
            {
                using var contextDoc = JsonDocument.Parse(conformanceContext);

                // Support both "toolCalls" (array) and legacy "toolCall" (single object)
                var toolCallElements = new List<JsonElement>();
                if (contextDoc.RootElement.TryGetProperty("toolCalls", out var toolCallsArray) &&
                    toolCallsArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in toolCallsArray.EnumerateArray())
                    {
                        toolCallElements.Add(item);
                    }
                }
                else if (contextDoc.RootElement.TryGetProperty("toolCall", out var toolCallEl))
                {
                    toolCallElements.Add(toolCallEl);
                }

                foreach (var toolCallEl in toolCallElements)
                {
                    var toolName = toolCallEl.TryGetProperty("name", out var nameEl)
                        ? nameEl.GetString() ?? "test_custom_headers"
                        : "test_custom_headers";

                    Dictionary<string, object?> toolCallArgs = new();
                    if (toolCallEl.TryGetProperty("arguments", out var argsEl))
                    {
                        foreach (var prop in argsEl.EnumerateObject())
                        {
                            object? value = prop.Value.ValueKind switch
                            {
                                JsonValueKind.String => prop.Value.GetString(),
                                JsonValueKind.Number => prop.Value.TryGetInt64(out var l) ? l : prop.Value.GetDouble(),
                                JsonValueKind.True => true,
                                JsonValueKind.False => false,
                                JsonValueKind.Null => null,
                                _ => prop.Value.GetRawText(),
                            };
                            toolCallArgs[prop.Name] = value;
                        }
                    }

                    Console.WriteLine($"Calling tool: {toolName} with {toolCallArgs.Count} arguments");
                    var result = await mcpClient.CallToolAsync(toolName: toolName, arguments: toolCallArgs);
                    success &= !(result.IsError == true);
                }
            }
            break;
        }
        case "http-invalid-tool-headers":
        {
            // List tools — the client should filter out tools with invalid x-mcp-header annotations
            var tools = await mcpClient.ListToolsAsync();
            Console.WriteLine($"Available tools after filtering: {string.Join(", ", tools.Select(t => t.Name))}");

            // Only call valid_tool — invalid tools should have been excluded
            var validTool = tools.FirstOrDefault(t => t.Name == "valid_tool");
            if (validTool is not null)
            {
                Console.WriteLine("Calling valid_tool");
                var result = await mcpClient.CallToolAsync(toolName: "valid_tool", arguments: new Dictionary<string, object?>
                {
                    { "region", "us-east1" }
                });
                success &= !(result.IsError == true);
            }
            else
            {
                Console.WriteLine("ERROR: valid_tool was not found in the filtered tool list");
                success = false;
            }
            break;
        }
        case "json-schema-ref-no-deref":
        {
            // SEP-2106: listing tools must not dereference network $refs in a tool's
            // inputSchema — the scenario's canary endpoint observes any such fetch.
            await mcpClient.ListToolsAsync();
            break;
        }
        case "sep-2322-client-request-state":
        {
            // SEP-2322 (MRTR): drive the client's input-required auto-loop. The mock
            // inspects the raw tools/call params: requestState echoed byte-exact (and
            // omitted when the server sent none), a fresh JSON-RPC id per retry, no
            // MRTR params bleeding into the unrelated call, and a missing resultType
            // parsing as a terminal (complete) result.
            await mcpClient.ListToolsAsync();
            await mcpClient.CallToolAsync(toolName: "test_mrtr_echo_state", arguments: new Dictionary<string, object?>());
            await mcpClient.CallToolAsync(toolName: "test_mrtr_unrelated", arguments: new Dictionary<string, object?>());
            await mcpClient.CallToolAsync(toolName: "test_mrtr_no_state", arguments: new Dictionary<string, object?>());
            await mcpClient.CallToolAsync(toolName: "test_mrtr_no_result_type", arguments: new Dictionary<string, object?>());
            break;
        }
        default:
            // No extra processing for other scenarios
            break;
    }

    // Exit code 0 on success, 1 on failure
    return success ? 0 : 1;
}
catch (Exception ex)
{
    // Report the error to stderr and exit with a non-zero code rather than
    // crashing the process with an unhandled exception. An unhandled exception
    // generates a crash dump which can abort the parent test host.
    Console.Error.WriteLine($"Conformance client failed: {ex}");
    return 1;
}

// Copied from ProtectedMcpClient sample
// Simulate a user opening the browser and logging in
// Copied from OAuthTestBase
static async Task<AuthorizationResult?> HandleAuthorizationUrlAsync(
    AuthorizationCallbackContext authorizationContext,
    CancellationToken cancellationToken)
{
    var authorizationUrl = authorizationContext.AuthorizationUri;

    Console.WriteLine("Starting OAuth authorization flow...");
    Console.WriteLine($"Simulating opening browser to: {authorizationUrl}");

    using var handler = new HttpClientHandler()
    {
        AllowAutoRedirect = false,
    };
    using var httpClient = new HttpClient(handler);
    using var redirectResponse = await httpClient.GetAsync(authorizationUrl, cancellationToken);
    var location = redirectResponse.Headers.Location;

    if (location is not null && !string.IsNullOrEmpty(location.Query))
    {
        // Parse query string to extract "code", "state", and "iss" parameters
        var query = location.Query.TrimStart('?');
        string? code = null;
        string? state = null;
        string? iss = null;
        foreach (var pair in query.Split('&'))
        {
            var parts = pair.Split('=', 2);
            if (parts.Length == 2)
            {
                if (parts[0] == "code")
                {
                    code = HttpUtility.UrlDecode(parts[1]);
                }
                else if (parts[0] == "state")
                {
                    state = HttpUtility.UrlDecode(parts[1]);
                }
                else if (parts[0] == "iss")
                {
                    iss = HttpUtility.UrlDecode(parts[1]);
                }
            }
        }

        if (code is not null)
        {
            return new AuthorizationResult { Code = code, State = state, Iss = iss };
        }
    }

    return null;
}
