using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

string? url = args.FirstOrDefault() ?? Environment.GetEnvironmentVariable("MCP_URL");
if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? endpoint) || endpoint.Scheme is not ("http" or "https"))
{
    Console.Error.WriteLine("Usage: StdioToHttpBridge <http(s) MCP endpoint URL> (or set MCP_URL)");
    return 1;
}

// stdout carries only MCP messages, so all logging must go to stderr.
using ILoggerFactory loggerFactory = LoggerFactory.Create(builder => builder
    .AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace)
    .SetMinimumLevel(LogLevel.Warning));
ILogger logger = loggerFactory.CreateLogger("StdioToHttpBridge");

// Read the key from the environment rather than the command line, where other processes could see it.
Dictionary<string, string> headers = [];
if (Environment.GetEnvironmentVariable("MCP_API_KEY") is { Length: > 0 } apiKey)
{
    headers["X-API-Key"] = apiKey;
}

// The stdio client decides how long to wait for a request, so don't impose HttpClient's default 100 second timeout.
using HttpClient httpClient = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(30) })
{
    Timeout = Timeout.InfiniteTimeSpan,
};

await using HttpClientTransport httpTransport = new(new()
{
    Endpoint = endpoint,
    TransportMode = HttpTransportMode.StreamableHttp,
    AdditionalHeaders = headers,
}, httpClient, loggerFactory);

await using ITransport remote = await httpTransport.ConnectAsync();
await using StdioServerTransport local = new("stdio-to-http-bridge", loggerFactory);

using CancellationTokenSource stopReading = new(); // Stops accepting messages from the stdio client.
using CancellationTokenSource shutdown = new();    // Also aborts the HTTP requests that are in flight.
ConcurrentDictionary<RequestId, CancellationTokenSource> inFlight = new();
List<Task> pendingRequests = [];

Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stopReading.Cancel();
};

Task clientToServer = ForwardClientToServerAsync();
Task serverToClient = ForwardServerToClientAsync();

if (await Task.WhenAny(clientToServer, serverToClient) == clientToServer)
{
    // The stdio client closed stdin, so nobody is waiting for the remaining responses.
    shutdown.Cancel();
    await clientToServer;
    await Task.WhenAll(pendingRequests);
    return 0;
}

// The HTTP session ended, for example because it expired. Report the failure of any request that is
// still in flight, then exit so that the client can start a new bridge.
logger.LogError("The connection to {Endpoint} was closed.", endpoint);
stopReading.Cancel();
await clientToServer;
await Task.WhenAll(pendingRequests);
return 1;

async Task ForwardClientToServerAsync()
{
    try
    {
        await foreach (JsonRpcMessage message in local.MessageReader.ReadAllAsync(stopReading.Token))
        {
            if (message is JsonRpcRequest request)
            {
                Task send = SendRequestAsync(request);
                if (request.Method is RequestMethods.Initialize or RequestMethods.ServerDiscover)
                {
                    // The transport learns the session ID and protocol version from this exchange and needs
                    // them for every later message, so finish it before reading the next one.
                    await send;
                }
                else
                {
                    // Sending a request over HTTP completes only once its response has arrived. Don't wait for
                    // that here: the client may first need to answer an elicitation or cancel the request.
                    pendingRequests.RemoveAll(task => task.IsCompleted);
                    pendingRequests.Add(send);
                }
            }
            else
            {
                await SendNotificationOrResponseAsync(message);
            }
        }
    }
    catch (OperationCanceledException) when (stopReading.IsCancellationRequested)
    {
    }
}

async Task ForwardServerToClientAsync()
{
    try
    {
        await foreach (JsonRpcMessage message in remote.MessageReader.ReadAllAsync(shutdown.Token))
        {
            await local.SendMessageAsync(message, shutdown.Token);
        }
    }
    catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
    {
    }
    catch (Exception ex)
    {
        logger.LogError("Stopped receiving messages from the server: {Error}", ex.Message);
    }
}

async Task SendRequestAsync(JsonRpcRequest request)
{
    using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
    inFlight[request.Id] = cts;

    try
    {
        // The transport publishes the response to remote.MessageReader, so there is nothing to return here.
        await remote.SendMessageAsync(request, cts.Token);
    }
    catch (OperationCanceledException) when (cts.IsCancellationRequested)
    {
        // The client canceled the request or disconnected, so it doesn't expect a response.
    }
    catch (Exception ex)
    {
        // The request failed at the HTTP level, so the server's answer, if any, was not a JSON-RPC message the
        // transport could publish. Reply on its behalf; otherwise the client would wait forever.
        logger.LogError("Request '{Method}' failed: {Error}", request.Method, ex.Message);
        await TrySendErrorAsync(request.Id, ex);
    }
    finally
    {
        inFlight.TryRemove(request.Id, out _);
    }
}

async Task SendNotificationOrResponseAsync(JsonRpcMessage message)
{
    try
    {
        await remote.SendMessageAsync(message, shutdown.Token);
    }
    catch (Exception ex)
    {
        // Nobody waits for a reply to these messages, so logging is all that can be done.
        logger.LogError("Failed to forward a message to the server: {Error}", ex.Message);
    }

    // Servers don't respond to canceled requests, so stop waiting. Since the 2026-07-28 protocol revision,
    // closing the HTTP request is also what tells the server about the cancellation.
    if (message is JsonRpcNotification { Method: NotificationMethods.CancelledNotification } notification &&
        TryGetCanceledRequestId(notification, out RequestId id) &&
        inFlight.TryGetValue(id, out CancellationTokenSource? cts))
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The request completed in the meantime.
        }
    }
}

async Task TrySendErrorAsync(RequestId id, Exception exception)
{
    JsonRpcErrorDetail error = new()
    {
        Code = (int)((exception as McpProtocolException)?.ErrorCode ?? McpErrorCode.InternalError),
        Message = exception.Message,
    };

    if (exception is McpProtocolException && exception.Data.Count > 0)
    {
        // Preserve the error's data: clients use it, for example, to pick a supported protocol version.
        JsonObject data = [];
        foreach (System.Collections.DictionaryEntry entry in exception.Data)
        {
            data[entry.Key.ToString()!] = JsonSerializer.SerializeToNode(entry.Value);
        }

        error.Data = JsonSerializer.SerializeToElement(data);
    }

    try
    {
        await local.SendMessageAsync(new JsonRpcError { Id = id, Error = error });
    }
    catch (IOException ex)
    {
        logger.LogError("Failed to report an error to the client: {Error}", ex.Message);
    }
}

static bool TryGetCanceledRequestId(JsonRpcNotification notification, out RequestId id)
{
    try
    {
        CancelledNotificationParams? parameters =
            notification.Params.Deserialize<CancelledNotificationParams>(McpJsonUtilities.DefaultOptions);
        id = parameters?.RequestId ?? default;
        return parameters is not null;
    }
    catch (JsonException)
    {
        id = default;
        return false;
    }
}
