namespace ModelContextProtocol.Client;

/// <summary>
/// Provides filter collections for MCP client pipelines.
/// </summary>
/// <remarks>
/// This class contains collections of filters that can be applied to MCP client message processing.
/// This allows for middleware-style composition where filters can perform actions before and after the inner handler.
/// </remarks>
public sealed class McpClientFilters
{
    /// <summary>
    /// Gets or sets the filters for incoming and outgoing JSON-RPC messages.
    /// </summary>
    /// <exception cref="ArgumentNullException">The value is <see langword="null"/>.</exception>
    public McpClientMessageFilters Message
    {
        get => field ??= new();
        set
        {
            Throw.IfNull(value);
            field = value;
        }
    }
}
