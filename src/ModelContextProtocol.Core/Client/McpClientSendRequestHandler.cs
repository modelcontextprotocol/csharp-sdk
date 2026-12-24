using ModelContextProtocol.Protocol;
using System.Diagnostics.CodeAnalysis;

namespace ModelContextProtocol.Client;

/// <summary>
/// Sends one JSON-RPC request from a client to the server and returns the server's response.
/// </summary>
/// <param name="client">The client that sends the request.</param>
/// <param name="request">The request to send.</param>
/// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
/// <returns>The server's response.</returns>
[Experimental(Experimentals.Extensibility_DiagnosticId, UrlFormat = Experimentals.Extensibility_Url)]
public delegate ValueTask<JsonRpcResponse> McpClientSendRequestHandler(
    McpClient client, JsonRpcRequest request, CancellationToken cancellationToken);
