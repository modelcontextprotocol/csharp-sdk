namespace ModelContextProtocol.Client;

/// <summary>
/// Provides grouped message filter collections for an MCP client.
/// </summary>
public sealed class McpClientMessageFilters
{
    /// <summary>
    /// Gets or sets the filters for all incoming JSON-RPC messages received from the server.
    /// </summary>
    /// <remarks>
    /// <para>
    /// These filters intercept all incoming JSON-RPC messages before they are processed by the client,
    /// including responses, errors, server-initiated requests, and notifications.
    /// </para>
    /// <para>
    /// Filters are applied in registration order, with the first registered filter being the outermost.
    /// If a message filter does not call the next handler in the pipeline, downstream processing for that
    /// message is skipped.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">The value is <see langword="null"/>.</exception>
    public IList<McpClientMessageFilter> IncomingFilters
    {
        get => field ??= [];
        set
        {
            Throw.IfNull(value);
            field = value;
        }
    }

    /// <summary>
    /// Gets or sets the filters for all outgoing JSON-RPC messages sent to the server.
    /// </summary>
    /// <remarks>
    /// <para>
    /// These filters intercept all outgoing JSON-RPC messages before they are sent over the transport,
    /// including requests, notifications, responses to server-initiated requests, and errors.
    /// </para>
    /// <para>
    /// Filters are applied in registration order, with the first registered filter being the outermost.
    /// If a message filter does not call the next handler in the pipeline, the message will not be sent.
    /// Filters may also call the next handler multiple times with different messages to emit additional
    /// client-to-server messages.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">The value is <see langword="null"/>.</exception>
    public IList<McpClientMessageFilter> OutgoingFilters
    {
        get => field ??= [];
        set
        {
            Throw.IfNull(value);
            field = value;
        }
    }
}
