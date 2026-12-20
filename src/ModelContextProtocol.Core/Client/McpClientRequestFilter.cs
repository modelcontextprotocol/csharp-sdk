using System.Diagnostics.CodeAnalysis;

namespace ModelContextProtocol.Client;

/// <summary>
/// Wraps the sending of client requests (SEP-3371 client middleware).
/// </summary>
/// <param name="next">The next handler in the pipeline.</param>
/// <returns>The next handler wrapped with the filter.</returns>
/// <remarks>
/// A filter runs once per JSON-RPC exchange, after the client added its per-request <c>_meta</c> (on 2026-07-28 and
/// later sessions). See <see cref="McpClientOptions.RequestFilters"/> for the rules filters must follow.
/// </remarks>
[Experimental(Experimentals.Extensibility_DiagnosticId, UrlFormat = Experimentals.Extensibility_Url)]
public delegate McpClientSendRequestHandler McpClientRequestFilter(McpClientSendRequestHandler next);
