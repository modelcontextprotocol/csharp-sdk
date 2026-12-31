using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Tests.Utils;
using System.Net;
using System.Text;

namespace ModelContextProtocol.Tests.Transport;

/// <summary>
/// A Streamable HTTP server can answer a POST with a non-2xx status and still use a <c>text/event-stream</c> body,
/// as this SDK's server does for the SEP-2575 errors. The client reads the JSON-RPC error from the first event, but
/// only a bounded prefix of the body, and honors cancellation while doing so.
/// </summary>
public class HttpClientTransportEventStreamErrorTests(ITestOutputHelper testOutputHelper) : LoggedTest(testOutputHelper)
{
    private const string MissingCapabilityError =
        """{"jsonrpc":"2.0","id":1,"error":{"code":-32021,"message":"needs com.example/needed","data":{"requiredCapabilities":{"extensions":{"com.example/needed":{}}}}}}""";

    [Fact]
    public async Task StreamableHttp_ErrorStatusWithEventStreamError_SurfacesTypedProtocolException()
    {
        await using var session = await ConnectAsync(HttpTransportMode.StreamableHttp, _ => SseResponse(HttpStatusCode.BadRequest, $"event: message\ndata: {MissingCapabilityError}\n\n"));

        var exception = await Assert.ThrowsAsync<MissingRequiredClientCapabilityException>(() => SendRequestAsync(session, TestContext.Current.CancellationToken));

        Assert.Equal(McpErrorCode.MissingRequiredClientCapability, exception.ErrorCode);
        Assert.True(exception.RequiredCapabilities.Extensions?.ContainsKey("com.example/needed"));
    }

    [Theory]
    [InlineData(": comment\n\nevent: ping\ndata: {}\n\n")]
    // A server that supports resumability starts every stream with a priming event: an event ID and empty data.
    [InlineData("id: 0\ndata: \n\nid: 1\n")]
    public async Task StreamableHttp_ErrorStatusWithEventStreamError_SkipsEventsBeforeTheFirstMessage(string precedingEvents)
    {
        await using var session = await ConnectAsync(HttpTransportMode.StreamableHttp, _ => SseResponse(
            HttpStatusCode.BadRequest,
            $"{precedingEvents}event: message\ndata: {MissingCapabilityError}\n\n"));

        var exception = await Assert.ThrowsAsync<MissingRequiredClientCapabilityException>(() => SendRequestAsync(session, TestContext.Current.CancellationToken));

        Assert.Equal(McpErrorCode.MissingRequiredClientCapability, exception.ErrorCode);
    }

    [Fact]
    public async Task StreamableHttp_ErrorStatusWhoseFirstEventIsNotAnError_ThrowsHttpRequestExceptionWithBody()
    {
        // The first message is a notification, not the error response: the body is not treated as a JSON-RPC
        // error even though an error event follows it.
        const string notification = """{"jsonrpc":"2.0","method":"notifications/message","params":{"level":"info","data":"first"}}""";
        await using var session = await ConnectAsync(HttpTransportMode.StreamableHttp, _ => SseResponse(
            HttpStatusCode.BadRequest,
            $"event: message\ndata: {notification}\n\nevent: message\ndata: {MissingCapabilityError}\n\n"));

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => SendRequestAsync(session, TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.BadRequest, exception.Data["ModelContextProtocol.HttpStatusCode"]);
        Assert.Contains("notifications/message", exception.Message);
    }

    [Fact]
    public async Task StreamableHttp_ErrorStatusWithMalformedEventStream_ThrowsHttpRequestExceptionWithBody()
    {
        await using var session = await ConnectAsync(HttpTransportMode.StreamableHttp, _ => SseResponse(
            HttpStatusCode.BadRequest,
            "event: message\ndata: this is not json\n\n"));

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => SendRequestAsync(session, TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.BadRequest, exception.Data["ModelContextProtocol.HttpStatusCode"]);
        Assert.Contains("this is not json", exception.Message);
    }

    [Fact]
    public async Task StreamableHttp_ErrorStatusWithNeverEndingEventStream_StopsReadingAtTheCap()
    {
        using var body = new EndlessStream(Encoding.UTF8.GetBytes(": keep-alive\n"));
        await using var session = await ConnectAsync(HttpTransportMode.StreamableHttp, _ => SseResponse(HttpStatusCode.BadRequest, body));

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => SendRequestAsync(session, TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.BadRequest, exception.Data["ModelContextProtocol.HttpStatusCode"]);
        Assert.Contains("keep-alive", exception.Message);
        Assert.InRange(body.BytesRead, 1, 1024 * 1024);
    }

    [Fact]
    public async Task StreamableHttp_ErrorStatusWithStalledEventStream_HonorsCancellation()
    {
        using var body = new StalledStream();
        await using var session = await ConnectAsync(HttpTransportMode.StreamableHttp, _ => SseResponse(HttpStatusCode.BadRequest, body));

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var sendTask = SendRequestAsync(session, cts.Token);

        // Cancel only once the client is waiting on the body, so that it is the body read that observes the cancellation.
        await body.ReadStarted.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sendTask);
    }

    [Fact]
    public async Task StreamableHttp_ErrorStatusWithStalledEventStream_GivesUpAfterTheBodyReadTimeout()
    {
        // The caller's token never fires: the bounded body-read budget must end the read, not hang the request. The
        // budget (HttpResponseMessageExtensions.ErrorBodyReadTimeout) is a fixed 5 seconds, so this test takes that long.
        using var body = new StalledStream();
        await using var session = await ConnectAsync(HttpTransportMode.StreamableHttp, _ => SseResponse(HttpStatusCode.BadRequest, body));

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => SendRequestAsync(session, TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.BadRequest, exception.Data["ModelContextProtocol.HttpStatusCode"]);
    }

    [Fact]
    public async Task AutoDetect_BadRequestWithEventStreamError_AdoptsStreamableHttpAndSurfacesTypedException()
    {
        int getCount = 0;
        await using var session = await ConnectAsync(HttpTransportMode.AutoDetect, request =>
        {
            if (request.Method == HttpMethod.Get)
            {
                Interlocked.Increment(ref getCount);
                return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
            }

            return SseResponse(HttpStatusCode.BadRequest, $"event: message\ndata: {MissingCapabilityError}\n\n");
        });

        var exception = await Assert.ThrowsAsync<MissingRequiredClientCapabilityException>(() => SendRequestAsync(session, TestContext.Current.CancellationToken));

        Assert.Equal(McpErrorCode.MissingRequiredClientCapability, exception.ErrorCode);
        Assert.Equal(0, getCount);
    }

    private async Task<ITransport> ConnectAsync(HttpTransportMode mode, Func<HttpRequestMessage, HttpResponseMessage> handler)
    {
        var mockHttpHandler = new MockHttpHandler { RequestHandler = request => Task.FromResult(handler(request)) };
        var httpClient = new HttpClient(mockHttpHandler);
        var transport = new HttpClientTransport(
            new() { Endpoint = new Uri("http://localhost:8080/mcp"), TransportMode = mode },
            httpClient,
            LoggerFactory,
            ownsHttpClient: true);

        return await transport.ConnectAsync(TestContext.Current.CancellationToken);
    }

    private static Task SendRequestAsync(ITransport session, CancellationToken cancellationToken) =>
        session.SendMessageAsync(new JsonRpcRequest { Method = RequestMethods.ToolsCall, Id = new RequestId(1) }, cancellationToken);

    private static HttpResponseMessage SseResponse(HttpStatusCode statusCode, string body) =>
        SseResponse(statusCode, new MemoryStream(Encoding.UTF8.GetBytes(body)));

    private static HttpResponseMessage SseResponse(HttpStatusCode statusCode, Stream body)
    {
        var content = new StreamContent(body);
        content.Headers.ContentType = new("text/event-stream");
        return new HttpResponseMessage(statusCode) { Content = content };
    }

    /// <summary>A body that repeats the same bytes forever.</summary>
    private sealed class EndlessStream(byte[] pattern) : Stream
    {
        private long _position;

        public long BytesRead => Interlocked.Read(ref _position);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            for (int i = 0; i < count; i++)
            {
                buffer[offset + i] = pattern[(_position + i) % pattern.Length];
            }

            Interlocked.Add(ref _position, count);
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer, offset, count));

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A body that never produces any data.</summary>
    private sealed class StalledStream : Stream
    {
        private readonly TaskCompletionSource<bool> _readStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes when the first read starts waiting for data.</summary>
        public Task ReadStarted => _readStarted.Task;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            _readStarted.TrySetResult(true);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
