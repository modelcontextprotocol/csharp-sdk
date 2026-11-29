namespace ModelContextProtocol.Client;

/// <summary>
/// Delegate type for applying filters to client JSON-RPC messages.
/// </summary>
/// <param name="next">The next message handler in the pipeline.</param>
/// <returns>The next message handler wrapped with the filter.</returns>
/// <remarks>
/// <para>
/// Message filters allow you to intercept and process JSON-RPC messages before they are dispatched to
/// client handlers or pending requests (incoming), or before they are sent to the server (outgoing).
/// This is useful for implementing cross-cutting concerns that need to apply to all message types,
/// such as logging, metadata propagation, redaction, or request tracing.
/// </para>
/// <para>
/// Filters are applied in the order they are registered, with the first registered filter being the outermost.
/// Each filter receives the next handler in the pipeline and can choose to:
/// <list type="bullet">
/// <item><description>Call the next handler to continue processing (<c>await next(context, cancellationToken)</c>).</description></item>
/// <item><description>Modify or replace <see cref="McpClientMessageContext.JsonRpcMessage"/> before calling <paramref name="next"/>.</description></item>
/// <item><description>Skip downstream handlers or suppress a notification by not calling <paramref name="next"/>.</description></item>
/// <item><description>Perform operations before and/or after calling <paramref name="next"/>.</description></item>
/// <item><description>Catch and handle exceptions from inner handlers.</description></item>
/// </list>
/// </para>
/// </remarks>
public delegate McpClientMessageHandler McpClientMessageFilter(
    McpClientMessageHandler next);
