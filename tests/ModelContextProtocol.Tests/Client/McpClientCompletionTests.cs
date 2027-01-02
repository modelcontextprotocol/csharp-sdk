using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Tests.Utils;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace ModelContextProtocol.Tests.Client;

[Collection(nameof(DisableParallelization))]
public class McpClientCompletionTests(ITestOutputHelper testOutputHelper) : LoggedTest(testOutputHelper)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateAsync_TransportFaultWithClientTransportClosedException_WithoutDispose_DoesNotRaiseUnobservedTaskException(bool awaitCompletion)
    {
        var ct = TestContext.Current.CancellationToken;
        var markerException = new IOException("Simulated server process exit");
        var expectedDetails = new StdioClientCompletionDetails
        {
            ExitCode = 42,
            ProcessId = 1234,
            StandardErrorTail = ["process crashed"],
            Exception = markerException,
        };
        var transportClosedException = new ClientTransportClosedException(expectedDetails);

        var details = await AssertNoUnobservedTaskExceptionAsync(
            markerException,
            () => CreateAndFaultClientAsync(transportClosedException, awaitCompletion, ct),
            ct);

        if (awaitCompletion)
        {
            var stdioDetails = Assert.IsType<StdioClientCompletionDetails>(details);
            Assert.Same(expectedDetails, stdioDetails);
            Assert.Equal(42, stdioDetails.ExitCode);
            Assert.Equal(1234, stdioDetails.ProcessId);
            Assert.Equal(["process crashed"], stdioDetails.StandardErrorTail);
            Assert.Same(markerException, stdioDetails.Exception);
        }
        else
        {
            Assert.Null(details);
        }
    }

    [Fact]
    public async Task CreateAsync_TransportFaultWithRawException_WithoutDispose_DoesNotRaiseUnobservedTaskException()
    {
        var ct = TestContext.Current.CancellationToken;
        var markerException = new IOException("Simulated raw transport failure");

        var details = await AssertNoUnobservedTaskExceptionAsync(
            markerException,
            () => CreateAndFaultClientAsync(markerException, awaitCompletion: true, ct),
            ct);

        Assert.NotNull(details);
        Assert.Same(markerException, details.Exception);
    }

    [Fact]
    public async Task ResumeSessionAsync_TransportFault_WithoutDispose_DoesNotRaiseUnobservedTaskException()
    {
        var ct = TestContext.Current.CancellationToken;
        var markerException = new IOException("Simulated resumed session transport failure");
        var expectedDetails = new ClientCompletionDetails
        {
            Exception = markerException,
        };
        var transportClosedException = new ClientTransportClosedException(expectedDetails);

        var details = await AssertNoUnobservedTaskExceptionAsync(
            markerException,
            () => ResumeAndFaultClientAsync(transportClosedException, awaitCompletion: true, ct),
            ct);

        Assert.NotNull(details);
        Assert.Same(expectedDetails, details);
        Assert.Same(markerException, details.Exception);
    }

    [Fact]
    public async Task CreateAsync_TransportCanceled_WithoutDispose_DoesNotRaiseUnobservedTaskException()
    {
        var ct = TestContext.Current.CancellationToken;
        var markerException = new OperationCanceledException("Simulated transport cancellation");

        var details = await AssertNoUnobservedTaskExceptionAsync(
            markerException,
            () => CreateAndFaultClientAsync(markerException, awaitCompletion: true, ct),
            ct);

        Assert.NotNull(details);
        Assert.IsAssignableFrom<OperationCanceledException>(details.Exception);
    }

    [Fact]
    public async Task CreateAsync_TransportFault_WithDisposeAsync_PreservesCompletionDetails()
    {
        var ct = TestContext.Current.CancellationToken;
        var markerException = new IOException("Simulated server process exit");
        var expectedDetails = new StdioClientCompletionDetails
        {
            ExitCode = 137,
            ProcessId = 4242,
            StandardErrorTail = ["fatal error"],
            Exception = markerException,
        };
        var transportClosedException = new ClientTransportClosedException(expectedDetails);

        var details = await AssertNoUnobservedTaskExceptionAsync(
            markerException,
            () => CreateFaultAndDisposeClientAsync(transportClosedException, ct),
            ct);

        var stdioDetails = Assert.IsType<StdioClientCompletionDetails>(details);
        Assert.Same(expectedDetails, stdioDetails);
        Assert.Equal(137, stdioDetails.ExitCode);
        Assert.Equal(4242, stdioDetails.ProcessId);
        Assert.Equal(["fatal error"], stdioDetails.StandardErrorTail);
        Assert.Same(markerException, stdioDetails.Exception);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<(WeakReference TransportRef, ClientCompletionDetails? Details)> CreateAndFaultClientAsync(
        Exception transportException,
        bool awaitCompletion,
        CancellationToken cancellationToken)
    {
        var transport = new FaultableClientTransport();
        var client = await McpClient.CreateAsync(
            transport,
            loggerFactory: LoggerFactory,
            cancellationToken: cancellationToken);

        transport.Fault(transportException);

        ClientCompletionDetails? details = awaitCompletion
            ? await client.Completion.WaitAsync(TestConstants.DefaultTimeout, cancellationToken)
            : null;

        return (new WeakReference(transport), details);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<(WeakReference TransportRef, ClientCompletionDetails? Details)> ResumeAndFaultClientAsync(
        Exception transportException,
        bool awaitCompletion,
        CancellationToken cancellationToken)
    {
        var transport = new FaultableClientTransport();
        var resumeOptions = new ResumeClientSessionOptions
        {
            ServerCapabilities = new ServerCapabilities(),
            ServerInfo = new Implementation
            {
                Name = "FaultableServer",
                Version = "1.0.0",
            },
            NegotiatedProtocolVersion = McpProtocolVersions.November2025ProtocolVersion,
        };

        var client = await McpClient.ResumeSessionAsync(
            transport,
            resumeOptions,
            loggerFactory: LoggerFactory,
            cancellationToken: cancellationToken);

        transport.Fault(transportException);

        ClientCompletionDetails? details = awaitCompletion
            ? await client.Completion.WaitAsync(TestConstants.DefaultTimeout, cancellationToken)
            : null;

        return (new WeakReference(transport), details);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<(WeakReference TransportRef, ClientCompletionDetails? Details)> CreateFaultAndDisposeClientAsync(
        Exception transportException,
        CancellationToken cancellationToken)
    {
        var transport = new FaultableClientTransport();
        var client = await McpClient.CreateAsync(
            transport,
            loggerFactory: LoggerFactory,
            cancellationToken: cancellationToken);

        transport.Fault(transportException);

        await client.DisposeAsync();
        var details = await client.Completion.WaitAsync(TestConstants.DefaultTimeout, cancellationToken);

        return (new WeakReference(transport), details);
    }

    private static async Task<ClientCompletionDetails?> AssertNoUnobservedTaskExceptionAsync(
        Exception markerException,
        Func<Task<(WeakReference TransportRef, ClientCompletionDetails? Details)>> action,
        CancellationToken cancellationToken)
    {
        var unobservedExceptions = new ConcurrentQueue<Exception>();

        void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            if (ContainsException(e.Exception, markerException))
            {
                unobservedExceptions.Enqueue(e.Exception);
                e.SetObserved();
            }
        }

        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        try
        {
            var (transportRef, details) = await action();
            await ForceGcUntilCollectedAsync(transportRef, cancellationToken);
            Assert.Empty(unobservedExceptions);
            return details;
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        }
    }

    private static async Task ForceGcUntilCollectedAsync(WeakReference reference, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        while (reference.IsAlive && stopwatch.Elapsed < TestConstants.DefaultTimeout)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            if (reference.IsAlive)
            {
                await Task.Delay(10, cancellationToken);
            }
        }

        Assert.False(reference.IsAlive, "Expected the client and transport to be garbage-collected.");

        // Run one more GC + finalizer cycle after collection to ensure any TaskExceptionHolder
        // that became unreachable alongside the session has run its finalizer.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static bool ContainsException(Exception? exception, Exception target)
    {
        if (exception is null)
        {
            return false;
        }

        if (ReferenceEquals(exception, target))
        {
            return true;
        }

        if (exception is AggregateException aggregateException)
        {
            foreach (var inner in aggregateException.InnerExceptions)
            {
                if (ContainsException(inner, target))
                {
                    return true;
                }
            }

            return false;
        }

        return ContainsException(exception.InnerException, target);
    }

    private sealed class FaultableClientTransport : ITransport, IClientTransport
    {
        private readonly Channel<JsonRpcMessage> _channel = Channel.CreateUnbounded<JsonRpcMessage>();

        public string Name => nameof(FaultableClientTransport);

        public string? SessionId => null;

        public ChannelReader<JsonRpcMessage> MessageReader => _channel.Reader;

        public Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<ITransport>(this);

        public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
        {
            switch (message)
            {
                case JsonRpcRequest { Method: RequestMethods.ServerDiscover } discoverRequest:
                    _channel.Writer.TryWrite(new JsonRpcResponse
                    {
                        Id = discoverRequest.Id,
                        Result = JsonSerializer.SerializeToNode(new DiscoverResult
                        {
                            Capabilities = new ServerCapabilities(),
                            SupportedVersions = [McpProtocolVersions.July2026ProtocolVersion],
                            Meta = new JsonObject
                            {
                                [MetaKeys.ServerInfo] = JsonSerializer.SerializeToNode(new Implementation
                                {
                                    Name = "FaultableServer",
                                    Version = "1.0.0",
                                }, McpJsonUtilities.DefaultOptions),
                            },
                        }, McpJsonUtilities.DefaultOptions),
                    });
                    break;

                case JsonRpcRequest request:
                    _channel.Writer.TryWrite(new JsonRpcResponse
                    {
                        Id = request.Id,
                        Result = JsonSerializer.SerializeToNode(new InitializeResult
                        {
                            Capabilities = new ServerCapabilities(),
                            ProtocolVersion = McpProtocolVersions.November2025ProtocolVersion,
                            ServerInfo = new Implementation
                            {
                                Name = "FaultableServer",
                                Version = "1.0.0",
                            },
                        }, McpJsonUtilities.DefaultOptions),
                    });
                    break;
            }

            return Task.CompletedTask;
        }

        public void Fault(Exception exception) => _channel.Writer.TryComplete(exception);

        public ValueTask DisposeAsync()
        {
            _channel.Writer.TryComplete();
            return default;
        }
    }
}
