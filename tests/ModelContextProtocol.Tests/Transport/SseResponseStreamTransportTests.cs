using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ModelContextProtocol.Tests.Utils;
using System.IO.Pipelines;
using System.Text;

namespace ModelContextProtocol.Tests.Transport;

public class SseResponseStreamTransportTests(ITestOutputHelper testOutputHelper) : LoggedTest(testOutputHelper)
{
    [Fact]
    public async Task Can_Customize_MessageEndpoint()
    {
        var responsePipe = new Pipe();

        await using var transport = new SseResponseStreamTransport(responsePipe.Writer.AsStream(), "/my-message-endpoint");
        var transportRunTask = transport.RunAsync(TestContext.Current.CancellationToken);

        using var responseStreamReader = new StreamReader(responsePipe.Reader.AsStream());
        var firstLine = await responseStreamReader.ReadLineAsync(
#if NET
            TestContext.Current.CancellationToken
#endif
        );
        Assert.Equal("event: endpoint", firstLine);

        var secondLine = await responseStreamReader.ReadLineAsync(
#if NET
            TestContext.Current.CancellationToken
#endif
        );
        Assert.Equal("data: /my-message-endpoint", secondLine);

        responsePipe.Reader.Complete();
        responsePipe.Writer.Complete();
    }

    [Fact]
    public async Task SendMessageAsync_AfterCancelledWrite_DoesNotRepeatPreviousEvent()
    {
        using var stream = new CancelledFlushStream();
        await using var transport = new SseResponseStreamTransport(stream, messageEndpoint: null);

        using var cts = new CancellationTokenSource();
        stream.OnFlush = cts.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            transport.SendMessageAsync(new JsonRpcNotification { Method = "first" }, cts.Token));

        stream.OnFlush = null;
        await transport.SendMessageAsync(
            new JsonRpcNotification { Method = "second" },
            TestContext.Current.CancellationToken);

        var output = Encoding.UTF8.GetString(stream.ToArray());
        Assert.Equal(
            "event: message\ndata: {\"method\":\"first\",\"jsonrpc\":\"2.0\"}\n\n" +
            "event: message\ndata: {\"method\":\"second\",\"jsonrpc\":\"2.0\"}\n\n",
            output);
    }

    private sealed class CancelledFlushStream : MemoryStream
    {
        public Action? OnFlush { get; set; }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            OnFlush?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            return base.FlushAsync(cancellationToken);
        }
    }
}
