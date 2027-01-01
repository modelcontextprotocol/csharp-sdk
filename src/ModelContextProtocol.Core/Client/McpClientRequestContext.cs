using ModelContextProtocol.Protocol;
using System.Diagnostics.CodeAnalysis;

namespace ModelContextProtocol.Client;

/// <summary>
/// Provides a context container that provides access to the server request parameters and resources for processing an incoming client request.
/// </summary>
/// <typeparam name="TParams">Type of the request parameters specific to the MCP operation.</typeparam>
/// <remarks>
/// The <see cref="McpClientRequestContext{TParams}"/> encapsulates contextual information for handling an
/// incoming server-to-client MCP request, including the deserialized parameters, raw <see cref="JsonRpcRequest"/>,
/// associated <see cref="McpClient"/>, and shared <see cref="McpClientMessageContext.Items"/> dictionary.
/// </remarks>
[Experimental(Experimentals.Extensibility_DiagnosticId, UrlFormat = Experimentals.Extensibility_Url)]
public sealed class McpClientRequestContext<TParams> : McpClientMessageContext
{
    /// <summary>
    /// Initializes a new instance of the <see cref="McpClientRequestContext{TParams}"/> class with the specified client, JSON-RPC request, and request parameters.
    /// </summary>
    /// <param name="client">The client with which this instance is associated.</param>
    /// <param name="jsonRpcRequest">The JSON-RPC request associated with this context.</param>
    /// <param name="parameters">The parameters associated with this request.</param>
    /// <exception cref="ArgumentNullException"><paramref name="client"/> or <paramref name="jsonRpcRequest"/> is <see langword="null"/>.</exception>
    public McpClientRequestContext(McpClient client, JsonRpcRequest jsonRpcRequest, TParams parameters)
        : base(client, jsonRpcRequest)
    {
        Params = parameters;
    }

    /// <summary>Gets or sets the parameters associated with this request.</summary>
    public TParams Params { get; set; }

    /// <inheritdoc/>
    /// <exception cref="ArgumentException">The value is not a <see cref="Protocol.JsonRpcRequest"/>.</exception>
    public override JsonRpcMessage JsonRpcMessage
    {
        get => base.JsonRpcMessage;
        set
        {
            Throw.IfNull(value);
            if (value is not Protocol.JsonRpcRequest)
            {
                throw new ArgumentException($"The message must be a {nameof(Protocol.JsonRpcRequest)}.", nameof(value));
            }

            base.JsonRpcMessage = value;
        }
    }

    /// <summary>
    /// Gets or sets the JSON-RPC request associated with this context.
    /// </summary>
    /// <remarks>
    /// This property provides access to the complete JSON-RPC request that initiated this handler invocation,
    /// including the method name, parameters, request ID, and associated transport metadata.
    /// </remarks>
    /// <exception cref="ArgumentNullException">The value is <see langword="null"/>.</exception>
    public JsonRpcRequest JsonRpcRequest
    {
        get => (JsonRpcRequest)base.JsonRpcMessage;
        set => base.JsonRpcMessage = value;
    }
}
