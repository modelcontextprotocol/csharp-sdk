using System.Buffers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace ModelContextProtocol.AspNetCore;

internal sealed partial class StreamableHttpHandler(
    IOptions<McpServerOptions> mcpServerOptionsSnapshot,
    IOptionsFactory<McpServerOptions> mcpServerOptionsFactory,
    IOptions<HttpServerTransportOptions> httpServerTransportOptions,
    StatefulSessionManager sessionManager,
    IHostApplicationLifetime hostApplicationLifetime,
    IServiceProvider applicationServices,
    ILoggerFactory loggerFactory)
{
    private readonly ILogger _logger = loggerFactory.CreateLogger<StreamableHttpHandler>();

    private const string McpSessionIdHeaderName = McpHttpHeaders.SessionId;
    private const string McpProtocolVersionHeaderName = McpHttpHeaders.ProtocolVersion;
    private const string LastEventIdHeaderName = McpHttpHeaders.LastEventId;

    internal const string MissingUserIdClaimMessage =
        "Forbidden: Authenticated users need a ClaimTypes.NameIdentifier, 'sub', or ClaimTypes.Upn claim " +
        "to use stateful MCP sessions. Configure authentication to provide one.";

    /// <summary>
    /// All protocol versions supported by this implementation.
    /// </summary>
    private static readonly string[] s_supportedProtocolVersions = McpProtocolVersions.SupportedProtocolVersions;

    /// <summary>
    /// The supported protocol versions that still allow Streamable HTTP sessions (excluding 2026-07-28 and
    /// later). Used when refusing a 2026-07-28 request on a fully stateful server so a dual-path client falls
    /// back to the initialize handshake instead of retrying the 2026-07-28 version.
    /// </summary>
    private static readonly string[] s_sessionSupportingProtocolVersions = McpProtocolVersions.InitializeHandshakeProtocolVersions;

    private static readonly JsonTypeInfo<JsonRpcMessage> s_messageTypeInfo = GetRequiredJsonTypeInfo<JsonRpcMessage>();
    private static readonly JsonTypeInfo<JsonRpcError> s_errorTypeInfo = GetRequiredJsonTypeInfo<JsonRpcError>();

    private static bool AllowNewSessionForNonInitializeRequests { get; } =
        AppContext.TryGetSwitch("ModelContextProtocol.AspNetCore.AllowNewSessionForNonInitializeRequests", out var enabled) && enabled;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _migrationLocks = new(StringComparer.Ordinal);

    public HttpServerTransportOptions HttpServerTransportOptions => httpServerTransportOptions.Value;

    /// <summary>
    /// Returns <see langword="true"/> when no request served by this endpoint can have a session. In
    /// <see cref="HttpServerSessionMode.StatefulForInitializeClients"/> mode this is <see langword="false"/>
    /// even though individual <c>2026-07-28</c> and later requests are still served statelessly, because the
    /// endpoint as a whole still tracks sessions for <c>initialize</c>-handshake clients.
    /// </summary>
    private bool IsStatelessOnly => HttpServerTransportOptions.SessionMode is HttpServerSessionMode.Stateless;

    public async Task HandlePostRequestAsync(HttpContext context)
    {
        // The Streamable HTTP spec mandates the client MUST accept both application/json and text/event-stream.
        // ASP.NET Core Minimal APIs mostly try to stay out of the business of response content negotiation,
        // so we have to do this manually. The spec doesn't mandate that servers MUST reject these requests,
        // but it's probably good to at least start out trying to be strict.
        var typedHeaders = context.Request.GetTypedHeaders();
        if (!typedHeaders.Accept.Any(MatchesApplicationJsonMediaType) || !typedHeaders.Accept.Any(MatchesTextEventStreamMediaType))
        {
            await WriteJsonRpcErrorAsync(context,
                "Not Acceptable: Client must accept both application/json and text/event-stream",
                StatusCodes.Status406NotAcceptable);
            return;
        }

        if (!context.Request.HasJsonContentType())
        {
            throw new InvalidOperationException(
                $"Unable to read the request as JSON because the request content type '{context.Request.ContentType}' is not a known JSON content type.");
        }

        JsonRpcMessage? message;
        try
        {
            var documentOptions = new JsonDocumentOptions
            {
                AllowTrailingCommas = s_messageTypeInfo.Options.AllowTrailingCommas,
                CommentHandling = s_messageTypeInfo.Options.ReadCommentHandling,
                MaxDepth = s_messageTypeInfo.Options.MaxDepth,
            };

            using var document = await JsonDocument.ParseAsync(context.Request.Body, documentOptions, context.RequestAborted);
            try
            {
                message = document.RootElement.Deserialize(s_messageTypeInfo);
            }
            catch (JsonException ex)
            {
                // The POST body was valid JSON, but not a valid JSON-RPC message (for example, missing
                // the jsonrpc version or a request whose id was explicitly null, which MCP forbids).
                // Per JSON-RPC 2.0 §5.1, invalid request objects map to -32600 (Invalid Request) with a null id.
                await WriteJsonRpcErrorAsync(context,
                    $"Bad Request: The POST body did not contain a valid JSON-RPC message: {ex.Message}",
                    StatusCodes.Status400BadRequest, (int)McpErrorCode.InvalidRequest);
                return;
            }
        }
        catch (JsonException ex)
        {
            // The POST body was not valid JSON (syntax error, truncation, max depth exceeded, etc.).
            // Per JSON-RPC 2.0 §5.1, invalid JSON maps to -32700 (Parse error) with a null id.
            await WriteJsonRpcErrorAsync(context,
                $"Bad Request: The POST body did not contain a valid JSON-RPC message: {ex.Message}",
                StatusCodes.Status400BadRequest, (int)McpErrorCode.ParseError);
            return;
        }

        if (message is null)
        {
            await WriteJsonRpcErrorAsync(context,
                "Bad Request: The POST body did not contain a valid JSON-RPC message.",
                StatusCodes.Status400BadRequest, (int)McpErrorCode.InvalidRequest);
            return;
        }

        PopulateMessageContext(context, message);

        // Once the body has been parsed into a request with a readable id, every JSON-RPC error response
        // for this request MUST echo that id (base protocol responses section; SEP-2243 error format).
        // Notifications carry no id, so this stays default (null), which is correct.
        var requestId = message is JsonRpcRequest jsonRpcRequest ? jsonRpcRequest.Id : default;

        // Validated after the body parse (rather than first) so the rejection can echo the request's
        // JSON-RPC id: every error response for a parseable request MUST carry its id.
        var configuredSupportedProtocolVersions = GetConfiguredSupportedProtocolVersions(mcpServerOptionsSnapshot.Value.ProtocolVersion);
        if (!ValidateProtocolVersionHeader(context, configuredSupportedProtocolVersions, IsStatelessOnly, out var protocolVersionError))
        {
            await WriteJsonRpcErrorDetailAsync(context, protocolVersionError, StatusCodes.Status400BadRequest, requestId);
            return;
        }

        // The body parsed successfully, but reading its values can still throw InvalidOperationException:
        // System.Text.Json checks the UTF-8 in a string only when it converts the string to a .NET string,
        // the first lookup in a JsonObject converts all of that object's property names, and reading a
        // non-string value as a string throws too. These are malformed requests, not server errors, so
        // they get a 400 that echoes the request id instead of an HTTP 500. The error is written after
        // the try block, so an exception from writing the response is never caught here.
        JsonRpcErrorDetail? requestValidationError;
        try
        {
            requestValidationError = ValidateRequestEnvelopeAndHeaders(context, message, mcpServerOptionsSnapshot.Value);
        }
        catch (InvalidOperationException ex)
        {
            // Server-side code that runs during validation can throw this exception type too, so the cause
            // is logged and the client gets a fixed message that reveals nothing about the server.
            LogRequestValueCouldNotBeRead(ex);
            requestValidationError = new()
            {
                Code = (int)McpErrorCode.InvalidRequest,
                Message = "Bad Request: The request contains a value that could not be read.",
            };
        }

        if (requestValidationError is not null)
        {
            await WriteJsonRpcErrorDetailAsync(context, requestValidationError, StatusCodes.Status400BadRequest, requestId);
            return;
        }

        // SEP-2575 removed these RPCs from the per-request-metadata HTTP surface (initialize and
        // ping in favor of server/discover, logging/setLevel in favor of _meta logLevel, and the
        // resource subscription pair in favor of subscriptions/listen). A request for a method the
        // server does not implement is rejected with 404 Not Found and Method not found. Rejecting
        // here gives HTTP the required status; the server protocol boundary enforces the same method
        // set for other transports.
#pragma warning disable MCP9005 // logging/setLevel is deprecated (SEP-2577); referenced here only to reject it as removed.
        if (RequiresPerRequestMetadataProtocol(context) &&
            message is JsonRpcRequest
            {
                Method: RequestMethods.Initialize or RequestMethods.Ping or RequestMethods.LoggingSetLevel
                    or RequestMethods.ResourcesSubscribe or RequestMethods.ResourcesUnsubscribe,
            } removedMethodRequest)
#pragma warning restore MCP9005
        {
            await WriteJsonRpcErrorAsync(context,
                $"Method '{removedMethodRequest.Method}' is not available on protocol version '{context.Request.Headers[McpProtocolVersionHeaderName]}'.",
                StatusCodes.Status404NotFound, (int)McpErrorCode.MethodNotFound, requestId);
            return;
        }

        var session = await GetOrCreateSessionAsync(context, message, requestId);
        if (session is null)
        {
            return;
        }

        await using var _ = await session.AcquireReferenceAsync(context.RequestAborted);

        Func<JsonRpcMessage?, ValueTask>? onResponseStarting = null;
        if (RequiresPerRequestMetadataProtocol(context))
        {
            // SEP-2575 maps some JSON-RPC error codes onto HTTP statuses (404 for a method the server
            // does not implement, 400 for missing-capability and unsupported-version rejections). The
            // status line can only be chosen before the first response byte, so the transport defers
            // its eager header flush and reports the first response message here.
            onResponseStarting = firstMessage =>
            {
                if (firstMessage is JsonRpcError { Error: { } errorDetail } && !context.Response.HasStarted)
                {
                    context.Response.StatusCode = (McpErrorCode)errorDetail.Code switch
                    {
                        McpErrorCode.MethodNotFound => StatusCodes.Status404NotFound,
                        McpErrorCode.MissingRequiredClientCapability => StatusCodes.Status400BadRequest,
                        McpErrorCode.UnsupportedProtocolVersion => StatusCodes.Status400BadRequest,
                        McpErrorCode.HeaderMismatch => StatusCodes.Status400BadRequest,
                        _ => context.Response.StatusCode,
                    };
                }

                return default;
            };
        }

        InitializeSseResponse(context);
        var wroteResponse = await session.Transport.HandlePostRequestAsync(message, context.Response.Body, onResponseStarting, context.RequestAborted);
        if (!wroteResponse)
        {
            // We wound up writing nothing, so there should be no Content-Type response header.
            context.Response.Headers.ContentType = (string?)null;
            context.Response.StatusCode = StatusCodes.Status202Accepted;
        }
    }

    public async Task HandleGetRequestAsync(HttpContext context)
    {
        var configuredSupportedProtocolVersions = GetConfiguredSupportedProtocolVersions(mcpServerOptionsSnapshot.Value.ProtocolVersion);
        if (!ValidateProtocolVersionHeader(context, configuredSupportedProtocolVersions, IsStatelessOnly, out var protocolVersionError))
        {
            await WriteJsonRpcErrorDetailAsync(context, protocolVersionError, StatusCodes.Status400BadRequest);
            return;
        }

        var sessionId = context.Request.Headers[McpSessionIdHeaderName].ToString();

        // The 2026-07-28 revision (SEP-2575) removes the standalone HTTP GET endpoint for unsolicited
        // server-to-client messages; clients use subscriptions/listen (POST) instead. Because Streamable HTTP
        // no longer has sessions (SEP-2567), the GET is invalid whether or not it carries an Mcp-Session-Id.
        if (RequiresPerRequestMetadataProtocol(context))
        {
            context.Response.Headers.Allow = HttpMethods.Post;
            await WriteJsonRpcErrorAsync(context,
                "Method Not Allowed: The GET endpoint is not supported by the 2026-07-28 and later protocol revisions. Use subscriptions/listen via POST instead.",
                StatusCodes.Status405MethodNotAllowed);
            return;
        }

        if (!context.Request.GetTypedHeaders().Accept.Any(MatchesTextEventStreamMediaType))
        {
            await WriteJsonRpcErrorAsync(context,
                "Not Acceptable: Client must accept text/event-stream",
                StatusCodes.Status406NotAcceptable);
            return;
        }

        var session = await GetSessionAsync(context, sessionId);
        if (session is null)
        {
            return;
        }

        var lastEventId = context.Request.Headers[LastEventIdHeaderName].ToString();
        if (!string.IsNullOrEmpty(lastEventId))
        {
            await HandleResumedStreamAsync(context, session, lastEventId);
        }
        else
        {
            await HandleUnsolicitedMessageStreamAsync(context, session);
        }
    }

    private async Task HandleResumedStreamAsync(HttpContext context, StreamableHttpSession session, string lastEventId)
    {
        if (IsStatelessOnly)
        {
            await WriteJsonRpcErrorAsync(context,
                "Bad Request: The Last-Event-ID header is not supported in stateless mode.",
                StatusCodes.Status400BadRequest);
            return;
        }

        var eventStreamReader = await GetEventStreamReaderAsync(context, lastEventId);
        if (eventStreamReader is null)
        {
            // There was an error obtaining the event stream; consider the request failed.
            return;
        }

        if (!string.Equals(session.Id, eventStreamReader.SessionId, StringComparison.Ordinal))
        {
            await WriteJsonRpcErrorAsync(context,
                "Bad Request: The Last-Event-ID header refers to a session with a different session ID.",
                StatusCodes.Status400BadRequest);
            return;
        }

        using var sseCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, hostApplicationLifetime.ApplicationStopping);
        var cancellationToken = sseCts.Token;

        await using var _ = await session.AcquireReferenceAsync(cancellationToken);

        InitializeSseResponse(context);
        await eventStreamReader.CopyToAsync(context.Response.Body, context.RequestAborted);
    }

    private async Task HandleUnsolicitedMessageStreamAsync(HttpContext context, StreamableHttpSession session)
    {
        if (!session.TryStartGetRequest())
        {
            await WriteJsonRpcErrorAsync(context,
                "Bad Request: This server does not support multiple GET requests. Start a new session or use Last-Event-ID header to resume.",
                StatusCodes.Status400BadRequest);
            return;
        }

        // Link the GET request to both RequestAborted and ApplicationStopping.
        // The GET request should complete immediately during graceful shutdown without waiting for
        // in-flight POST requests to complete. This prevents slow shutdown when clients are still connected.
        using var sseCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, hostApplicationLifetime.ApplicationStopping);
        var cancellationToken = sseCts.Token;

        try
        {
            await using var _ = await session.AcquireReferenceAsync(cancellationToken);
            InitializeSseResponse(context);
            await session.Transport.HandleGetRequestAsync(context.Response.Body, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // RequestAborted always triggers when the client disconnects before a complete response body is written,
            // but this is how SSE connections are typically closed.
        }
    }

#pragma warning disable MCP9006 // Stateful Streamable HTTP resumability types are obsolete but still wired up internally.
    private static async Task HandleResumePostResponseStreamAsync(HttpContext context, ISseEventStreamReader eventStreamReader)
#pragma warning restore MCP9006
    {
        InitializeSseResponse(context);
        await eventStreamReader.CopyToAsync(context.Response.Body, context.RequestAborted);
    }

    public async Task HandleDeleteRequestAsync(HttpContext context)
    {
        var configuredSupportedProtocolVersions = GetConfiguredSupportedProtocolVersions(mcpServerOptionsSnapshot.Value.ProtocolVersion);
        if (!ValidateProtocolVersionHeader(context, configuredSupportedProtocolVersions, IsStatelessOnly, out var protocolVersionError))
        {
            await WriteJsonRpcErrorDetailAsync(context, protocolVersionError, StatusCodes.Status400BadRequest);
            return;
        }

        var sessionId = context.Request.Headers[McpSessionIdHeaderName].ToString();

        // Starting with the 2026-07-28 revision, Streamable HTTP has no sessions to terminate (SEP-2567),
        // so the DELETE is invalid whether or not it carries an Mcp-Session-Id.
        if (RequiresPerRequestMetadataProtocol(context))
        {
            context.Response.Headers.Allow = HttpMethods.Post;
            await WriteJsonRpcErrorAsync(context,
                "Method Not Allowed: The DELETE endpoint is not supported by the 2026-07-28 and later protocol revisions.",
                StatusCodes.Status405MethodNotAllowed);
            return;
        }

        if (string.IsNullOrEmpty(sessionId) || !sessionManager.TryGetValue(sessionId, out var session))
        {
            return;
        }

        var (isValid, requestUserId) = GetSessionIdentity(context.User);
        if (!isValid)
        {
            await WriteJsonRpcErrorAsync(context, MissingUserIdClaimMessage, StatusCodes.Status403Forbidden);
            return;
        }

        if (session.UserId != requestUserId)
        {
            await WriteJsonRpcErrorAsync(context,
                "Forbidden: The currently authenticated user does not match the user who initiated the session.",
                StatusCodes.Status403Forbidden);
            return;
        }

        if (sessionManager.TryRemove(sessionId, out session))
        {
            await session.DisposeAsync();
        }
    }

    private async ValueTask<StreamableHttpSession?> GetSessionAsync(HttpContext context, string sessionId, RequestId requestId = default)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            await WriteJsonRpcErrorAsync(context,
                "Bad Request: Mcp-Session-Id header is required for GET and DELETE requests when the server is using sessions. " +
                "If your server doesn't need sessions, enable stateless mode by setting HttpServerTransportOptions.SessionMode = HttpServerSessionMode.Stateless. " +
                "See https://csharp.sdk.modelcontextprotocol.io/concepts/stateless/stateless.html for more details.",
                StatusCodes.Status400BadRequest, requestId: requestId);
            return null;
        }

        var (isValid, requestUserId) = GetSessionIdentity(context.User);
        if (!isValid)
        {
            await WriteJsonRpcErrorAsync(context, MissingUserIdClaimMessage, StatusCodes.Status403Forbidden, requestId: requestId);
            return null;
        }

        if (!sessionManager.TryGetValue(sessionId, out var session))
        {
            // Session not found locally. Attempt migration if a handler is registered.
            session = await TryMigrateSessionAsync(context, sessionId, requestUserId);

            if (session is null)
            {
                // -32001 isn't part of the MCP standard, but this is what the typescript-sdk currently does.
                // One of the few other usages I found was from some Ethereum JSON-RPC documentation and this
                // JSON-RPC library from Microsoft called StreamJsonRpc where it's called JsonRpcErrorCode.NoMarshaledObjectFound
                // https://learn.microsoft.com/dotnet/api/streamjsonrpc.protocol.jsonrpcerrorcode?view=streamjsonrpc-2.9#fields
                await WriteJsonRpcErrorAsync(context, "Session not found", StatusCodes.Status404NotFound, -32001, requestId);
                return null;
            }
        }

        if (session.UserId != requestUserId)
        {
            await WriteJsonRpcErrorAsync(context,
                "Forbidden: The currently authenticated user does not match the user who initiated the session.",
                StatusCodes.Status403Forbidden, requestId: requestId);
            return null;
        }

        context.Response.Headers[McpSessionIdHeaderName] = session.Id;
        context.Features.Set(session.Server);
        return session;
    }

    private async ValueTask<StreamableHttpSession?> TryMigrateSessionAsync(
        HttpContext context,
        string sessionId,
        UserIdClaim? requestUserId)
    {
#pragma warning disable MCP9006 // Stateful Streamable HTTP options are obsolete but still wired up internally.
        if (HttpServerTransportOptions.SessionMigrationHandler is not { } handler)
        {
            return null;
        }
#pragma warning restore MCP9006

        var migrationLock = _migrationLocks.GetOrAdd(sessionId, static _ => new SemaphoreSlim(1, 1));
        await migrationLock.WaitAsync(context.RequestAborted);
        try
        {
            // Re-check after acquiring the lock - another thread may have already completed migration.
            if (sessionManager.TryGetValue(sessionId, out var session))
            {
                return session;
            }

            var initParams = await handler.AllowSessionMigrationAsync(context, sessionId, context.RequestAborted);
            if (initParams is null)
            {
                return null;
            }

            var migratedSession = await MigrateSessionAsync(context, sessionId, initParams, requestUserId);

            // Register the session with the session manager while still holding the lock
            // so concurrent requests for the same session ID find it via sessionManager.TryGetValue.
            await migratedSession.EnsureStartedAsync(context.RequestAborted);

            return migratedSession;
        }
        finally
        {
            migrationLock.Release();
            _migrationLocks.TryRemove(sessionId, out _);
        }
    }

    private async ValueTask<StreamableHttpSession?> GetOrCreateSessionAsync(HttpContext context, JsonRpcMessage message, RequestId requestId = default)
    {
        // The 2026-07-28 revision removes the Mcp-Session-Id header and the session concept (SEP-2567)
        // and the initialize handshake (SEP-2575), so over HTTP it never has a session, with no exceptions:
        if (RequiresPerRequestMetadataProtocol(context))
        {
            if (HttpServerTransportOptions.SessionMode is HttpServerSessionMode.Stateful)
            {
                // The author explicitly opted into sessions for every client, which the 2026-07-28 revision
                // cannot provide. Refuse it so a dual-path client falls back to the initialize handshake and
                // gets the session it asked for (SEP-2575 fallback semantics). StatefulForInitializeClients
                // opts out of that downgrade and serves these requests statelessly instead.
                await WriteUnsupportedProtocolVersionErrorAsync(context, requestId);
                return null;
            }

            // Stateless and StatefulForInitializeClients both serve these requests natively, without a session.
            return await StartNewSessionAsync(context, serveStatelessly: true, userId: null);
        }

        var sessionId = context.Request.Headers[McpSessionIdHeaderName].ToString();
        if (string.IsNullOrEmpty(sessionId))
        {
            // In stateful mode, only allow creating new sessions for initialize requests.
            // In stateless mode, every request is independent, so we always create a new session.
            if (!IsStatelessOnly && !AllowNewSessionForNonInitializeRequests
                && message is not JsonRpcRequest { Method: RequestMethods.Initialize })
            {
                await WriteJsonRpcErrorAsync(context,
                    "Bad Request: A new session can only be created by an initialize request. Include a valid Mcp-Session-Id header for non-initialize requests, " +
                    "or enable stateless mode by setting HttpServerTransportOptions.SessionMode = HttpServerSessionMode.Stateless if your server doesn't need sessions. " +
                    "See https://csharp.sdk.modelcontextprotocol.io/concepts/stateless/stateless.html for more details.",
                    StatusCodes.Status400BadRequest, requestId: requestId);
                return null;
            }

            if (IsStatelessOnly)
            {
                return await StartNewSessionAsync(context, serveStatelessly: true, userId: null);
            }

            var (isValid, requestUserId) = GetSessionIdentity(context.User);
            if (!isValid)
            {
                await WriteJsonRpcErrorAsync(context, MissingUserIdClaimMessage, StatusCodes.Status403Forbidden, requestId: requestId);
                return null;
            }

            return await StartNewSessionAsync(context, serveStatelessly: false, userId: requestUserId);
        }
        else if (IsStatelessOnly)
        {
            // In stateless mode, we should not be getting existing sessions via sessionId
            // This path should not be reached in stateless mode
            await WriteJsonRpcErrorAsync(context, "Bad Request: The Mcp-Session-Id header is not supported in stateless mode", StatusCodes.Status400BadRequest, requestId: requestId);
            return null;
        }
        else
        {
            return await GetSessionAsync(context, sessionId, requestId);
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when the request's <c>MCP-Protocol-Version</c> header declares a
    /// revision that operates without sessions, so the server must serve it statelessly. Such requests
    /// do not use an Mcp-Session-Id and never perform the <c>initialize</c> handshake
    /// (SEP-2575 + SEP-2567).
    /// </summary>
    private static bool RequiresPerRequestMetadataProtocol(HttpContext context)
    {
        var protocolVersionHeader = context.Request.Headers[McpProtocolVersionHeaderName].ToString();
        return McpProtocolVersions.RequiresPerRequestMetadata(protocolVersionHeader);
    }

    private async ValueTask<StreamableHttpSession> StartNewSessionAsync(
        HttpContext context,
        bool serveStatelessly,
        UserIdClaim? userId)
    {
        string sessionId;
        StreamableHttpServerTransport transport;

        if (!serveStatelessly)
        {
            sessionId = MakeNewSessionId();
#pragma warning disable MCP9006 // Stateful Streamable HTTP options are obsolete but still wired up internally.
            transport = new(loggerFactory)
            {
                SessionId = sessionId,
                FlowExecutionContextFromRequests = !HttpServerTransportOptions.PerSessionExecutionContext,
                EventStreamStore = HttpServerTransportOptions.EventStreamStore,
                OnSessionInitialized = HttpServerTransportOptions.SessionMigrationHandler is { } handler
                    ? (initParams, ct) => handler.OnSessionInitializedAsync(context, sessionId, initParams, ct)
                    : null,
            };
#pragma warning restore MCP9006

            context.Response.Headers[McpSessionIdHeaderName] = sessionId;
        }
        else
        {
            // In stateless mode, each request is independent. Don't set any session ID on the transport.
            // If in the future we support resuming stateless requests, we should populate
            // the event stream store and retry interval here as well.
            sessionId = "";
            transport = new(loggerFactory)
            {
                Stateless = true,
            };
        }

        return await CreateSessionAsync(context, transport, sessionId, serveStatelessly, userId);
    }

    private async ValueTask<StreamableHttpSession> CreateSessionAsync(
        HttpContext context,
        StreamableHttpServerTransport transport,
        string sessionId,
        bool serveStatelessly,
        UserIdClaim? userId,
        Action<McpServerOptions>? configureOptions = null)
    {
        var mcpServerServices = applicationServices;
        var mcpServerOptions = mcpServerOptionsSnapshot.Value;

        if (serveStatelessly || HttpServerTransportOptions.ConfigureSessionOptions is not null || configureOptions is not null)
        {
            mcpServerOptions = mcpServerOptionsFactory.Create(Options.DefaultName);

            if (serveStatelessly)
            {
                // The session does not outlive the request in stateless mode.
                mcpServerServices = context.RequestServices;
                mcpServerOptions.ScopeRequests = false;
            }

            configureOptions?.Invoke(mcpServerOptions);

            if (HttpServerTransportOptions.ConfigureSessionOptions is { } configureSessionOptions)
            {
                await configureSessionOptions(context, mcpServerOptions, context.RequestAborted);
            }
        }

        var server = McpServer.Create(transport, mcpServerOptions, loggerFactory, mcpServerServices);
        context.Features.Set(server);

        var session = new StreamableHttpSession(sessionId, transport, server, userId, sessionManager);

#pragma warning disable MCPEXP002 // RunSessionHandler is experimental
        var runSessionAsync = HttpServerTransportOptions.RunSessionHandler ?? RunSessionAsync;
#pragma warning restore MCPEXP002
        session.ServerRunTask = runSessionAsync(context, server, session.SessionClosed);

        return session;
    }

    private async ValueTask<StreamableHttpSession> MigrateSessionAsync(
        HttpContext context,
        string sessionId,
        InitializeRequestParams initializeParams,
        UserIdClaim? userId)
    {
        var transport = new StreamableHttpServerTransport(loggerFactory)
        {
            SessionId = sessionId,
#pragma warning disable MCP9006 // Stateful Streamable HTTP options are obsolete but still wired up internally.
            FlowExecutionContextFromRequests = !HttpServerTransportOptions.PerSessionExecutionContext,
            EventStreamStore = HttpServerTransportOptions.EventStreamStore,
#pragma warning restore MCP9006
        };

        // Initialize the transport with the migrated session's init params.
        await transport.HandleInitializeRequestAsync(initializeParams);

        context.Response.Headers[McpSessionIdHeaderName] = sessionId;

        return await CreateSessionAsync(
            context,
            transport,
            sessionId,
            serveStatelessly: false,
            userId,
            options =>
        {
            options.KnownClientInfo = initializeParams.ClientInfo;
            options.KnownClientCapabilities = initializeParams.Capabilities;
        });
    }

#pragma warning disable MCP9006 // Stateful Streamable HTTP resumability types are obsolete but still wired up internally.
    private async ValueTask<ISseEventStreamReader?> GetEventStreamReaderAsync(HttpContext context, string lastEventId)
    {
        if (HttpServerTransportOptions.EventStreamStore is not { } eventStreamStore)
#pragma warning restore MCP9006
        {
            await WriteJsonRpcErrorAsync(context,
                "Bad Request: This server does not support resuming streams.",
                StatusCodes.Status400BadRequest);
            return null;
        }

        var eventStreamReader = await eventStreamStore.GetStreamReaderAsync(lastEventId, context.RequestAborted);
        if (eventStreamReader is null)
        {
            await WriteJsonRpcErrorAsync(context,
                "Bad Request: The specified Last-Event-ID is either invalid or expired.",
                StatusCodes.Status400BadRequest);
            return null;
        }

        return eventStreamReader;
    }

    private static Task WriteJsonRpcErrorAsync(HttpContext context, string errorMessage, int statusCode, int errorCode = -32000, RequestId requestId = default)
    {
        var jsonRpcError = new JsonRpcError
        {
            Id = requestId,
            Error = new()
            {
                Code = errorCode,
                Message = errorMessage,
            },
        };
        return Results.Json(jsonRpcError, s_errorTypeInfo, statusCode: statusCode).ExecuteAsync(context);
    }

    internal static void InitializeSseResponse(HttpContext context)
    {
        context.Response.Headers.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache,no-store";

        // Make sure we disable all response buffering for SSE.
        context.Response.Headers.ContentEncoding = "identity";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        context.Features.GetRequiredFeature<IHttpResponseBodyFeature>().DisableBuffering();
    }

    internal static string MakeNewSessionId()
    {
        Span<byte> buffer = stackalloc byte[16];
        RandomNumberGenerator.Fill(buffer);
        return WebEncoders.Base64UrlEncode(buffer);
    }

    internal static async Task<JsonRpcMessage?> ReadJsonRpcMessageAsync(HttpContext context)
    {
        // Implementation for reading a JSON-RPC message from the request body
        var message = await context.Request.ReadFromJsonAsync(s_messageTypeInfo, context.RequestAborted);

        if (message is not null)
        {
            PopulateMessageContext(context, message);
        }

        return message;
    }

    private static void PopulateMessageContext(HttpContext context, JsonRpcMessage message)
    {
        var protocolVersion = context.Request.Headers[McpProtocolVersionHeaderName].ToString();
        var isAuthenticated = context.User.Identities.Any(static identity => identity.IsAuthenticated);

        if (isAuthenticated || !string.IsNullOrEmpty(protocolVersion))
        {
            message.Context ??= new();

            if (isAuthenticated)
            {
                message.Context.User = context.User;
            }

            if (!string.IsNullOrEmpty(protocolVersion))
            {
                message.Context.ProtocolVersion = protocolVersion;
            }
        }
    }

    internal static Task RunSessionAsync(HttpContext httpContext, McpServer session, CancellationToken requestAborted)
        => session.RunAsync(requestAborted);

    internal static (bool IsValid, UserIdClaim? UserId) GetSessionIdentity(ClaimsPrincipal user)
    {
        var authenticatedIdentities = user.Identities.Where(static identity => identity.IsAuthenticated).ToArray();
        if (authenticatedIdentities.Length == 0)
        {
            return (true, null);
        }

        // Prefer SignalR's NameIdentifier claim, with sub and UPN as fallbacks.
        // Antiforgery checks sub first; preserve our existing order for compatibility.
        var claim = FindFirstClaim(authenticatedIdentities, ClaimTypes.NameIdentifier)
            ?? FindFirstClaim(authenticatedIdentities, "sub")
            ?? FindFirstClaim(authenticatedIdentities, ClaimTypes.Upn);
        if (claim is null || string.IsNullOrEmpty(claim.Value))
        {
            return (false, null);
        }

        return (true, new(claim.Type, claim.Value, claim.Issuer));
    }

    private static Claim? FindFirstClaim(IEnumerable<ClaimsIdentity> authenticatedIdentities, string claimType)
    {
        foreach (var identity in authenticatedIdentities)
        {
            var claim = identity.FindFirst(claimType);
            if (claim is not null)
            {
                return claim;
            }
        }

        return null;
    }

    internal static JsonTypeInfo<T> GetRequiredJsonTypeInfo<T>() => (JsonTypeInfo<T>)McpJsonUtilities.ProtocolOptions.GetTypeInfo(typeof(T));

    /// <summary>
    /// Validates that a request riding a per-request-metadata protocol revision carries the required
    /// <c>_meta</c> fields beyond the protocol version (which <see cref="ValidateProtocolVersionEnvelope"/>
    /// already checked): <c>io.modelcontextprotocol/clientCapabilities</c>, which must be present and a
    /// JSON object. Performed at the HTTP layer so the rejection can use 400 Bad Request as SEP-2575
    /// requires; a malformed (non-object) value would otherwise fail later during deserialization as a
    /// generic internal error on a 200 response. <c>clientInfo</c> is optional, so its absence is not
    /// rejected.
    /// </summary>
    private static bool ValidateRequiredPerRequestMeta(
        HttpContext context,
        JsonRpcMessage message,
        [NotNullWhen(false)] out JsonRpcErrorDetail? errorDetail)
    {
        var protocolVersionHeader = context.Request.Headers[McpProtocolVersionHeaderName].ToString();
        if (message is JsonRpcRequest { Params: var requestParams } &&
            McpProtocolVersions.RequiresPerRequestMetadata(protocolVersionHeader) &&
            (requestParams is not JsonObject paramsObj ||
             paramsObj["_meta"] is not JsonObject metaObj ||
             metaObj[MetaKeys.ClientCapabilities] is not JsonObject))
        {
            errorDetail = new JsonRpcErrorDetail
            {
                Code = (int)McpErrorCode.InvalidParams,
                Message = $"Requests using protocol version '{protocolVersionHeader}' must include '_meta/{MetaKeys.ClientCapabilities}' as a JSON object.",
            };
            return false;
        }

        errorDetail = null;
        return true;
    }

    /// <summary>
    /// Validates the MCP-Protocol-Version header if present. A missing header is allowed for backwards compatibility,
    /// but an invalid or unsupported value must be rejected with 400 Bad Request per the MCP spec. Per SEP-2575, the
    /// rejection uses the <see cref="McpErrorCode.UnsupportedProtocolVersion"/> error code with a data payload
    /// listing the server's supported versions so the client can select a fallback.
    /// </summary>
    private static bool ValidateProtocolVersionHeader(
        HttpContext context,
        IReadOnlyList<string> supportedProtocolVersions,
        bool stateless,
        [NotNullWhen(false)] out JsonRpcErrorDetail? errorDetail)
    {
        var protocolVersionHeader = context.Request.Headers[McpProtocolVersionHeaderName].ToString();
        if (!string.IsNullOrEmpty(protocolVersionHeader) &&
            !supportedProtocolVersions.Contains(protocolVersionHeader))
        {
            // On a stateless server, restrict the advertised list to the per-request-metadata
            // revisions: those are what server/discover advertises, and SEP-2575 clients use this
            // list to pick a retry version for server/discover, so the two must agree. Requests for
            // the older initialize-handshake revisions are still accepted above; only the error
            // payload for unknown versions narrows. Stateful servers keep the full configured list
            // (their 2026-07-28 refusal advertises the session-supporting versions separately in
            // WriteUnsupportedProtocolVersionErrorAsync).
            IReadOnlyList<string> advertisedVersions = supportedProtocolVersions;
            if (stateless)
            {
                var metadataVersions = supportedProtocolVersions.Where(McpProtocolVersions.RequiresPerRequestMetadata).ToArray();
                if (metadataVersions.Length > 0)
                {
                    advertisedVersions = metadataVersions;
                }
            }

            errorDetail = new JsonRpcErrorDetail
            {
                Code = (int)McpErrorCode.UnsupportedProtocolVersion,
                Message = $"Bad Request: The MCP-Protocol-Version header value '{protocolVersionHeader}' is not supported.",
                Data = JsonSerializer.SerializeToNode(
                    new UnsupportedProtocolVersionErrorData
                    {
                        Supported = [.. advertisedVersions],
                        Requested = protocolVersionHeader,
                    },
                    GetRequiredJsonTypeInfo<UnsupportedProtocolVersionErrorData>()),
            };
            return false;
        }

        errorDetail = null;
        return true;
    }

    private static string[] GetConfiguredSupportedProtocolVersions(string? protocolVersion)
    {
        if (protocolVersion is null)
        {
            return s_supportedProtocolVersions;
        }

        if (!McpProtocolVersions.IsSupportedProtocolVersion(protocolVersion))
        {
            throw new McpException(
                $"Unsupported server protocol version '{protocolVersion}'. Supported protocol versions: " +
                string.Join(", ", McpProtocolVersions.SupportedProtocolVersions) + ".");
        }

        return [protocolVersion];
    }

    /// <summary>
    /// Validates that HTTP requests declare matching protocol versions in the
    /// <c>MCP-Protocol-Version</c> header and the corresponding body field.
    /// </summary>
    private static bool ValidateProtocolVersionEnvelope(
        HttpContext context,
        JsonRpcMessage message,
        [NotNullWhen(false)] out JsonRpcErrorDetail? errorDetail)
    {
        if (message is not (JsonRpcRequest or JsonRpcNotification))
        {
            errorDetail = null;
            return true;
        }

        var protocolVersionHeader = context.Request.Headers[McpProtocolVersionHeaderName].ToString();

        if (message is JsonRpcRequest { Method: RequestMethods.Initialize, Params: JsonObject initializeParams } &&
            initializeParams["protocolVersion"] is JsonValue initializeProtocolVersionValue &&
            initializeProtocolVersionValue.TryGetValue(out string? initializeProtocolVersion) &&
            !string.IsNullOrEmpty(protocolVersionHeader) &&
            !string.Equals(protocolVersionHeader, initializeProtocolVersion, StringComparison.Ordinal))
        {
            errorDetail = CreateHeaderMismatchError(
                $"Bad Request: The {McpProtocolVersionHeaderName} header value '{protocolVersionHeader}' does not match body params.protocolVersion value '{initializeProtocolVersion}'.");
            return false;
        }

        // Legacy headers leave reserved metadata opaque. Without a header, let the core server resolve
        // the version from the session or metadata, falling back to legacy handling when neither selects one.
        if (string.IsNullOrEmpty(protocolVersionHeader) ||
            McpProtocolVersions.SupportsInitializeHandshake(protocolVersionHeader))
        {
            errorDetail = null;
            return true;
        }

        // Header validity was checked first, so only supported modern headers reach this point.
        if (!TryGetProtocolVersionMeta(message, out var protocolVersionMeta))
        {
            // Notifications are exempt from the required-_meta rejection: they are fire-and-forget
            // (a JSON-RPC error response has no recipient), and rejecting them silently drops
            // client signals like notifications/cancelled, leaving server-side work running.
            if (message is not JsonRpcRequest)
            {
                errorDetail = null;
                return true;
            }

            // A missing (rather than mismatched) per-request metadata field is an Invalid params
            // rejection per SEP-2575; HeaderMismatch (-32020) is reserved for values that are
            // present on both sides but disagree.
            errorDetail = new JsonRpcErrorDetail
            {
                Code = (int)McpErrorCode.InvalidParams,
                Message = $"Requests using protocol version '{protocolVersionHeader}' must include '_meta/{MetaKeys.ProtocolVersion}'.",
            };
            return false;
        }

        if (!string.Equals(protocolVersionHeader, protocolVersionMeta, StringComparison.Ordinal))
        {
            errorDetail = CreateHeaderMismatchError(
                $"Bad Request: The {McpProtocolVersionHeaderName} header value '{protocolVersionHeader}' does not match body _meta/{MetaKeys.ProtocolVersion} value '{protocolVersionMeta}'.");
            return false;
        }

        errorDetail = null;
        return true;
    }

    private static JsonRpcErrorDetail CreateHeaderMismatchError(string message) => new()
    {
        Code = (int)McpErrorCode.HeaderMismatch,
        Message = message,
    };

    private static bool TryGetProtocolVersionMeta(JsonRpcMessage message, [NotNullWhen(true)] out string? protocolVersion)
    {
        var parameters = message switch
        {
            JsonRpcRequest request => request.Params,
            JsonRpcNotification notification => notification.Params,
            _ => null,
        };

        string? value = null;
        if (parameters is JsonObject paramsObj &&
            paramsObj["_meta"] is JsonObject metaObj &&
            metaObj[MetaKeys.ProtocolVersion] is JsonValue protocolVersionValue &&
            protocolVersionValue.TryGetValue(out value) &&
            !string.IsNullOrEmpty(value))
        {
            protocolVersion = value;
            return true;
        }

        protocolVersion = null;
        return false;
    }

    /// <summary>
    /// Refuses a 2026-07-28 (or later) request on a fully stateful server
    /// (<see cref="HttpServerSessionMode.Stateful"/>). Starting with that revision, Streamable HTTP no longer
    /// has sessions (SEP-2567), so it cannot honor the author's opt-in to sessions; we return
    /// <see cref="McpErrorCode.UnsupportedProtocolVersion"/> with a supported-versions list that excludes
    /// 2026-07-28 and later. A dual-path client then falls back to the initialize handshake (SEP-2575).
    /// <see cref="HttpServerSessionMode.StatefulForInitializeClients"/> serves the request statelessly instead
    /// of refusing it.
    /// </summary>
    private static Task WriteUnsupportedProtocolVersionErrorAsync(HttpContext context, RequestId requestId = default)
    {
        var requestedProtocolVersion = context.Request.Headers[McpProtocolVersionHeaderName].ToString();
        var errorDetail = new JsonRpcErrorDetail
        {
            Code = (int)McpErrorCode.UnsupportedProtocolVersion,
            Message = $"Bad Request: Starting with protocol version '{McpProtocolVersions.July2026ProtocolVersion}', Streamable HTTP does not support sessions and is not supported when the server is configured with sessions enabled (HttpServerTransportOptions.SessionMode = HttpServerSessionMode.Stateful). " +
                "Use the initialize handshake with a protocol version that still supports sessions instead, or set HttpServerTransportOptions.SessionMode = HttpServerSessionMode.StatefulForInitializeClients to serve this version statelessly.",
            Data = JsonSerializer.SerializeToNode(
                new UnsupportedProtocolVersionErrorData
                {
                    Supported = s_sessionSupportingProtocolVersions,
                    Requested = requestedProtocolVersion,
                },
                GetRequiredJsonTypeInfo<UnsupportedProtocolVersionErrorData>()),
        };

        return WriteJsonRpcErrorDetailAsync(context, errorDetail, StatusCodes.Status400BadRequest, requestId);
    }

    /// <summary>
    /// Validates standard MCP request headers (Mcp-Method, Mcp-Name) and custom parameter headers
    /// (Mcp-Param-*) against the JSON-RPC request body.
    /// Validation is only performed for protocol versions that include the HTTP Standardization feature.
    /// </summary>
    /// <param name="context">The HTTP context containing the request headers.</param>
    /// <param name="message">The JSON-RPC message to validate against.</param>
    /// <param name="serverOptions">The server options containing tools and custom request routing metadata.</param>
    /// <param name="errorMessage">Set to the error message if validation fails; null otherwise.</param>
    /// <param name="errorCode">
    /// The JSON-RPC error code for a failed validation: <see cref="McpErrorCode.HeaderMismatch"/>, or
    /// <see cref="McpErrorCode.InvalidParams"/> when the body routing value is present but <see langword="null"/>.
    /// </param>
    /// <returns>True if validation passes; false otherwise.</returns>
    internal static bool ValidateMcpHeaders(HttpContext context, JsonRpcMessage message, McpServerOptions serverOptions, [NotNullWhen(false)] out string? errorMessage, out McpErrorCode errorCode)
    {
        errorCode = McpErrorCode.HeaderMismatch;

        // Only validate for protocol versions that support standard headers.
        var protocolVersion = context.Request.Headers[McpProtocolVersionHeaderName].ToString();
        if (!McpProtocolVersions.RequiresStandardHeaders(protocolVersion))
        {
            errorMessage = null;
            return true;
        }

        // Only validate for JSON-RPC requests and notifications, not responses.
        if (!(message is JsonRpcRequest || message is JsonRpcNotification))
        {
            errorMessage = null;
            return true;
        }

        // For requests that support standard headers, the Mcp-Method header must be present
        // and match the method in the JSON-RPC body.
        if (!context.Request.Headers.ContainsKey(McpHttpHeaders.Method))
        {
            errorMessage = "Missing required Mcp-Method header.";
            return false;
        }

        var mcpMethodInHeader = context.Request.Headers[McpHttpHeaders.Method].ToString().Trim();
        var mcpMethodInBody = message switch
        {
            JsonRpcRequest request => request.Method,
            JsonRpcNotification notification => notification.Method,
            _ => null, // This case is already ruled out by the earlier check, but we need it to satisfy the compiler.
        };

        if (!string.Equals(mcpMethodInHeader, mcpMethodInBody, StringComparison.Ordinal))
        {
            errorMessage = $"Header mismatch: Mcp-Method header value '{mcpMethodInHeader}' does not match body value '{mcpMethodInBody}'.";
            return false;
        }

#pragma warning disable MCPEXP002
        var routingNameParameter = GetRoutingNameParameter(mcpMethodInBody, serverOptions.RequestHandlers);
#pragma warning restore MCPEXP002
        if (routingNameParameter is null)
        {
            errorMessage = null;
            return true;
        }

        // For these requests, the Mcp-Name header must be present and match the name or uri in the JSON-RPC body.
        if (!context.Request.Headers.ContainsKey(McpHttpHeaders.Name))
        {
            errorMessage = "Missing required Mcp-Name header.";
            return false;
        }

        var mcpNameInHeader = context.Request.Headers[McpHttpHeaders.Name].ToString().Trim();

        // Per SEP-2243, non-ASCII Mcp-Name values MUST be Base64-encoded using the
        // "=?base64?...?=" wrapper. Reject raw values containing characters outside the valid
        // HTTP header value range, then decode so the comparison below is against the
        // decoded value (mirrors the Mcp-Param-* validation in ValidateCustomParamHeaders).
        if (!IsValidHeaderValue(mcpNameInHeader))
        {
            errorMessage = "Header mismatch: Mcp-Name header contains invalid characters.";
            return false;
        }

        var decodedMcpNameInHeader = McpHeaderEncoder.DecodeValue(mcpNameInHeader);
        if (decodedMcpNameInHeader is null)
        {
            errorMessage = "Header mismatch: Mcp-Name header contains invalid Base64 encoding.";
            return false;
        }

        // Extract the params and name value from the body based on the method, if present.
        var bodyParams = message switch
        {
            JsonRpcRequest request => request.Params,
            JsonRpcNotification notification => notification.Params,
            _ => null,
        };

        // An explicit JSON null is a malformed params value, not a value that disagrees with the header.
        if (bodyParams is JsonObject routingParams &&
            routingParams.TryGetPropertyValue(routingNameParameter, out var routingValue) &&
            routingValue is null)
        {
            errorMessage = $"Invalid params: body '{routingNameParameter}' value must be a string, not null.";
            errorCode = McpErrorCode.InvalidParams;
            return false;
        }

        var mcpNameInBody = GetJsonNodeStringProperty(bodyParams, routingNameParameter);

        // Check that the header value matches the body value if the body value is present.
        if (!string.Equals(decodedMcpNameInHeader, mcpNameInBody, StringComparison.Ordinal))
        {
            errorMessage = $"Header mismatch: Mcp-Name header value '{mcpNameInHeader}' does not match body value '{mcpNameInBody}'.";
            return false;
        }

        // Validate Mcp-Param-* custom headers against tool schema
        if (!ValidateCustomParamHeaders(context, message, serverOptions.ToolCollection, out errorMessage))
        {
            return false;
        }

        errorMessage = null;
        return true;
    }

#pragma warning disable MCPEXP002
    private static string? GetRoutingNameParameter(
        string? method,
        IList<McpServerRequestHandler>? requestHandlers)
    {
        var builtInParameter = method switch
        {
            RequestMethods.ToolsCall or RequestMethods.PromptsGet => "name",
            RequestMethods.ResourcesRead => "uri",
            _ => null,
        };

        if (builtInParameter is not null)
        {
            return builtInParameter;
        }

        if (requestHandlers is not null)
        {
            foreach (var requestHandler in requestHandlers)
            {
                if (string.Equals(requestHandler.Method, method, StringComparison.Ordinal))
                {
                    return requestHandler.RoutingNameParameter;
                }
            }
        }

        return null;
    }
#pragma warning restore MCPEXP002

    /// <summary>
    /// Validates that all parameters annotated with <c>x-mcp-header</c> in the tool's input schema
    /// have corresponding <c>Mcp-Param-*</c> headers present in the request, and that any present
    /// <c>Mcp-Param-*</c> headers have valid encoding.
    /// </summary>
    private static bool ValidateCustomParamHeaders(
        HttpContext context,
        JsonRpcMessage message,
        McpServerPrimitiveCollection<McpServerTool>? toolCollection,
        [NotNullWhen(false)] out string? errorMessage)
    {
        // Custom param headers are only relevant for tools/call requests
        if (message is not JsonRpcRequest { Method: RequestMethods.ToolsCall, Params: { } bodyParams })
        {
            errorMessage = null;
            return true;
        }

        // Look up the tool to check for x-mcp-header annotations in the schema
        var toolName = GetJsonNodeStringProperty(bodyParams, "name");
        if (toolName is null || toolCollection is null || !toolCollection.TryGetPrimitive(toolName, out var tool))
        {
            errorMessage = null;
            return true;
        }

        var inputSchema = tool.ProtocolTool.InputSchema;
        if (inputSchema.ValueKind != System.Text.Json.JsonValueKind.Object ||
            !inputSchema.TryGetProperty("properties", out var properties) ||
            properties.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            errorMessage = null;
            return true;
        }

        // Get the arguments from the body for value comparison
        System.Text.Json.Nodes.JsonNode? arguments = null;
        if (bodyParams is System.Text.Json.Nodes.JsonObject paramsObj)
        {
            paramsObj.TryGetPropertyValue("arguments", out arguments);
        }

        // Check that every x-mcp-header annotated parameter has a corresponding header,
        // that the header value is validly encoded, and that it matches the body value.
        return ValidateCustomParamHeadersFromProperties(context, properties, arguments, out errorMessage);
    }

    /// <summary>
    /// Recursively validates x-mcp-header annotated properties at any nesting depth.
    /// </summary>
    private static bool ValidateCustomParamHeadersFromProperties(
        HttpContext context,
        System.Text.Json.JsonElement properties,
        System.Text.Json.Nodes.JsonNode? arguments,
        [NotNullWhen(false)] out string? errorMessage)
    {
        foreach (var property in properties.EnumerateObject())
        {
            if (property.Value.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                continue;
            }

            // Recurse into nested object properties
            if (property.Value.TryGetProperty("properties", out var nestedProperties) &&
                nestedProperties.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                System.Text.Json.Nodes.JsonNode? nestedArgs = null;
                if (arguments is System.Text.Json.Nodes.JsonObject parentObj)
                {
                    parentObj.TryGetPropertyValue(property.Name, out nestedArgs);
                }

                if (!ValidateCustomParamHeadersFromProperties(context, nestedProperties, nestedArgs, out errorMessage))
                {
                    return false;
                }
            }

            if (!property.Value.TryGetProperty("x-mcp-header", out var headerNameElement))
            {
                continue;
            }

            var headerName = headerNameElement.GetString();
            if (string.IsNullOrEmpty(headerName))
            {
                continue;
            }

            var fullHeaderName = $"{McpHttpHeaders.ParamPrefix}{headerName}";
            if (!context.Request.Headers.ContainsKey(fullHeaderName))
            {
                // Per the SEP: if the parameter value is null or not provided in
                // the arguments, the client MUST omit the header and the server
                // MUST NOT expect it. Only reject when a non-null value is present
                // in the body but the header is missing.
                bool hasNonNullBodyValue = arguments is System.Text.Json.Nodes.JsonObject argsForMissing &&
                    argsForMissing.TryGetPropertyValue(property.Name, out var argForMissing) &&
                    argForMissing is not null &&
                    argForMissing.GetValueKind() != System.Text.Json.JsonValueKind.Null;

                if (hasNonNullBodyValue)
                {
                    errorMessage = $"Missing required {fullHeaderName} header for parameter '{property.Name}' annotated with x-mcp-header.";
                    return false;
                }

                continue;
            }

            var actualHeaderValue = context.Request.Headers[fullHeaderName].ToString().Trim();

            // Validate the raw header value for invalid characters per SEP.
            // Servers MUST reject headers containing characters outside the valid HTTP header value range.
            if (!IsValidHeaderValue(actualHeaderValue))
            {
                errorMessage = $"Header mismatch: {fullHeaderName} header contains invalid characters.";
                return false;
            }

            var decodedActual = McpHeaderEncoder.DecodeValue(actualHeaderValue);
            if (decodedActual is null)
            {
                errorMessage = $"Header mismatch: {fullHeaderName} header contains invalid Base64 encoding.";
                return false;
            }

            // Verify the header value matches the argument value in the body
            if (arguments is System.Text.Json.Nodes.JsonObject argsObj &&
                argsObj.TryGetPropertyValue(property.Name, out var argNode) &&
                argNode is not null)
            {
                var expectedHeaderValue = McpHeaderEncoder.ConvertToHeaderValue(argNode);
                if (expectedHeaderValue is not null)
                {
                    var decodedExpected = McpHeaderEncoder.DecodeValue(expectedHeaderValue);
                    switch (ValuesMatch(decodedActual, decodedExpected, property.Value))
                    {
                        case HeaderValueComparison.IntegerOutOfRange:
                            errorMessage = $"Header mismatch: {fullHeaderName} integer value for parameter '{property.Name}' is outside the JavaScript safe integer range (-{MaxSafeInteger} to {MaxSafeInteger}).";
                            return false;
                        case HeaderValueComparison.Mismatch:
                            errorMessage = $"Header mismatch: {fullHeaderName} header value does not match body argument '{property.Name}'.";
                            return false;
                    }
                }
            }
        }

        errorMessage = null;
        return true;
    }

    private static string? GetJsonNodeStringProperty(System.Text.Json.Nodes.JsonNode? node, string propertyName)
    {
        if (node is System.Text.Json.Nodes.JsonObject obj && obj.TryGetPropertyValue(propertyName, out var value))
        {
            return value?.GetValue<string>();
        }

        return null;
    }

    // Valid HTTP header field-value characters per RFC 9110: horizontal tab (0x09),
    // space (0x20), and visible ASCII (0x21-0x7E).
    private static readonly SearchValues<char> s_validHeaderValueChars =
        SearchValues.Create("\t !\"#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~");

    /// <summary>
    /// Validates that a header value contains only characters allowed in HTTP header field values
    /// per RFC 9110: visible ASCII (0x21-0x7E), space (0x20), and horizontal tab (0x09).
    /// </summary>
    private static bool IsValidHeaderValue(string value) =>
        value.AsSpan().IndexOfAnyExcept(s_validHeaderValueChars) < 0;

    /// <summary>
    /// The maximum magnitude for an integer that can be represented exactly by an IEEE 754
    /// double-precision value (2^53 - 1). Per SEP-2243 integer x-mcp-header values MUST be within
    /// the JavaScript safe integer range (-2^53+1 to 2^53-1).
    /// </summary>
    private const long MaxSafeInteger = 9007199254740991L;

    private enum HeaderValueComparison
    {
        Match,
        Mismatch,
        IntegerOutOfRange,
    }

    /// <summary>
    /// Compares two decoded header values. For <c>integer</c>-typed parameters the values are
    /// compared numerically (so cross-SDK forms such as <c>"42"</c> and <c>"42.0"</c> are treated
    /// as equal) and validated against the JavaScript safe integer range per SEP-2243.
    /// </summary>
    private static HeaderValueComparison ValuesMatch(string? actual, string? expected, System.Text.Json.JsonElement propertySchema)
    {
        // Per SEP-2243, x-mcp-header may only be applied to integer, string, or boolean parameters.
        // For "integer" the spec recommends numeric comparison so that representations like "42" and
        // "42.0" are considered equal, while still requiring values to stay within the safe range.
        // This must run before the ordinal comparison below so that an invalid integer value is
        // rejected even when the header and body strings are byte-for-byte identical.
        if (actual is not null && expected is not null && SchemaTypeIsInteger(propertySchema))
        {
            var actualResult = ParseSafeInteger(actual, out long actualValue);
            var expectedResult = ParseSafeInteger(expected, out long expectedValue);

            // A numeric value outside the safe integer range is always rejected.
            if (actualResult == SafeIntegerParse.OutOfRange || expectedResult == SafeIntegerParse.OutOfRange)
            {
                return HeaderValueComparison.IntegerOutOfRange;
            }

            if (actualResult == SafeIntegerParse.SafeInteger && expectedResult == SafeIntegerParse.SafeInteger)
            {
                return actualValue == expectedValue ? HeaderValueComparison.Match : HeaderValueComparison.Mismatch;
            }

            // A numeric-but-non-integer value (e.g. "42.5") for an integer-typed parameter is invalid
            // and must not be allowed to slip through the ordinal comparison just because the header
            // and body strings happen to be identical.
            if (actualResult == SafeIntegerParse.NonInteger || expectedResult == SafeIntegerParse.NonInteger)
            {
                return HeaderValueComparison.Mismatch;
            }

            // Otherwise at least one side is not numeric at all (NotNumeric); fall through to the
            // ordinal comparison below.
        }

        return string.Equals(actual, expected, StringComparison.Ordinal)
            ? HeaderValueComparison.Match
            : HeaderValueComparison.Mismatch;
    }

    /// <summary>
    /// Determines whether the property schema's <c>type</c> keyword declares an <c>integer</c> type,
    /// either directly or as a member of a JSON Schema union array (e.g. <c>["integer", "null"]</c>).
    /// </summary>
    private static bool SchemaTypeIsInteger(System.Text.Json.JsonElement propertySchema)
    {
        if (!propertySchema.TryGetProperty("type", out var typeElement))
        {
            return false;
        }

        switch (typeElement.ValueKind)
        {
            case System.Text.Json.JsonValueKind.String:
                return typeElement.ValueEquals("integer");

            case System.Text.Json.JsonValueKind.Array:
                foreach (var entry in typeElement.EnumerateArray())
                {
                    if (entry.ValueKind == System.Text.Json.JsonValueKind.String && entry.ValueEquals("integer"))
                    {
                        return true;
                    }
                }

                return false;

            default:
                return false;
        }
    }

    /// <summary>
    /// Classifies how a header/body string parses as a SEP-2243 integer value.
    /// </summary>
    private enum SafeIntegerParse
    {
        /// <summary>A whole number within the JavaScript safe integer range.</summary>
        SafeInteger,

        /// <summary>A numeric value whose magnitude is outside the safe integer range.</summary>
        OutOfRange,

        /// <summary>A numeric value that is not a whole number (e.g. <c>"42.5"</c>).</summary>
        NonInteger,

        /// <summary>The value is not a numeric literal at all.</summary>
        NotNumeric,
    }

    /// <summary>
    /// Parses a header/body value as a whole integer within the JavaScript safe integer range.
    /// Decimal and exponent forms whose fractional part is zero (e.g. <c>"42.0"</c>, <c>"4.2e1"</c>)
    /// are accepted. <see cref="long.TryParse(string, System.Globalization.NumberStyles, IFormatProvider, out long)"/>
    /// inspects the actual digits (so it rejects non-integers such as <c>"42.5"</c> without rounding)
    /// and fails fast on overflow (so a huge literal such as <c>"1e1000000"</c> cannot allocate a
    /// large number).
    /// </summary>
    private static SafeIntegerParse ParseSafeInteger(string text, out long value)
    {
        value = 0;

        const System.Globalization.NumberStyles Styles =
            System.Globalization.NumberStyles.AllowLeadingSign |
            System.Globalization.NumberStyles.AllowDecimalPoint |
            System.Globalization.NumberStyles.AllowExponent;

        if (long.TryParse(text, Styles, System.Globalization.CultureInfo.InvariantCulture, out long parsed))
        {
            if (parsed < -MaxSafeInteger || parsed > MaxSafeInteger)
            {
                return SafeIntegerParse.OutOfRange;
            }

            value = parsed;
            return SafeIntegerParse.SafeInteger;
        }

        // The value is not representable as a 64-bit integer. Use double only as an order-of-magnitude
        // gate to distinguish a numeric literal beyond the safe range (e.g. "1e100") from a numeric but
        // non-integer value (e.g. "42.5"). double's loss of precision is irrelevant for this magnitude
        // comparison because every in-range value was already handled exactly by long.TryParse above.
        if (double.TryParse(text, Styles, System.Globalization.CultureInfo.InvariantCulture, out double d))
        {
            return System.Math.Abs(d) > MaxSafeInteger ? SafeIntegerParse.OutOfRange : SafeIntegerParse.NonInteger;
        }

        return SafeIntegerParse.NotNumeric;
    }

    /// <summary>
    /// Runs the body checks that compare the JSON-RPC message with the request headers. Returns the first error,
    /// or <see langword="null"/> when the request passes. Can throw <see cref="InvalidOperationException"/> when
    /// the body contains a value or property name that cannot be read; the caller maps that to a 400.
    /// </summary>
    private static JsonRpcErrorDetail? ValidateRequestEnvelopeAndHeaders(HttpContext context, JsonRpcMessage message, McpServerOptions serverOptions)
    {
        if (!ValidateProtocolVersionEnvelope(context, message, out var protocolVersionEnvelopeError))
        {
            return protocolVersionEnvelopeError;
        }

        if (!ValidateMcpHeaders(context, message, serverOptions, out var errorMessage, out var errorCode))
        {
            return new() { Code = (int)errorCode, Message = errorMessage };
        }

        if (!ValidateRequiredPerRequestMeta(context, message, out var requiredMetaError))
        {
            return requiredMetaError;
        }

        return null;
    }

    private static Task WriteJsonRpcErrorDetailAsync(HttpContext context, JsonRpcErrorDetail detail, int statusCode, RequestId requestId = default)
    {
        var jsonRpcError = new JsonRpcError { Id = requestId, Error = detail };
        return Results.Json(jsonRpcError, s_errorTypeInfo, statusCode: statusCode).ExecuteAsync(context);
    }

    private static bool MatchesApplicationJsonMediaType(MediaTypeHeaderValue acceptHeaderValue)
        => acceptHeaderValue.MatchesMediaType("application/json");

    private static bool MatchesTextEventStreamMediaType(MediaTypeHeaderValue acceptHeaderValue)
        => acceptHeaderValue.MatchesMediaType("text/event-stream");

    [LoggerMessage(Level = LogLevel.Debug, Message = "Rejected a POST request with 400 Bad Request because a value in the request could not be read.")]
    private partial void LogRequestValueCouldNotBeRead(Exception exception);
}
