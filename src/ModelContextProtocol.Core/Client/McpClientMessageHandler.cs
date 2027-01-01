namespace ModelContextProtocol.Client;

/// <summary>
/// Delegate type for handling JSON-RPC messages in a client message filter pipeline.
/// </summary>
/// <param name="context">The message context containing the JSON-RPC message and associated client metadata.</param>
/// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
/// <returns>A task representing the asynchronous operation.</returns>
/// <remarks>
/// This delegate can handle any type of JSON-RPC message, including requests, notifications, responses, and errors.
/// Use this with <see cref="McpClientMessageFilter"/> to implement cross-cutting concerns that apply to all
/// client JSON-RPC traffic, such as logging, metadata propagation, redaction, or request tracing.
/// </remarks>
public delegate Task McpClientMessageHandler(
    McpClientMessageContext context,
    CancellationToken cancellationToken);
