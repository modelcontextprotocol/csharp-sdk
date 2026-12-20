using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using System.Threading.Channels;
using System.Net;

namespace ModelContextProtocol.Client;

/// <summary>
/// The Streamable HTTP client transport implementation
/// </summary>
internal sealed partial class StreamableHttpClientSessionTransport : TransportBase
{
    private static readonly MediaTypeWithQualityHeaderValue s_applicationJsonMediaType = new("application/json");
    private static readonly MediaTypeWithQualityHeaderValue s_textEventStreamMediaType = new("text/event-stream");

    private readonly McpHttpClient _httpClient;
    private readonly HttpClientTransportOptions _options;
    private readonly CancellationTokenSource _connectionCts = new();
    private readonly ILogger _logger;

    private string? _negotiatedProtocolVersion;
    private Task? _getReceiveTask;
    private bool _streamableHttpAdopted;
    private volatile ClientTransportClosedException? _disconnectError;

    private readonly SemaphoreSlim _disposeLock = new(1, 1);
    private bool _disposed;

    public StreamableHttpClientSessionTransport(
        string endpointName,
        HttpClientTransportOptions transportOptions,
        McpHttpClient httpClient,
        Channel<JsonRpcMessage>? messageChannel,
        ILoggerFactory? loggerFactory)
        : base(endpointName, messageChannel, loggerFactory)
    {
        Throw.IfNull(transportOptions);
        Throw.IfNull(httpClient);

        _options = transportOptions;
        _httpClient = httpClient;
        _logger = (ILogger?)loggerFactory?.CreateLogger<HttpClientTransport>() ?? NullLogger.Instance;

        // We connect with the initialization request with the MCP transport. This means that any errors won't be observed
        // until the first call to SendMessageAsync. Fortunately, that happens internally in McpClient.ConnectAsync
        // so we still throw any connection-related Exceptions from there and never expose a pre-connected client to the user.
        SetConnected();

        if (_options.KnownSessionId is { } knownSessionId)
        {
            SessionId = knownSessionId;
            _streamableHttpAdopted = true;
            StartUnsolicitedMessageStreamIfEnabled();
        }
    }

    /// <inheritdoc/>
    public override async Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
    {
        // Immediately dispose the response. SendHttpRequestAsync only returns the response so the auto transport can look at it.
        using var response = await SendHttpRequestAsync(message, cancellationToken).ConfigureAwait(false);

        // Per spec PR #2844 (HTTP backwards compatibility), a 400 Bad Request that carries a
        // JSON-RPC error envelope means the peer is signalling something application-level about
        // our request. Surface ANY JSON-RPC error on a 400 as McpProtocolException so the
        // connect-time logic can react. For example, the three per-request metadata protocol error codes
        // (-32022 UnsupportedProtocolVersion, -32021 MissingRequiredClientCapability,
        // -32020 HeaderMismatch) lead to typed exceptions, while other codes (e.g. -32600 from
        // initialize-handshake servers that don't understand the SEP-2575 _meta envelope) become generic
        // McpProtocolException instances and trigger the initialize-handshake fallback path.
        // Other status codes (401 auth, 403 forbidden, 404 session-not-found, 5xx server) continue
        // to surface as HttpRequestException to preserve back-compat with transport-layer behaviors.
        // The three per-request metadata protocol error codes are also surfaced for non-400 status codes
        // for robustness. Servers occasionally emit them with 4xx codes other than 400.
        if (!response.IsSuccessStatusCode &&
            await TryReadJsonRpcErrorAsync(response, cancellationToken).ConfigureAwait(false) is { } parsedError &&
            ShouldSurfaceJsonRpcErrorAsProtocolException(response.StatusCode, parsedError))
        {
            throw McpSessionHandler.CreateRemoteProtocolExceptionFromError(parsedError);
        }

        await response.EnsureSuccessStatusCodeWithResponseBodyAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static bool ShouldSurfaceJsonRpcErrorAsProtocolException(HttpStatusCode statusCode, JsonRpcError error) =>
        statusCode == HttpStatusCode.BadRequest ||
        (McpErrorCode)error.Error.Code is McpErrorCode.UnsupportedProtocolVersion
                                          or McpErrorCode.MissingRequiredClientCapability
                                          or McpErrorCode.HeaderMismatch;

    /// <summary>
    /// Reads a JSON-RPC error envelope from an <c>application/json</c> response body, or from the first event of a
    /// <c>text/event-stream</c> body, returning <see langword="null"/> when the response is neither, is empty, or
    /// doesn't parse to a <see cref="JsonRpcError"/>. Shared with the auto-detecting transport so it can tell an MCP
    /// server that rejected the request apart from a non-MCP endpoint without throwing.
    /// </summary>
    /// <remarks>
    /// A Streamable HTTP server can choose the status code of a POST (for example 400 for <c>-32021</c>) and still
    /// answer in SSE, as this SDK's server does for the SEP-2575 errors.
    /// </remarks>
    internal static async Task<JsonRpcError?> TryReadJsonRpcErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType == "text/event-stream")
        {
            return await TryReadJsonRpcErrorFromEventStreamAsync(response, cancellationToken).ConfigureAwait(false);
        }

        if (mediaType != "application/json")
        {
            return null;
        }

        string body;
        try
        {
            body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }

        if (string.IsNullOrEmpty(body))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(body, McpJsonUtilities.JsonContext.Default.JsonRpcMessage) as JsonRpcError;
        }
        catch
        {
            // Not a valid JSON-RPC error response — fall through to the standard HTTP exception path.
            return null;
        }
    }

    /// <summary>
    /// The most bytes of a <c>text/event-stream</c> error body read while looking for the JSON-RPC error event.
    /// </summary>
    internal const int MaxEventStreamErrorBodyBytes = 1024 * 1024;

    private static async Task<JsonRpcError?> TryReadJsonRpcErrorFromEventStreamAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        // The request was sent with ResponseHeadersRead, so the body may be a long-lived (or never-ending) stream.
        // Read it incrementally and stop at the first message event, after MaxEventStreamErrorBodyBytes, or after
        // ErrorBodyReadTimeout, so that a stalled or trickling body cannot hang the request. The bytes read are kept
        // so that the caller can still include the body in an HttpRequestException.
        var originalContent = response.Content;
        var recordedBody = new MemoryStream();
        JsonRpcError? error = null;
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        readCts.CancelAfter(HttpResponseMessageExtensions.ErrorBodyReadTimeout);
        try
        {
            using var networkStream = await originalContent.ReadAsStreamAsync(readCts.Token).ConfigureAwait(false);
            using var boundedStream = new BoundedRecordingReadStream(networkStream, recordedBody, MaxEventStreamErrorBodyBytes);
            await foreach (SseItem<string> sseEvent in SseParser.Create(boundedStream).EnumerateAsync(readCts.Token).ConfigureAwait(false))
            {
                if (sseEvent.EventType != "message" || string.IsNullOrEmpty(sseEvent.Data))
                {
                    continue;
                }

                // Only the first message can be the error response to the POST.
                error = JsonSerializer.Deserialize(sseEvent.Data, McpJsonUtilities.JsonContext.Default.JsonRpcMessage) as JsonRpcError;
                break;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Not a readable event stream, or the read timed out — fall through to the standard HTTP exception path.
        }
        finally
        {
            // Replace the partially consumed content with the bytes read so far. Disposing the original content also
            // abandons the rest of a stream that would otherwise never end. The reads have completed and nothing writes to
            // recordedBody anymore, so its buffer can back the new content without a copy.
            var bufferedContent = new ByteArrayContent(recordedBody.GetBuffer(), 0, (int)recordedBody.Length);
            foreach (var header in originalContent.Headers)
            {
                bufferedContent.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            bufferedContent.Headers.ContentLength = recordedBody.Length;
            response.Content = bufferedContent;
            originalContent.Dispose();
        }

        return error;
    }

    /// <summary>
    /// A read-only stream that copies every byte it reads into <c>recording</c> and reports the end of the stream
    /// once <c>maxBytes</c> have been read.
    /// </summary>
    private sealed class BoundedRecordingReadStream(Stream inner, MemoryStream recording, int maxBytes) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        // A zero-byte read on a network stream can wait for data, so stop at the cap without touching the inner stream.
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Clamp(count) == 0)
            {
                return 0;
            }

            int read = inner.Read(buffer, offset, Clamp(count));
            recording.Write(buffer, offset, read);
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (Clamp(count) == 0)
            {
                return 0;
            }

            int read = await inner.ReadAsync(buffer, offset, Clamp(count), cancellationToken).ConfigureAwait(false);
            recording.Write(buffer, offset, read);
            return read;
        }

#if NET
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Clamp(buffer.Length) == 0)
            {
                return 0;
            }

            int read = await inner.ReadAsync(buffer.Slice(0, Clamp(buffer.Length)), cancellationToken).ConfigureAwait(false);
            recording.Write(buffer.Span.Slice(0, read));
            return read;
        }
#endif

        private int Clamp(int count) => (int)Math.Min(count, maxBytes - recording.Length);

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // This is used by the auto transport so it can fall back and try SSE given a non-200 response without catching an exception.
    internal async Task<HttpResponseMessage> SendHttpRequestAsync(JsonRpcMessage message, CancellationToken cancellationToken)
    {
        if (_options.KnownSessionId is not null &&
            message is JsonRpcRequest { Method: RequestMethods.Initialize })
        {
            throw new InvalidOperationException(
                $"Cannot send '{RequestMethods.Initialize}' when {nameof(HttpClientTransportOptions)}.{nameof(HttpClientTransportOptions.KnownSessionId)} is configured. " +
                $"Call {nameof(McpClient)}.{nameof(McpClient.ResumeSessionAsync)} to resume existing sessions.");
        }

        LogTransportSendingMessageSensitive(message);

        if (message is JsonRpcRequest { Method: RequestMethods.Initialize })
        {
            // initialize negotiates the protocol version, so a version cached from an earlier server/discover
            // request (for example when the client falls back from server/discover to initialize) must not be
            // sent with it: it can differ from the protocolVersion in the initialize request.
            _negotiatedProtocolVersion = null;
        }

        // Under the 2026-07-28 or later protocol revision (SEP-2575), every request carries its protocol version in
        // _meta/io.modelcontextprotocol/protocolVersion (and the matching MCP-Protocol-Version HTTP
        // header). Pick the value off the message so the first request (server/discover) can
        // include the header even before we've recorded a negotiated version from an initialize reply.
        var protocolVersionForRequest = ExtractProtocolVersionFromMeta(message) ?? _negotiatedProtocolVersion;

        using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _connectionCts.Token);
        cancellationToken = sendCts.Token;

        using var httpRequestMessage = new HttpRequestMessage(HttpMethod.Post, _options.Endpoint)
        {
            Headers =
            {
                Accept = { s_applicationJsonMediaType, s_textEventStreamMediaType },
            },
        };

        CopyAdditionalHeaders(httpRequestMessage.Headers, _options.AdditionalHeaders, SessionId, protocolVersionForRequest);

        AddMcpRequestHeaders(httpRequestMessage.Headers, message);

        var response = await _httpClient.SendAsync(httpRequestMessage, message, cancellationToken).ConfigureAwait(false);

        // We'll let the caller decide whether to throw or fall back given an unsuccessful response.
        if (!response.IsSuccessStatusCode)
        {
            // Per the MCP spec, a 404 response to a request containing an Mcp-Session-Id
            // indicates the session has ended. Signal completion so McpClient.Completion resolves.
            if (response.StatusCode == HttpStatusCode.NotFound && SessionId is not null)
            {
                SetSessionExpired();
            }

            return response;
        }

        var rpcRequest = message as JsonRpcRequest;
        JsonRpcMessageWithId? rpcResponseOrError = null;

        if (response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            var responseContent = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (responseContent.Length > 0)
            {
                rpcResponseOrError = await ProcessMessageAsync(responseContent, rpcRequest, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            var sseState = new SseStreamState();
            using var responseBodyStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var sseResponse = await ProcessSseResponseAsync(responseBodyStream, rpcRequest, sseState, cancellationToken).ConfigureAwait(false);
            rpcResponseOrError = sseResponse.Response;

            // Resumability: If POST SSE stream ended without a response but we have a Last-Event-ID (from priming),
            // attempt to resume by sending a GET request with Last-Event-ID header. The server will replay
            // events from the event store, allowing us to receive the pending response.
            if (rpcResponseOrError is null && rpcRequest is not null && sseState.LastEventId is not null)
            {
                rpcResponseOrError = await SendGetSseRequestWithRetriesAsync(rpcRequest, sseState, cancellationToken).ConfigureAwait(false);
            }
        }

        if (rpcRequest is null)
        {
            return response;
        }

        if (rpcResponseOrError is null)
        {
            throw new McpException($"Streamable HTTP POST response completed without a reply to request with ID: {rpcRequest.Id}");
        }

        if (rpcRequest.Method == RequestMethods.Initialize && rpcResponseOrError is JsonRpcResponse initResponse)
        {
            // We've successfully initialized! Copy session-id and protocol version, then start GET request if any.
            if (response.Headers.TryGetValues(McpHttpHeaders.SessionId, out var sessionIdValues))
            {
                SessionId = sessionIdValues.FirstOrDefault();
            }

            var initializeResult = JsonSerializer.Deserialize(initResponse.Result, McpJsonUtilities.JsonContext.Default.InitializeResult);
            _negotiatedProtocolVersion = initializeResult?.ProtocolVersion;

            _streamableHttpAdopted = true;
            StartUnsolicitedMessageStreamIfEnabled();
        }
        else if (rpcRequest.Method == RequestMethods.ServerDiscover && rpcResponseOrError is JsonRpcResponse)
        {
            // Under the 2026-07-28 or later protocol revision (SEP-2575), server/discover replaces the initialize
            // handshake. The transport caches the protocol version from the outgoing request's _meta
            // so subsequent requests carry the matching MCP-Protocol-Version header without re-parsing.
            _negotiatedProtocolVersion ??= ExtractProtocolVersionFromMeta(message);
        }

        return response;
    }

    private void StartUnsolicitedMessageStreamIfEnabled()
    {
        if (_options.EnableStandaloneGetStream)
        {
            _getReceiveTask ??= ReceiveUnsolicitedMessagesAsync();
        }
    }

    /// <summary>
    /// Reads the protocol version from a request's <c>_meta/io.modelcontextprotocol/protocolVersion</c> field,
    /// Introduced by the 2026-07-28 protocol revision (SEP-2575). Returns <see langword="null"/> for messages that
    /// don't have that field.
    /// </summary>
    private static string? ExtractProtocolVersionFromMeta(JsonRpcMessage message)
    {
        if (message is JsonRpcRequest { Params: System.Text.Json.Nodes.JsonObject paramsObj } &&
            paramsObj["_meta"] is System.Text.Json.Nodes.JsonObject metaObj &&
            metaObj[MetaKeys.ProtocolVersion] is System.Text.Json.Nodes.JsonValue versionValue &&
            versionValue.TryGetValue(out string? version))
        {
            return version;
        }

        return null;
    }

    public override async ValueTask DisposeAsync()
    {
        using var _ = await _disposeLock.LockAsync().ConfigureAwait(false);

        if (_disposed)
        {
            return;
        }
        _disposed = true;

        try
        {
            await _connectionCts.CancelAsync().ConfigureAwait(false);

            try
            {
                // Send DELETE request to terminate the session. Only send if we have a session ID, per MCP spec.
                if (_options.OwnsSession && !string.IsNullOrEmpty(SessionId))
                {
                    await SendDeleteRequest().ConfigureAwait(false);
                }

                if (_getReceiveTask != null)
                {
                    await _getReceiveTask.ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                LogTransportShutdownFailed(Name, ex);
            }
        }
        finally
        {
            // If we're auto-detecting the transport and failed to connect, leave the message Channel open for the SSE transport.
            // This class isn't directly exposed to public callers, so we don't have to worry about changing the _state in this case.
            if (_options.TransportMode is not HttpTransportMode.AutoDetect || _streamableHttpAdopted)
            {
                // _disconnectError is set when the server returns 404 indicating session expiry.
                // When null, this is a graceful client-initiated closure (no error).
                SetDisconnected(_disconnectError ?? new ClientTransportClosedException(new HttpClientCompletionDetails()));
            }
        }
    }

    private async Task ReceiveUnsolicitedMessagesAsync()
    {
        var state = new SseStreamState();

        // Continuously receive unsolicited messages until canceled or disconnected
        while (!_connectionCts.Token.IsCancellationRequested && IsConnected)
        {
            await SendGetSseRequestWithRetriesAsync(
                relatedRpcRequest: null,
                state,
                _connectionCts.Token).ConfigureAwait(false);

            // If we exhausted retries without receiving any events, stop trying
            if (state.LastEventId is null)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Sends a GET request for SSE with retry logic and resumability support.
    /// </summary>
    private async Task<JsonRpcMessageWithId?> SendGetSseRequestWithRetriesAsync(
        JsonRpcRequest? relatedRpcRequest,
        SseStreamState state,
        CancellationToken cancellationToken)
    {
        // When LastEventId is null, the first attempt is the initial GET SSE connection (not a reconnection),
        // so we start at -1 to avoid counting it against MaxReconnectionAttempts.
        // When LastEventId is already set, all attempts are true reconnections, so we start at 0.
        int attempt = state.LastEventId is null ? -1 : 0;

        // Delay before first attempt if we're reconnecting (have a Last-Event-ID)
        bool shouldDelay = state.LastEventId is not null;

        while (attempt < _options.MaxReconnectionAttempts)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (shouldDelay)
            {
                var delay = state.RetryInterval ?? _options.DefaultReconnectionInterval;

                // Subtract time already elapsed since the SSE stream ended to more accurately
                // honor the retry interval. Without this, processing overhead (HTTP response
                // disposal, condition checks, etc.) inflates the observed reconnection delay.
                if (state.StreamEndedTimestamp != 0)
                {
                    delay -= ElapsedSince(state.StreamEndedTimestamp);
                }

                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }
            shouldDelay = true;

            using var request = new HttpRequestMessage(HttpMethod.Get, _options.Endpoint);
            request.Headers.Accept.Add(s_textEventStreamMediaType);
            CopyAdditionalHeaders(request.Headers, _options.AdditionalHeaders, SessionId, _negotiatedProtocolVersion, state.LastEventId);

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, message: null, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                attempt++;
                continue;
            }

            using (response)
            {
                if (response.StatusCode >= HttpStatusCode.InternalServerError)
                {
                    // Server error; retry.
                    attempt++;
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    // Per the MCP spec, a 404 response to a request containing an Mcp-Session-Id
                    // indicates the session has ended. Signal completion so McpClient.Completion resolves.
                    if (response.StatusCode == HttpStatusCode.NotFound && SessionId is not null)
                    {
                        SetSessionExpired();
                    }

                    // If the server could be reached but returned a non-success status code,
                    // retrying likely won't change that.
                    return null;
                }

                using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                var sseResponse = await ProcessSseResponseAsync(responseStream, relatedRpcRequest, state, cancellationToken).ConfigureAwait(false);

                if (sseResponse.Response is { } rpcResponseOrError)
                {
                    return rpcResponseOrError;
                }

                // If we reach here, then the stream closed without the response.

                if (sseResponse.IsNetworkError || state.LastEventId is null)
                {
                    // No event ID means server may not support resumability; don't retry indefinitely.
                    attempt++;
                }
                else
                {
                    // We have an event ID, so we continue polling to receive more events.
                    // The server should eventually send a response or return an error.
                    attempt = 0;
                }
            }
        }

        return null;
    }

    private async Task<SseResponse> ProcessSseResponseAsync(
        Stream responseStream,
        JsonRpcRequest? relatedRpcRequest,
        SseStreamState state,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (SseItem<string> sseEvent in SseParser.Create(responseStream).EnumerateAsync(cancellationToken).ConfigureAwait(false))
            {
                // Track event ID and retry interval for resumability
                if (!string.IsNullOrEmpty(sseEvent.EventId))
                {
                    state.LastEventId = sseEvent.EventId;
                }
                if (sseEvent.ReconnectionInterval.HasValue)
                {
                    state.RetryInterval = sseEvent.ReconnectionInterval.Value;
                }

                // Skip events with empty data
                if (string.IsNullOrEmpty(sseEvent.Data))
                {
                    continue;
                }

                var rpcResponseOrError = await ProcessMessageAsync(sseEvent.Data, relatedRpcRequest, cancellationToken).ConfigureAwait(false);
                if (rpcResponseOrError is not null)
                {
                    return new() { Response = rpcResponseOrError };
                }
            }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            state.StreamEndedTimestamp = Stopwatch.GetTimestamp();
            return new() { IsNetworkError = true };
        }

        state.StreamEndedTimestamp = Stopwatch.GetTimestamp();
        return default;
    }

    private async Task<JsonRpcMessageWithId?> ProcessMessageAsync(string data, JsonRpcRequest? relatedRpcRequest, CancellationToken cancellationToken)
    {
        LogTransportReceivedMessageSensitive(Name, data);

        try
        {
            var message = JsonSerializer.Deserialize(data, McpJsonUtilities.JsonContext.Default.JsonRpcMessage);
            if (message is null)
            {
                LogTransportMessageParseUnexpectedTypeSensitive(Name, data);
                return null;
            }

            await WriteMessageAsync(message, cancellationToken).ConfigureAwait(false);
            if (message is JsonRpcResponse or JsonRpcError &&
                message is JsonRpcMessageWithId rpcResponseOrError &&
                rpcResponseOrError.Id == relatedRpcRequest?.Id)
            {
                return rpcResponseOrError;
            }
        }
        catch (JsonException ex)
        {
            LogJsonException(ex, data);
        }

        return null;
    }

    private async Task SendDeleteRequest()
    {
        using var deleteRequest = new HttpRequestMessage(HttpMethod.Delete, _options.Endpoint);
        CopyAdditionalHeaders(deleteRequest.Headers, _options.AdditionalHeaders, SessionId, _negotiatedProtocolVersion);

        // Do not validate we get a successful status code, because server support for the DELETE request is optional
        (await _httpClient.SendAsync(deleteRequest, message: null, CancellationToken.None).ConfigureAwait(false)).Dispose();
    }

    private void LogJsonException(JsonException ex, string data)
    {
        if (_logger.IsEnabled(LogLevel.Trace))
        {
            LogTransportMessageParseFailedSensitive(Name, data, ex);
        }
        else
        {
            LogTransportMessageParseFailed(Name, ex);
        }
    }

    internal static void CopyAdditionalHeaders(
        HttpRequestHeaders headers,
        IDictionary<string, string>? additionalHeaders,
        string? sessionId,
        string? protocolVersion,
        string? lastEventId = null)
    {
        if (sessionId is not null && McpProtocolVersions.SupportsHttpSessions(protocolVersion))
        {
            headers.Add(McpHttpHeaders.SessionId, sessionId);
        }

        if (protocolVersion is not null)
        {
            headers.Add(McpHttpHeaders.ProtocolVersion, protocolVersion);
        }

        if (lastEventId is not null)
        {
            headers.Add(McpHttpHeaders.LastEventId, lastEventId);
        }

        if (additionalHeaders is null)
        {
            return;
        }

        foreach (var header in additionalHeaders)
        {
            if (!headers.TryAddWithoutValidation(header.Key, header.Value))
            {
                throw new InvalidOperationException($"Failed to add header '{header.Key}' with value '{header.Value}' from {nameof(HttpClientTransportOptions.AdditionalHeaders)}.");
            }
        }
    }

    /// <summary>
    /// Adds standard MCP request headers (Mcp-Method, Mcp-Name) and custom parameter headers
    /// (Mcp-Param-{Name}) to an HTTP request based on the JSON-RPC message being sent.
    /// </summary>
    internal static void AddMcpRequestHeaders(HttpRequestHeaders headers, JsonRpcMessage message)
    {
        string? method = message switch
        {
            JsonRpcRequest request => request.Method,
            JsonRpcNotification notification => notification.Method,
            _ => null,
        };

        if (method is null)
        {
            return;
        }

        headers.Add(McpHttpHeaders.Method, method);

        // Add Mcp-Name header for methods that target a specific named resource
#pragma warning disable MCPEXP002
        string? name = message.Context?.RoutingName ?? message switch
        {
            JsonRpcRequest { Method: RequestMethods.ToolsCall or RequestMethods.PromptsGet } request
                => GetParamsStringProperty(request.Params, "name"),
            JsonRpcRequest { Method: RequestMethods.ResourcesRead } request
                => GetParamsStringProperty(request.Params, "uri"),
            _ => null,
        };
#pragma warning restore MCPEXP002

        if (name is not null)
        {
            headers.Add(McpHttpHeaders.Name, name);
        }

        // Add custom Mcp-Param-{Name} headers for tools/call requests with x-mcp-header annotations
        if (method == RequestMethods.ToolsCall &&
            message is JsonRpcRequest toolsCallRequest &&
            toolsCallRequest.Context?.Items?.TryGetValue(McpHttpHeaders.ToolContextKey, out var toolObj) == true &&
            toolObj is Tool tool)
        {
            var arguments = GetParamsArguments(toolsCallRequest.Params);
            McpHeaderExtractor.AddParameterHeaders(headers, tool, arguments);
        }
    }

    /// <summary>
    /// Extracts a string property from the JSON-RPC params object.
    /// </summary>
    private static string? GetParamsStringProperty(JsonNode? paramsNode, string propertyName)
    {
        if (paramsNode is JsonObject obj && obj.TryGetPropertyValue(propertyName, out var value))
        {
            return value?.GetValue<string>();
        }

        return null;
    }

    /// <summary>
    /// Extracts the arguments property from a tools/call params object as a JsonElement.
    /// </summary>
    private static JsonElement? GetParamsArguments(JsonNode? paramsNode)
    {
        if (paramsNode is JsonObject obj && obj.TryGetPropertyValue("arguments", out var argsNode) && argsNode is not null)
        {
            return JsonSerializer.Deserialize<JsonElement>(argsNode, McpJsonUtilities.JsonContext.Default.JsonElement);
        }

        return null;
    }

    /// <summary>
    /// Tracks state across SSE stream connections.
    /// </summary>
    private sealed class SseStreamState
    {
        public string? LastEventId { get; set; }
        public TimeSpan? RetryInterval { get; set; }
        /// <summary>Timestamp (via Stopwatch.GetTimestamp()) when the last SSE stream ended, used to discount processing overhead from the retry delay.</summary>
        public long StreamEndedTimestamp { get; set; }
    }

    /// <summary>
    /// Represents the result of processing an SSE response.
    /// </summary>
    private readonly struct SseResponse
    {
        public JsonRpcMessageWithId? Response { get; init; }
        public bool IsNetworkError { get; init; }
    }

    private static TimeSpan ElapsedSince(long stopwatchTimestamp)
    {
#if NET
        return Stopwatch.GetElapsedTime(stopwatchTimestamp);
#else
        return TimeSpan.FromSeconds((double)(Stopwatch.GetTimestamp() - stopwatchTimestamp) / Stopwatch.Frequency);
#endif
    }

    private void SetSessionExpired()
    {
        // Store the error before canceling so DisposeAsync can use it if it races us, especially
        // after the call to Cancel below, to invoke SetDisconnected.
        _disconnectError = new ClientTransportClosedException(new HttpClientCompletionDetails
        {
            HttpStatusCode = HttpStatusCode.NotFound,
            Exception = new McpException(
                "The server returned HTTP 404 for a request with an Mcp-Session-Id, indicating the session has expired. " +
                "To continue, create a new client session or call ResumeSessionAsync with a new connection."),
        });

        // Cancel to unblock any in-flight operations (e.g., SSE stream reads in
        // SendGetSseRequestWithRetriesAsync) that are waiting on _connectionCts.Token.
        _connectionCts.Cancel();

        SetDisconnected(_disconnectError);
    }
}
