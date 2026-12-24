using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Tests.Utils;
using System.Diagnostics;
using System.Net;
using System.Text;

namespace ModelContextProtocol.Tests.Transport;

public class HttpClientTransportTests : LoggedTest
{
    private readonly HttpClientTransportOptions _transportOptions;

    public HttpClientTransportTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
        _transportOptions = new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost:8080"),
            ConnectionTimeout = TimeSpan.FromSeconds(2),
            Name = "Test Server",
            TransportMode = HttpTransportMode.Sse,
            AdditionalHeaders = new Dictionary<string, string>
            {
                ["test"] = "header"
            }
        };
    }

    [Fact]
    public void Constructor_Throws_For_Null_Options()
    {
        var exception = Assert.Throws<ArgumentNullException>(() => new HttpClientTransport(null!, LoggerFactory));
        Assert.Equal("transportOptions", exception.ParamName);
    }

    [Fact]
    public void Constructor_Throws_For_Null_HttpClient()
    {
        var exception = Assert.Throws<ArgumentNullException>(() => new HttpClientTransport(_transportOptions, httpClient: null!, LoggerFactory));
        Assert.Equal("httpClient", exception.ParamName);
    }

    [Fact]
    public async Task ConnectAsync_Should_Connect_Successfully()
    {
        using var mockHttpHandler = new MockHttpHandler();
        using var httpClient = new HttpClient(mockHttpHandler);
        await using var transport = new HttpClientTransport(_transportOptions, httpClient, LoggerFactory);

        bool firstCall = true;

        mockHttpHandler.RequestHandler = (request) =>
        {
            firstCall = false;
            return Task.FromResult(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent("event: endpoint\r\ndata: http://localhost\r\n\r\n")
            });
        };

        await using var session = await transport.ConnectAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(session);
        Assert.False(firstCall);
    }

    [Fact]
    public async Task ConnectAsync_Throws_Exception_On_Failure()
    {
        using var mockHttpHandler = new MockHttpHandler();
        using var httpClient = new HttpClient(mockHttpHandler);
        await using var transport = new HttpClientTransport(_transportOptions, httpClient, LoggerFactory);

        var retries = 0;
        mockHttpHandler.RequestHandler = (request) =>
        {
            retries++;
            throw new Exception("Test exception");
        };

        var exception = await Assert.ThrowsAsync<Exception>(() => transport.ConnectAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Test exception", exception.Message);
        Assert.Equal(1, retries);
    }

    [Fact]
    public async Task ConnectAsync_Throws_HttpRequestException_With_ResponseBody_On_ErrorStatusCode()
    {
        using var mockHttpHandler = new MockHttpHandler();
        using var httpClient = new HttpClient(mockHttpHandler);
        await using var transport = new HttpClientTransport(_transportOptions, httpClient, LoggerFactory);

        const string errorDetails = "Bad request: Invalid MCP protocol version";
        mockHttpHandler.RequestHandler = (request) =>
        {
            return Task.FromResult(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.BadRequest,
                ReasonPhrase = "Bad Request",
                Content = new StringContent(errorDetails)
            });
        };

        var httpException = await Assert.ThrowsAsync<HttpRequestException>(() => transport.ConnectAsync(TestContext.Current.CancellationToken));
        Assert.Contains(errorDetails, httpException.Message);
        Assert.Contains("400", httpException.Message);
#if NET
        Assert.Equal(HttpStatusCode.BadRequest, httpException.StatusCode);
#endif
    }

    [Fact]
    public async Task SendMessageAsync_Handles_Accepted_Response()
    {
        using var mockHttpHandler = new MockHttpHandler();
        using var httpClient = new HttpClient(mockHttpHandler);
        await using var transport = new HttpClientTransport(_transportOptions, httpClient, LoggerFactory);

        var firstCall = true;
        mockHttpHandler.RequestHandler = (request) =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsoluteUri == "http://localhost:8080/sseendpoint")
            {
                return Task.FromResult(new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent("accepted")
                });
            }
            else
            {
                if (!firstCall)
                    throw new IOException("Abort");
                else
                    firstCall = false;

                return Task.FromResult(new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent("event: endpoint\r\ndata: /sseendpoint\r\n\r\n")
                });
            }
        };

        await using var session = await transport.ConnectAsync(TestContext.Current.CancellationToken);
        await session.SendMessageAsync(new JsonRpcRequest { Method = RequestMethods.Initialize, Id = new RequestId(44) }, CancellationToken.None);
        Assert.True(true);
    }

    [Fact]
    public async Task SendMessageAsync_Disposes_Response_On_Success()
    {
        // Regression test for https://github.com/modelcontextprotocol/csharp-sdk/issues/1840
        // Every POST is sent with HttpCompletionOption.ResponseHeadersRead, so the underlying
        // connection only returns to the pool once the response is consumed or disposed. The
        // success path (an accepted response whose body is unused) previously did neither,
        // leaving cleanup nondeterministic and potentially stranding the connection.
        using var mockHttpHandler = new MockHttpHandler();
        using var httpClient = new HttpClient(mockHttpHandler);
        await using var transport = new HttpClientTransport(_transportOptions, httpClient, LoggerFactory);

        using var postContent = new DisposalTrackingContent("accepted");
        var firstCall = true;
        mockHttpHandler.RequestHandler = (request) =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsoluteUri == "http://localhost:8080/sseendpoint")
            {
                return Task.FromResult(new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.Accepted,
                    Content = postContent
                });
            }
            else
            {
                if (!firstCall)
                    throw new IOException("Abort");
                else
                    firstCall = false;

                return Task.FromResult(new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent("event: endpoint\r\ndata: /sseendpoint\r\n\r\n")
                });
            }
        };

        await using var session = await transport.ConnectAsync(TestContext.Current.CancellationToken);
        await session.SendMessageAsync(new JsonRpcRequest { Method = RequestMethods.Initialize, Id = new RequestId(44) }, TestContext.Current.CancellationToken);

        Assert.True(postContent.Disposed,
            "The POST response was not disposed after SendMessageAsync completed; " +
            "with HttpCompletionOption.ResponseHeadersRead this can strand the connection because cleanup is no longer deterministic.");
    }

    [Fact]
    public async Task StreamableHttp_NotificationWithEmptyAcceptedJsonResponse_DoesNotLogParseFailure()
    {
        var options = new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost:8080/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
        };

        using var mockHttpHandler = new MockHttpHandler();
        using var httpClient = new HttpClient(mockHttpHandler);
        await using var transport = new HttpClientTransport(options, httpClient, LoggerFactory);

        mockHttpHandler.RequestHandler = request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("http://localhost:8080/mcp", request.RequestUri?.AbsoluteUri);

            return Task.FromResult(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.Accepted,
                Content = new StringContent("", Encoding.UTF8, "application/json"),
            });
        };

        await using var session = await transport.ConnectAsync(TestContext.Current.CancellationToken);
        await session.SendMessageAsync(
            new JsonRpcNotification { Method = "notifications/initialized" },
            TestContext.Current.CancellationToken);

        Assert.DoesNotContain(MockLoggerProvider.LogMessages, log =>
            log.Message.Contains("transport message parsing failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SendMessageAsync_Throws_HttpRequestException_With_ResponseBody_On_ErrorStatusCode()
    {
        using var mockHttpHandler = new MockHttpHandler();
        using var httpClient = new HttpClient(mockHttpHandler);
        await using var transport = new HttpClientTransport(_transportOptions, httpClient, LoggerFactory);

        var firstCall = true;
        const string errorDetails = "Invalid JSON-RPC message format: missing 'id' field";

        mockHttpHandler.RequestHandler = (request) =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsoluteUri == "http://localhost:8080/sseendpoint")
            {
                return Task.FromResult(new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.BadRequest,
                    ReasonPhrase = "Bad Request",
                    Content = new StringContent(errorDetails)
                });
            }
            else
            {
                if (!firstCall)
                    throw new IOException("Abort");
                else
                    firstCall = false;

                return Task.FromResult(new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent("event: endpoint\r\ndata: /sseendpoint\r\n\r\n")
                });
            }
        };

        await using var session = await transport.ConnectAsync(TestContext.Current.CancellationToken);
        var httpException = await Assert.ThrowsAsync<HttpRequestException>(() =>
            session.SendMessageAsync(new JsonRpcRequest { Method = RequestMethods.Initialize, Id = new RequestId(44) }, CancellationToken.None));

        Assert.Contains(errorDetails, httpException.Message);
        Assert.Contains("400", httpException.Message);
#if NET
        Assert.Equal(HttpStatusCode.BadRequest, httpException.StatusCode);
#endif
    }

    [Fact]
    public async Task ReceiveMessagesAsync_Handles_Messages()
    {
        using var mockHttpHandler = new MockHttpHandler();
        using var httpClient = new HttpClient(mockHttpHandler);
        await using var transport = new HttpClientTransport(_transportOptions, httpClient, LoggerFactory);

        var callIndex = 0;
        mockHttpHandler.RequestHandler = (request) =>
        {
            callIndex++;

            if (callIndex == 1)
            {
                return Task.FromResult(new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent("event: endpoint\r\ndata: /sseendpoint\r\n\r\nevent: message\r\ndata: {\"jsonrpc\":\"2.0\", \"id\": \"44\", \"method\": \"test\", \"params\": null}\r\n\r\n")
                });
            }

            throw new IOException("Abort");
        };

        await using var session = await transport.ConnectAsync(TestContext.Current.CancellationToken);
        Assert.True(session.MessageReader.TryRead(out var message));
        Assert.NotNull(message);
        Assert.IsType<JsonRpcRequest>(message);
        Assert.Equal("44", ((JsonRpcRequest)message).Id.ToString());
    }

    [Fact]
    public async Task DisposeAsync_Should_Dispose_Resources()
    {
        using var mockHttpHandler = new MockHttpHandler();
        using var httpClient = new HttpClient(mockHttpHandler);
        mockHttpHandler.RequestHandler = request =>
        {
            return Task.FromResult(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent("event: endpoint\r\ndata: http://localhost\r\n\r\n")
            });
        };

        await using var transport = new HttpClientTransport(_transportOptions, httpClient, LoggerFactory);
        await using var session = await transport.ConnectAsync(TestContext.Current.CancellationToken);

        await session.DisposeAsync();

        var transportBase = Assert.IsAssignableFrom<TransportBase>(session);
        Assert.False(transportBase.IsConnected);
    }

    // Strict server mock used in Content-Type tests below.
    // Returns 200 only for bare "application/json", otherwise 415.
    private static Func<HttpRequestMessage, Task<HttpResponseMessage>> StrictJsonContentTypeHandler =>
        (request) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                var contentType = request.Content?.Headers.ContentType;
                if (contentType?.CharSet is not null)
                {
                    return Task.FromResult(new HttpResponseMessage
                    {
                        StatusCode = HttpStatusCode.UnsupportedMediaType,
                        Content = new StringContent("Content-Type must be 'application/json'"),
                    });
                }

                return Task.FromResult(new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent(
                        """{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-03-26","capabilities":{},"serverInfo":{"name":"Test","version":"1.0"}}}""",
                        Encoding.UTF8,
                        "application/json"),
                });
            }

            throw new IOException("Abort");
        };

    [Fact]
    public async Task SendMessageAsync_StrictServer_Returns200_WhenContentTypeIsApplicationJson()
    {
        // Regression test for https://github.com/modelcontextprotocol/csharp-sdk/issues/1527
        // SDK must send bare "application/json" — no charset parameter.
        var options = new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost:8080"),
            TransportMode = HttpTransportMode.StreamableHttp,
        };

        using var mockHttpHandler = new MockHttpHandler();
        using var httpClient = new HttpClient(mockHttpHandler);
        await using var transport = new HttpClientTransport(options, httpClient, LoggerFactory);
        mockHttpHandler.RequestHandler = StrictJsonContentTypeHandler;

        // Succeeds only if the SDK sends Content-Type: application/json (no charset)
        await using var session = await transport.ConnectAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(session);
    }

    [Fact]
    public async Task StreamableHttp_InitialGetSseConnection_DoesNotCountAgainstMaxReconnectionAttempts()
    {
        // Arrange: The initial GET SSE connection (with no Last-Event-ID) is the initial connection,
        // not a reconnection. It should not count against MaxReconnectionAttempts.
        // With MaxReconnectionAttempts=2, we expect 1 initial + 2 reconnection = 3 total GET requests.
        const int MaxReconnectionAttempts = 2;

        var getRequestCount = 0;
        var allGetRequestsDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var options = new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost:8080"),
            TransportMode = HttpTransportMode.StreamableHttp,
            MaxReconnectionAttempts = MaxReconnectionAttempts,
            DefaultReconnectionInterval = TimeSpan.FromMilliseconds(1),
        };

        using var mockHttpHandler = new MockHttpHandler();
        using var httpClient = new HttpClient(mockHttpHandler);
        await using var transport = new HttpClientTransport(options, httpClient, LoggerFactory);

        mockHttpHandler.RequestHandler = (request) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                // Return a successful initialize response with a session-id header.
                // This triggers ReceiveUnsolicitedMessagesAsync which starts the GET SSE stream.
                var response = new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent(
                        """{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-03-26","capabilities":{},"serverInfo":{"name":"TestServer","version":"1.0.0"}}}""",
                        Encoding.UTF8,
                        "application/json"),
                };
                response.Headers.Add("Mcp-Session-Id", "test-session");
                return Task.FromResult(response);
            }

            if (request.Method == HttpMethod.Get)
            {
                // Return 500 for all GET SSE requests to force the retry loop to exhaust all attempts.
                var count = Interlocked.Increment(ref getRequestCount);
                if (count == 1 + MaxReconnectionAttempts)
                {
                    allGetRequestsDone.TrySetResult(true);
                }
                return Task.FromResult(new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.InternalServerError,
                });
            }

            if (request.Method == HttpMethod.Delete)
            {
                return Task.FromResult(new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                });
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method}");
        };

        // Act - Connect and send the initialize request, which starts the background GET SSE task.
        await using var session = await transport.ConnectAsync(TestContext.Current.CancellationToken);
        await session.SendMessageAsync(
            new JsonRpcRequest { Method = RequestMethods.Initialize, Id = new RequestId(1) },
            TestContext.Current.CancellationToken);

        // Wait for all expected GET requests to be made before disposing.
        await allGetRequestsDone.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // Assert - Total GET requests = 1 initial connection + MaxReconnectionAttempts reconnections.
        Assert.Equal(1 + MaxReconnectionAttempts, getRequestCount);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(null)]
    public async Task StreamableHttp_NotificationStreamResumeFails_WaitsBetweenAttemptsAndStops(HttpStatusCode? resumeStatusCode)
    {
        const int MaxReconnectionAttempts = 3;

        var getTimestamps = new List<long>();
        var allResumesReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var extraResumeReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var options = CreateReconnectionOptions(MaxReconnectionAttempts, TimeSpan.FromMilliseconds(200));

        using var mockHttpHandler = new MockHttpHandler();
        using var httpClient = new HttpClient(mockHttpHandler);
        await using var transport = new HttpClientTransport(options, httpClient, LoggerFactory);

        mockHttpHandler.RequestHandler = async (request) =>
        {
            if (request.Method != HttpMethod.Get)
            {
                return CreateInitializeOrDeleteResponse(request);
            }

            // Complete asynchronously, as a real request does, so that a retry loop can't block the test.
            await Task.Yield();

            int count;
            lock (getTimestamps)
            {
                getTimestamps.Add(Stopwatch.GetTimestamp());
                count = getTimestamps.Count;
            }

            if (count == 1)
            {
                // The initial stream sends an event ID and ends, so every later GET is a resume.
                return CreateSseResponse("id: stream-1\ndata:\n\n");
            }

            if (count == 1 + MaxReconnectionAttempts)
            {
                allResumesReceived.TrySetResult(true);
            }
            else if (count > 1 + MaxReconnectionAttempts)
            {
                extraResumeReceived.TrySetResult(true);
            }

            return resumeStatusCode is { } statusCode
                ? new HttpResponseMessage(statusCode)
                : throw new HttpRequestException("Connection refused");
        };

        await using var session = await transport.ConnectAsync(TestContext.Current.CancellationToken);
        await session.SendMessageAsync(
            new JsonRpcRequest { Method = RequestMethods.Initialize, Id = new RequestId(1) },
            TestContext.Current.CancellationToken);

        await allResumesReceived.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);

        // Another resume would arrive one interval later. Wait for several.
        await Assert.ThrowsAsync<TimeoutException>(() =>
            extraResumeReceived.Task.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));

        AssertSpacedByReconnectionInterval(getTimestamps, options);
    }

    [Fact]
    public async Task StreamableHttp_RequestResumeFails_WaitsBetweenAttemptsAndThrows()
    {
        const int MaxReconnectionAttempts = 3;

        var resumeTimestamps = new List<long>();
        var options = CreateReconnectionOptions(MaxReconnectionAttempts, TimeSpan.FromMilliseconds(200));

        using var mockHttpHandler = new MockHttpHandler();
        using var httpClient = new HttpClient(mockHttpHandler);
        await using var transport = new HttpClientTransport(options, httpClient, LoggerFactory);

        mockHttpHandler.RequestHandler = (request) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                // The response stream sends an event ID and ends before the result.
                return Task.FromResult(CreateSseResponse("id: call-1\ndata:\n\n"));
            }

            if (request.Method == HttpMethod.Get)
            {
                resumeTimestamps.Add(Stopwatch.GetTimestamp());
                throw new HttpRequestException("Connection refused");
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        };

        await using var session = await transport.ConnectAsync(TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<McpException>(() => session.SendMessageAsync(
            new JsonRpcRequest { Method = RequestMethods.ToolsCall, Id = new RequestId(1) },
            TestContext.Current.CancellationToken));

        Assert.Equal(MaxReconnectionAttempts, resumeTimestamps.Count);
        AssertSpacedByReconnectionInterval(resumeTimestamps, options);
    }

    [Fact]
    public async Task StreamableHttp_NotificationStreamDropsAfterDeliveringEvents_KeepsReconnecting()
    {
        const int MaxReconnectionAttempts = 2;
        const int ExpectedStreams = 3 * (1 + MaxReconnectionAttempts);

        var getRequestCount = 0;
        var allStreamsOpened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var mockHttpHandler = new MockHttpHandler();
        using var httpClient = new HttpClient(mockHttpHandler);
        await using var transport = new HttpClientTransport(
            CreateReconnectionOptions(MaxReconnectionAttempts, TimeSpan.FromMilliseconds(1)), httpClient, LoggerFactory);

        mockHttpHandler.RequestHandler = async (request) =>
        {
            if (request.Method != HttpMethod.Get)
            {
                return CreateInitializeOrDeleteResponse(request);
            }

            await Task.Yield();

            var count = Interlocked.Increment(ref getRequestCount);
            if (count == ExpectedStreams)
            {
                allStreamsOpened.TrySetResult(true);
            }

            // Every stream delivers a new event and is then cut off by a network error.
            return CreateSseResponse(new DroppedStream(Encoding.UTF8.GetBytes($"id: event-{count}\ndata:\n\n")));
        };

        await using var session = await transport.ConnectAsync(TestContext.Current.CancellationToken);
        await session.SendMessageAsync(
            new JsonRpcRequest { Method = RequestMethods.Initialize, Id = new RequestId(1) },
            TestContext.Current.CancellationToken);

        await allStreamsOpened.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);
    }

    private static HttpClientTransportOptions CreateReconnectionOptions(int maxReconnectionAttempts, TimeSpan reconnectionInterval) => new()
    {
        Endpoint = new Uri("http://localhost:8080"),
        TransportMode = HttpTransportMode.StreamableHttp,
        MaxReconnectionAttempts = maxReconnectionAttempts,
        DefaultReconnectionInterval = reconnectionInterval,
    };

    private static HttpResponseMessage CreateInitializeOrDeleteResponse(HttpRequestMessage request)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        if (request.Method == HttpMethod.Post)
        {
            response.Content = new StringContent(
                """{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-11-25","capabilities":{},"serverInfo":{"name":"TestServer","version":"1.0.0"}}}""",
                Encoding.UTF8,
                "application/json");
            response.Headers.Add("Mcp-Session-Id", "test-session");
        }

        return response;
    }

    private static HttpResponseMessage CreateSseResponse(string events) =>
        CreateSseResponse(new MemoryStream(Encoding.UTF8.GetBytes(events)));

    private static HttpResponseMessage CreateSseResponse(Stream events)
    {
        var content = new StreamContent(events);
        content.Headers.ContentType = new("text/event-stream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static void AssertSpacedByReconnectionInterval(List<long> timestamps, HttpClientTransportOptions options)
    {
        // Allow for timers that fire slightly early.
        var minimumSeconds = options.DefaultReconnectionInterval.TotalSeconds * 0.8;
        for (int i = 1; i < timestamps.Count; i++)
        {
            var elapsedSeconds = (double)(timestamps[i] - timestamps[i - 1]) / Stopwatch.Frequency;
            Assert.True(elapsedSeconds >= minimumSeconds, $"Request {i + 1} was sent {elapsedSeconds:0.000}s after the previous one.");
        }
    }

    /// <summary>A stream that fails with a network error, instead of ending, once its content has been read.</summary>
    private sealed class DroppedStream(byte[] content) : MemoryStream(content)
    {
        public override int Read(byte[] buffer, int offset, int count) => ThrowAtEnd(base.Read(buffer, offset, count));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer, offset, count));

#if NET
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(ThrowAtEnd(base.Read(buffer.Span)));
#endif

        private static int ThrowAtEnd(int bytesRead) => bytesRead > 0 ? bytesRead : throw new IOException("Connection reset");
    }

    [Fact]
    public async Task StreamableHttp_DisablingStandaloneGetStream_DoesNotOpenGetSseAfterInitialize()
    {
        var getRequestReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var options = new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost:8080"),
            TransportMode = HttpTransportMode.StreamableHttp,
            EnableStandaloneGetStream = false,
        };

        using var mockHttpHandler = new MockHttpHandler();
        using var httpClient = new HttpClient(mockHttpHandler);
        await using var transport = new HttpClientTransport(options, httpClient, LoggerFactory);

        mockHttpHandler.RequestHandler = (request) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                var response = new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent(
                        """{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-11-25","capabilities":{},"serverInfo":{"name":"TestServer","version":"1.0.0"}}}""",
                        Encoding.UTF8,
                        "application/json"),
                };
                response.Headers.Add("Mcp-Session-Id", "test-session");
                return Task.FromResult(response);
            }

            if (request.Method == HttpMethod.Get)
            {
                getRequestReceived.TrySetResult(true);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        };

        await using var session = await transport.ConnectAsync(TestContext.Current.CancellationToken);
        await session.SendMessageAsync(
            new JsonRpcRequest { Method = RequestMethods.Initialize, Id = new RequestId(1) },
            TestContext.Current.CancellationToken);

        Assert.False(getRequestReceived.Task.IsCompleted);
    }

    [Fact]
    public async Task StreamableHttp_DisablingStandaloneGetStream_DoesNotOpenGetSseForKnownSessionId()
    {
        var getRequestReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var options = new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost:8080"),
            TransportMode = HttpTransportMode.StreamableHttp,
            KnownSessionId = "test-session",
            EnableStandaloneGetStream = false,
        };

        using var mockHttpHandler = new MockHttpHandler();
        using var httpClient = new HttpClient(mockHttpHandler);
        await using var transport = new HttpClientTransport(options, httpClient, LoggerFactory);

        mockHttpHandler.RequestHandler = (request) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                getRequestReceived.TrySetResult(true);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        };

        await using var session = await transport.ConnectAsync(TestContext.Current.CancellationToken);

        Assert.False(getRequestReceived.Task.IsCompleted);
    }

    [Fact]
    public async Task AutoDetect_DisablingStandaloneGetStream_DisposeCompletesWithHttpDetails()
    {
        var options = new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost:8080"),
            TransportMode = HttpTransportMode.AutoDetect,
            EnableStandaloneGetStream = false,
        };

        using var mockHttpHandler = new MockHttpHandler();
        using var httpClient = new HttpClient(mockHttpHandler);
        await using var transport = new HttpClientTransport(options, httpClient, LoggerFactory);

        mockHttpHandler.RequestHandler = (request) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                var response = new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent(
                        """{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-11-25","capabilities":{},"serverInfo":{"name":"TestServer","version":"1.0.0"}}}""",
                        Encoding.UTF8,
                        "application/json"),
                };
                response.Headers.Add("Mcp-Session-Id", "test-session");
                return Task.FromResult(response);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        };

        await using var session = await transport.ConnectAsync(TestContext.Current.CancellationToken);
        await session.SendMessageAsync(
            new JsonRpcRequest { Method = RequestMethods.Initialize, Id = new RequestId(1) },
            TestContext.Current.CancellationToken).WaitAsync(
                TestConstants.DefaultTimeout,
                TestContext.Current.CancellationToken);
        Assert.True(session.MessageReader.TryRead(out var initializeResponse));
        Assert.IsType<JsonRpcResponse>(initializeResponse);

        await session.DisposeAsync().AsTask().WaitAsync(
            TestConstants.DefaultTimeout,
            TestContext.Current.CancellationToken);

        Assert.True(session.MessageReader.Completion.IsCompleted);
        var exception = await Assert.ThrowsAsync<ClientTransportClosedException>(
            async () => await session.MessageReader.Completion);
        Assert.IsType<HttpClientCompletionDetails>(exception.Details);
    }

    [Fact]
    public async Task StreamableHttp_DisablingStandaloneGetStream_StillProcessesPostSseResponses()
    {
        var options = new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost:8080"),
            TransportMode = HttpTransportMode.StreamableHttp,
            EnableStandaloneGetStream = false,
        };

        using var mockHttpHandler = new MockHttpHandler();
        using var httpClient = new HttpClient(mockHttpHandler);
        await using var transport = new HttpClientTransport(options, httpClient, LoggerFactory);

        mockHttpHandler.RequestHandler = (request) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                var response = new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent(
                        "event: message\r\n" +
                        """data: {"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-11-25","capabilities":{},"serverInfo":{"name":"TestServer","version":"1.0.0"}}}""" +
                        "\r\n\r\n",
                        Encoding.UTF8,
                        "text/event-stream"),
                };
                response.Headers.Add("Mcp-Session-Id", "test-session");
                return Task.FromResult(response);
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method}");
        };

        await using var session = await transport.ConnectAsync(TestContext.Current.CancellationToken);
        await session.SendMessageAsync(
            new JsonRpcRequest { Method = RequestMethods.Initialize, Id = new RequestId(1) },
            TestContext.Current.CancellationToken);

        Assert.Equal("test-session", session.SessionId);
    }

    private sealed class DisposalTrackingContent(string content) : StringContent(content)
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
