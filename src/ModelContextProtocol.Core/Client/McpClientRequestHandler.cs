using ModelContextProtocol.Protocol;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace ModelContextProtocol.Client;

/// <summary>
/// Represents a custom request handler that can be registered with the MCP client to handle
/// arbitrary server-initiated JSON-RPC methods.
/// </summary>
/// <remarks>
/// <para>
/// Custom request handlers are registered via <see cref="McpClientOptions.RequestHandlers"/> and
/// are invoked when a JSON-RPC request with the matching <see cref="Method"/> is received from the server.
/// The handler receives a <see cref="McpClientRequestContext{TParams}"/> with raw JSON parameters and returns a
/// serialized <see cref="JsonNode"/> response, giving extensions full control over request and response serialization.
/// </para>
/// <para>
/// Use <see cref="Create{TParams, TResult}(string, Func{McpClientRequestContext{TParams}, CancellationToken, ValueTask{TResult}}, JsonSerializerOptions?)"/>
/// or <see cref="Create{TParams, TResult}(string, Func{McpClientRequestContext{TParams}, CancellationToken, ValueTask{TResult}}, JsonTypeInfo{TParams}, JsonTypeInfo{TResult})"/>
/// to register a strongly-typed handler that automatically deserializes parameters and serializes results.
/// </para>
/// </remarks>
[Experimental(Experimentals.Extensibility_DiagnosticId, UrlFormat = Experimentals.Extensibility_Url)]
public sealed class McpClientRequestHandler
{
    /// <summary>
    /// Gets the JSON-RPC method name this handler responds to.
    /// </summary>
    public required string Method { get; init; }

    /// <summary>
    /// Gets the handler function that processes incoming requests for the specified method.
    /// </summary>
    /// <remarks>
    /// The handler receives the raw JSON parameters in <see cref="McpClientRequestContext{TParams}.Params"/> and the
    /// full <see cref="JsonRpcRequest"/> in <see cref="McpClientRequestContext{TParams}.JsonRpcRequest"/>.
    /// It returns a serialized <see cref="JsonNode"/> response, or <see langword="null"/> for void methods.
    /// </remarks>
    public required Func<McpClientRequestContext<JsonNode?>, CancellationToken, ValueTask<JsonNode?>> Handler { get; init; }

    /// <summary>
    /// Creates a strongly-typed custom request handler for the specified method.
    /// </summary>
    /// <typeparam name="TParams">The type of the request parameters to deserialize from JSON.</typeparam>
    /// <typeparam name="TResult">The type of the response result to serialize to JSON.</typeparam>
    /// <param name="method">The JSON-RPC method name this handler responds to.</param>
    /// <param name="handler">The handler function that processes incoming requests for <paramref name="method"/>.</param>
    /// <param name="serializerOptions">
    /// The <see cref="JsonSerializerOptions"/> used to deserialize parameters and serialize results.
    /// If <see langword="null"/>, <see cref="McpJsonUtilities.DefaultOptions"/> is used.
    /// </param>
    /// <returns>A configured <see cref="McpClientRequestHandler"/> instance.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="method"/> or <paramref name="handler"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="method"/> is empty or composed entirely of whitespace.</exception>
    /// <remarks>
    /// If incoming request parameters cannot be deserialized to <typeparamref name="TParams"/>, an
    /// <see cref="McpProtocolException"/> with <see cref="McpErrorCode.InvalidParams"/> is thrown and
    /// returned to the server as a JSON-RPC invalid-params error.
    /// </remarks>
    public static McpClientRequestHandler Create<TParams, TResult>(
        string method,
        Func<McpClientRequestContext<TParams?>, CancellationToken, ValueTask<TResult>> handler,
        JsonSerializerOptions? serializerOptions = null)
    {
        Throw.IfNullOrWhiteSpace(method);
        Throw.IfNull(handler);

        serializerOptions ??= McpJsonUtilities.DefaultOptions;
        serializerOptions.MakeReadOnly();

        return Create(
            method,
            handler,
            serializerOptions.GetTypeInfo<TParams>(),
            serializerOptions.GetTypeInfo<TResult>());
    }

    /// <summary>
    /// Creates a strongly-typed custom request handler for the specified method using explicit JSON type metadata.
    /// </summary>
    /// <typeparam name="TParams">The type of the request parameters to deserialize from JSON.</typeparam>
    /// <typeparam name="TResult">The type of the response result to serialize to JSON.</typeparam>
    /// <param name="method">The JSON-RPC method name this handler responds to.</param>
    /// <param name="handler">The handler function that processes incoming requests for <paramref name="method"/>.</param>
    /// <param name="paramsTypeInfo">The JSON type metadata used to deserialize incoming request parameters.</param>
    /// <param name="resultTypeInfo">The JSON type metadata used to serialize the handler result.</param>
    /// <returns>A configured <see cref="McpClientRequestHandler"/> instance.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="method"/>, <paramref name="handler"/>, <paramref name="paramsTypeInfo"/>, or <paramref name="resultTypeInfo"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="method"/> is empty or composed entirely of whitespace.</exception>
    /// <remarks>
    /// If incoming request parameters cannot be deserialized to <typeparamref name="TParams"/>, an
    /// <see cref="McpProtocolException"/> with <see cref="McpErrorCode.InvalidParams"/> is thrown and
    /// returned to the server as a JSON-RPC invalid-params error.
    /// </remarks>
    public static McpClientRequestHandler Create<TParams, TResult>(
        string method,
        Func<McpClientRequestContext<TParams?>, CancellationToken, ValueTask<TResult>> handler,
        JsonTypeInfo<TParams> paramsTypeInfo,
        JsonTypeInfo<TResult> resultTypeInfo)
    {
        Throw.IfNullOrWhiteSpace(method);
        Throw.IfNull(handler);
        Throw.IfNull(paramsTypeInfo);
        Throw.IfNull(resultTypeInfo);

        return new McpClientRequestHandler
        {
            Method = method,
            Handler = async (context, cancellationToken) =>
            {
                TParams? typedParams;
                if (context.Params is null)
                {
                    typedParams = default;
                }
                else
                {
                    try
                    {
                        typedParams = JsonSerializer.Deserialize(context.Params, paramsTypeInfo);
                    }
                    catch (JsonException ex)
                    {
                        throw new McpProtocolException(
                            $"Invalid parameters for method '{method}'.",
                            ex,
                            McpErrorCode.InvalidParams);
                    }
                }

                var typedContext = new McpClientRequestContext<TParams?>(context.Client, context.JsonRpcRequest, typedParams);
                TResult result = await handler(typedContext, cancellationToken).ConfigureAwait(false);
                return JsonSerializer.SerializeToNode(result, resultTypeInfo);
            },
        };
    }
}
