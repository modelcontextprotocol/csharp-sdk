using ModelContextProtocol.Protocol;
using System.Diagnostics;
using System.Net.Http.Headers;

#if NET
using System.Net.Http.Json;
#else
using System.Text.Json;
#endif

namespace ModelContextProtocol.Client;

internal class McpHttpClient(HttpClient httpClient)
{
    internal static readonly MediaTypeHeaderValue s_applicationJsonContentType = new("application/json");

    /// <summary>
    /// Gets or sets the client for requests whose response headers can arrive as late as the result, or
    /// <see langword="null"/> to send them like every other message.
    /// </summary>
    internal HttpClient? DeferredResponseHttpClient { get; set; }

    internal virtual async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, JsonRpcMessage? message, CancellationToken cancellationToken)
    {
        Debug.Assert(request.Content is null, "The request body should only be supplied as a JsonRpcMessage");
        Debug.Assert(message is null || request.Method == HttpMethod.Post, "All messages should be sent in POST requests.");

        using var content = CreatePostBodyContent(message);
        request.Content = content;
        var client = DeferredResponseHttpClient is not null && CanDeferResponseHeaders(request, message) ? DeferredResponseHttpClient : httpClient;
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
    }

    // Per-request-metadata protocol revisions map the first JSON-RPC error onto the HTTP status line, so the server
    // sends no headers until the request produces a message. Only the Streamable HTTP transport sends this header.
    private static bool CanDeferResponseHeaders(HttpRequestMessage request, JsonRpcMessage? message) =>
        message is JsonRpcRequest &&
        request.Headers.TryGetValues(McpHttpHeaders.ProtocolVersion, out var values) &&
        McpProtocolVersions.RequiresPerRequestMetadata(values.FirstOrDefault());

    private HttpContent? CreatePostBodyContent(JsonRpcMessage? message)
    {
        if (message is null)
        {
            return null;
        }

#if NET
        return JsonContent.Create(message, McpJsonUtilities.JsonContext.Default.JsonRpcMessage, s_applicationJsonContentType);
#else
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, McpJsonUtilities.JsonContext.Default.JsonRpcMessage);
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = s_applicationJsonContentType;
        return content;
#endif
    }
}
