using ModelContextProtocol.Protocol;

namespace ModelContextProtocol.Client;

/// <summary>
/// Provides a context container that provides access to the client and resources for processing a JSON-RPC message.
/// </summary>
/// <remarks>
/// <para>
/// The <see cref="McpClientMessageContext"/> encapsulates contextual information for handling any JSON-RPC message,
/// including requests, responses, notifications, and errors.
/// </para>
/// <para>
/// This type is typically received as a parameter in message filter delegates registered via
/// <see cref="McpClientFilters.Message"/>'s <see cref="McpClientMessageFilters.IncomingFilters"/> or
/// <see cref="McpClientMessageFilters.OutgoingFilters"/> collections.
/// </para>
/// </remarks>
public class McpClientMessageContext
{
    private JsonRpcMessage _jsonRpcMessage;

    /// <summary>
    /// Initializes a new instance of the <see cref="McpClientMessageContext"/> class with the specified client and JSON-RPC message.
    /// </summary>
    /// <param name="client">The client with which this instance is associated.</param>
    /// <param name="jsonRpcMessage">The JSON-RPC message associated with this context.</param>
    /// <exception cref="ArgumentNullException"><paramref name="client"/> or <paramref name="jsonRpcMessage"/> is <see langword="null"/>.</exception>
    public McpClientMessageContext(McpClient client, JsonRpcMessage jsonRpcMessage)
    {
        Throw.IfNull(client);
        Throw.IfNull(jsonRpcMessage);

        Client = client;
        _jsonRpcMessage = jsonRpcMessage;
    }

    /// <summary>Gets or sets the client with which this instance is associated.</summary>
    /// <remarks>
    /// Message filters also run during connection establishment (<c>server/discover</c> and <c>initialize</c>).
    /// During those handshake messages, <see cref="McpClient.ServerCapabilities"/> and
    /// <see cref="McpClient.ServerInfo"/> are not yet populated and will throw
    /// <see cref="InvalidOperationException"/> until connection completes.
    /// </remarks>
    /// <exception cref="ArgumentNullException">The value is <see langword="null"/>.</exception>
    public McpClient Client
    {
        get => field;
        set
        {
            Throw.IfNull(value);
            field = value;
        }
    }

    /// <summary>
    /// Gets or sets a key/value collection that can be used to share data within the scope of this message.
    /// </summary>
    /// <remarks>
    /// This dictionary is shared with the <see cref="Protocol.JsonRpcMessageContext.Items"/> property
    /// on the underlying <see cref="JsonRpcMessage"/>, ensuring that data set in message filters
    /// flows through to downstream filters and handlers.
    /// </remarks>
    public IDictionary<string, object?> Items
    {
        get
        {
            JsonRpcMessage.Context ??= new();
            return JsonRpcMessage.Context.Items ??= new Dictionary<string, object?>();
        }
        set
        {
            JsonRpcMessage.Context ??= new();
            JsonRpcMessage.Context.Items = value;
        }
    }

    /// <summary>
    /// Gets or sets the JSON-RPC message associated with this context.
    /// </summary>
    /// <remarks>
    /// This property provides access to the complete JSON-RPC message,
    /// including the method name (for requests and notifications), request ID (for requests and responses),
    /// and associated transport metadata. Replacing this property substitutes the message passed to
    /// downstream filters and handlers or sent over the transport. If the replacement message has a
    /// <see langword="null"/> <see cref="JsonRpcMessage.Context"/>, the previous message's
    /// <see cref="JsonRpcMessage.Context"/> (including <see cref="Items"/> and transport metadata) is preserved.
    /// </remarks>
    /// <exception cref="ArgumentNullException">The value is <see langword="null"/>.</exception>
    public virtual JsonRpcMessage JsonRpcMessage
    {
        get => _jsonRpcMessage;
        set
        {
            Throw.IfNull(value);
            if (!ReferenceEquals(value, _jsonRpcMessage) && _jsonRpcMessage.Context is { } previousContext && value.Context is null)
            {
                value.Context = previousContext;
            }

            _jsonRpcMessage = value;
        }
    }
}
