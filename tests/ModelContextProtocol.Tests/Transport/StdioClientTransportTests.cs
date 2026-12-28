using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Tests.Utils;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ModelContextProtocol.Tests.Transport;

public class StdioClientTransportTests(ITestOutputHelper testOutputHelper) : LoggedTest(testOutputHelper)
{
    public static bool IsStdErrCallbackSupported => !PlatformDetection.IsMonoRuntime;
    public static bool IsUnixWithStdErrCallbackSupported => !PlatformDetection.IsWindows && IsStdErrCallbackSupported;

    [Fact]
    public async Task DisposeAsync_ClosesServerStandardInputForGracefulExit()
    {
        string testServerExecutable = Path.Combine(AppContext.BaseDirectory, "TestServer.exe");
        string testServerDll = Path.Combine(AppContext.BaseDirectory, "TestServer.dll");

        StdioClientTransport transport = new(new()
        {
            Name = "TestServer",
            Command = (PlatformDetection.IsMonoRuntime, PlatformDetection.IsWindows) switch
            {
                (true, _) => "mono",
                (_, true) => testServerExecutable,
                _ => "dotnet",
            },
            Arguments = (PlatformDetection.IsMonoRuntime, PlatformDetection.IsWindows) switch
            {
                (true, _) => [testServerExecutable],
                (_, true) => [],
                _ => [testServerDll],
            },
            ShutdownTimeout = TestConstants.DefaultTimeout,
        }, LoggerFactory);

        await using ITransport session = await transport.ConnectAsync(TestContext.Current.CancellationToken);

        // Complete initialization so the shutdown budget does not include process startup.
        var initializeRequest = new JsonRpcRequest
        {
            Id = new RequestId(1),
            Method = RequestMethods.Initialize,
            Params = JsonSerializer.SerializeToNode(new InitializeRequestParams
            {
                ProtocolVersion = McpProtocolVersions.November2025ProtocolVersion,
                Capabilities = new ClientCapabilities(),
                ClientInfo = new Implementation { Name = "test-client", Version = "1.0.0" },
            }, McpJsonUtilities.DefaultOptions),
        };
        await session.SendMessageAsync(initializeRequest, TestContext.Current.CancellationToken);
        var response = await session.MessageReader.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(
            TestConstants.DefaultTimeout,
            TestContext.Current.CancellationToken);
        Assert.Equal(initializeRequest.Id, Assert.IsType<JsonRpcResponse>(response).Id);
        await session.SendMessageAsync(
            new JsonRpcNotification { Method = NotificationMethods.InitializedNotification },
            TestContext.Current.CancellationToken);

        await session.DisposeAsync();

        var exception = await Assert.ThrowsAsync<ClientTransportClosedException>(
            async () => await session.MessageReader.Completion);
        var completionDetails = Assert.IsType<StdioClientCompletionDetails>(exception.Details);
        // A zero exit code proves the server observed stdin EOF and exited on its own
        // instead of being terminated after ShutdownTimeout.
        Assert.Equal(0, completionDetails.ExitCode);
    }

    [Fact]
    public async Task ConnectAsync_DoesNotLogEnvironmentVariablesAtTrace()
    {
        string secretName = $"MCP_TEST_SECRET_{Guid.NewGuid():N}";
        string secretValue = $"secret-{Guid.NewGuid():N}";

        using var loggerFactory = Microsoft.Extensions.Logging.LoggerFactory.Create(builder =>
        {
            builder.AddProvider(MockLoggerProvider);
            builder.SetMinimumLevel(LogLevel.Trace);
        });

        StdioClientTransport transport = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ?
            new(new()
            {
                Command = "cmd.exe",
                Arguments = ["/c", "exit /b 0"],
                EnvironmentVariables = new Dictionary<string, string?> { [secretName] = secretValue },
            }, loggerFactory) :
            new(new()
            {
                Command = "sh",
                Arguments = ["-c", "exit 0"],
                EnvironmentVariables = new Dictionary<string, string?> { [secretName] = secretValue },
            }, loggerFactory);

        await using var _ = await transport.ConnectAsync(TestContext.Current.CancellationToken);

        Assert.Contains(MockLoggerProvider.LogMessages, log =>
            log.LogLevel == LogLevel.Trace &&
            log.Message.Contains("starting server process", StringComparison.Ordinal));
        Assert.DoesNotContain(MockLoggerProvider.LogMessages, log =>
            log.Message.Contains(secretName, StringComparison.Ordinal) ||
            log.Message.Contains(secretValue, StringComparison.Ordinal));
    }

    [Fact]
    public async Task CreateAsync_ValidProcessInvalidServer_Throws()
    {
        string id = Guid.NewGuid().ToString("N");

        StdioClientTransport transport = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ?
            new(new() { Command = "cmd", Arguments = ["/c", $"echo {id} >&2 & exit /b 1"] }, LoggerFactory) :
            new(new() { Command = "sh", Arguments = ["-c", $"echo {id} >&2; exit 1"] }, LoggerFactory);

        await Assert.ThrowsAnyAsync<IOException>(() => McpClient.CreateAsync(transport, loggerFactory: LoggerFactory, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact(Skip= "Platform not supported by this test.", SkipUnless = nameof(IsStdErrCallbackSupported))]
    public async Task CreateAsync_ValidProcessInvalidServer_StdErrCallbackInvoked()
    {
        string id = Guid.NewGuid().ToString("N");

        int count = 0;
        StringBuilder sb = new();
        Action<string> stdErrCallback = line =>
        {
            Assert.NotNull(line);
            lock (sb)
            {
                sb.AppendLine(line);
                count++;
            }
        };

        StdioClientTransport transport = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ?
            new(new() { Command = "cmd", Arguments = ["/c", $"echo {id} >&2 & exit /b 1"], StandardErrorLines = stdErrCallback }, LoggerFactory) :
            new(new() { Command = "sh", Arguments = ["-c", $"echo {id} >&2; exit 1"], StandardErrorLines = stdErrCallback }, LoggerFactory);

        await Assert.ThrowsAnyAsync<IOException>(() => McpClient.CreateAsync(transport, loggerFactory: LoggerFactory, cancellationToken: TestContext.Current.CancellationToken));

        // The stderr reading thread may not have delivered the callback yet
        // after the IOException is thrown. Poll briefly for it to arrive.
        var deadline = DateTime.UtcNow + TestConstants.DefaultTimeout;
        while (Volatile.Read(ref count) == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        Assert.InRange(count, 1, int.MaxValue);
        Assert.Contains(id, sb.ToString());
    }

    [Fact(Skip = "Platform not supported by this test.", SkipUnless = nameof(IsStdErrCallbackSupported))]
    public async Task CreateAsync_StdErrCallbackThrows_DoesNotCrashProcess()
    {
        StdioClientTransport transport = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ?
            new(new() { Command = "cmd", Arguments = ["/c", "echo fail >&2 & exit /b 1"], StandardErrorLines = _ => throw new InvalidOperationException("boom") }, LoggerFactory) :
            new(new() { Command = "sh", Arguments = ["-c", "echo fail >&2; exit 1"], StandardErrorLines = _ => throw new InvalidOperationException("boom") }, LoggerFactory);

        // Should throw IOException for the failed server, not crash the host process.
        await Assert.ThrowsAnyAsync<IOException>(() => McpClient.CreateAsync(transport, loggerFactory: LoggerFactory, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory(Skip = "Platform not supported by this test.", SkipUnless = nameof(IsStdErrCallbackSupported))]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendMessageAsync_FailsWhileServerRuns_ThrowsPromptly(bool infiniteShutdownTimeout)
    {
        // The server reads its stdin until it closes, so it is still running when the send fails. The send fails
        // while serializing (NaN is not valid JSON), not because the server exited, so it must not wait for an
        // exit, however long the shutdown timeout.
        StdioClientTransport transport = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ?
            new(new() { Command = "cmd", Arguments = ["/c", "set /p line="], ShutdownTimeout = ShutdownTimeout() }, LoggerFactory) :
            new(new() { Command = "sh", Arguments = ["-c", "read line"], ShutdownTimeout = ShutdownTimeout() }, LoggerFactory);

        await using ITransport session = await transport.ConnectAsync(TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAnyAsync<IOException>(() => session.SendMessageAsync(
            new JsonRpcNotification { Method = NotificationMethods.InitializedNotification, Params = JsonValue.Create(double.NaN) },
            TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Equal("Failed to send message.", exception.Message);

        TimeSpan ShutdownTimeout() => infiniteShutdownTimeout ? Timeout.InfiniteTimeSpan : TestConstants.DefaultTimeout;
    }

    [Fact(Skip = "Platform not supported by this test.", SkipUnless = nameof(IsStdErrCallbackSupported))]
    public async Task SendMessageAsync_AfterDispose_FailsWithoutReportingAnExit()
    {
        // The server exits with code 3 once its stdin closes. Disposing closes stdin, so that exit is the client's
        // shutdown, not a failure to report: a send that starts afterwards fails because the input is closed.
        string id = Guid.NewGuid().ToString("N");
        var stdErrReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<string> stdErrCallback = line =>
        {
            if (line.Contains(id))
            {
                stdErrReceived.TrySetResult(true);
            }
        };

        StdioClientTransport transport = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ?
            new(new() { Command = "cmd", Arguments = ["/c", $"echo {id} >&2 & set /p line= & exit /b 3"], ShutdownTimeout = TestConstants.DefaultTimeout, StandardErrorLines = stdErrCallback }, LoggerFactory) :
            new(new() { Command = "sh", Arguments = ["-c", $"echo {id} >&2; read line; exit 3"], ShutdownTimeout = TestConstants.DefaultTimeout, StandardErrorLines = stdErrCallback }, LoggerFactory);

        ITransport session = await transport.ConnectAsync(TestContext.Current.CancellationToken);
        await stdErrReceived.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);
        await session.DisposeAsync();

        var exception = await Assert.ThrowsAnyAsync<IOException>(() => session.SendMessageAsync(
            new JsonRpcNotification { Method = NotificationMethods.InitializedNotification },
            TestContext.Current.CancellationToken));
        Assert.Equal("Failed to send message.", exception.Message);
        Assert.Equal("The server's input has been closed.", exception.InnerException?.Message);
    }

    [Theory(Skip = "Platform not supported by this test.", SkipUnless = nameof(IsUnixWithStdErrCallbackSupported))]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task SendMessageAsync_ServerExitedButItsChildHoldsOutput_ThrowsWithExitDetails(bool disposeFirst, bool infiniteShutdownTimeout)
    {
        // The server exits with code 3, but a child it started in the background keeps its stdout and stderr open,
        // so the transport never reads the end of the server's output. A send after the exit must still report it,
        // both before anything disposes the transport and after the client has disposed it, and however long the
        // shutdown timeout. With an infinite one the child lets go of stderr, which the dispose waits for. The child
        // reports in itself, once it no longer holds the server's stdin: while it does, a send still succeeds.
        string childStdErr = infiniteShutdownTimeout ? "2>/dev/null" : "";
        string id = Guid.NewGuid().ToString("N");
        int serverId = 0;
        int childId = 0;
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        StdioClientTransport transport = new(new()
        {
            Command = "sh",
            Arguments = ["-c", $"echo {id} >&2; SERVER=$$ sh -c 'echo started $SERVER $$ >&2; exec sleep 60 {childStdErr}' </dev/null & exit 3"],
            ShutdownTimeout = infiniteShutdownTimeout ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(500),
            StandardErrorLines = line =>
            {
                string[] parts = line.Split(' ');
                if (parts.Length == 3 && parts[0] == "started" && int.TryParse(parts[1], out int server) && int.TryParse(parts[2], out int child))
                {
                    serverId = server;
                    childId = child;
                    started.TrySetResult(true);
                }
            },
        }, LoggerFactory);

        try
        {
            await using ITransport session = await transport.ConnectAsync(TestContext.Current.CancellationToken);
            await started.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);

            // Wait until the server has exited and been reaped, so the send cannot reach a server still running.
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken))
            {
                timeout.CancelAfter(TestConstants.DefaultTimeout);
                while (IsRunning(serverId))
                {
                    await Task.Delay(10, timeout.Token);
                }
            }

            if (disposeFirst)
            {
                await session.DisposeAsync();
            }

            var exception = await Assert.ThrowsAnyAsync<IOException>(() => session.SendMessageAsync(
                new JsonRpcNotification { Method = NotificationMethods.InitializedNotification },
                TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.StartsWith("MCP server process exited unexpectedly (exit code: 3)", exception.Message);
            Assert.Contains(id, exception.Message);
        }
        finally
        {
            KillIfRunning(childId);
        }

        static bool IsRunning(int processId)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                return !process.HasExited;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }
    }

    [Fact(Skip = "Platform not supported by this test.", SkipUnless = nameof(IsUnixWithStdErrCallbackSupported))]
    public async Task SendMessageAsync_BlockedOnPipeAnotherProcessHolds_FailsWhenServerExits()
    {
        // An orphaned child keeps the server's stdin open and reads nothing, so a large send blocks on the full pipe.
        // The server then exits by itself. The shutdown that follows must cancel the blocked send rather than wait
        // the long shutdown timeout for it, and both that send and a later one must report the exit. The server
        // hands its stdin over as fd 3 because dash, /bin/sh on Debian and Ubuntu, gives a background job
        // /dev/null for stdin even when the job redirects it from fd 0.
        int orphanId = 0;
        var orphanStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        StdioClientTransport transport = new(new()
        {
            Command = "sh",
            Arguments = ["-c", "exec 3<&0; (sh -c 'echo orphan $$ >&2; exec sleep 60 >/dev/null 2>&1' <&3 3<&- &); sleep 1; exit 3"],
            ShutdownTimeout = TimeSpan.FromSeconds(30),
            StandardErrorLines = line =>
            {
                if (line.StartsWith("orphan ", StringComparison.Ordinal) && int.TryParse(line.Substring("orphan ".Length), out int id))
                {
                    orphanId = id;
                    orphanStarted.TrySetResult(true);
                }
            },
        }, LoggerFactory);

        try
        {
            await using ITransport session = await transport.ConnectAsync(TestContext.Current.CancellationToken);
            await orphanStarted.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);

            Task blockedSend = session.SendMessageAsync(
                new JsonRpcNotification { Method = NotificationMethods.InitializedNotification, Params = JsonValue.Create(new string('x', 4 * 1024 * 1024)) },
                TestContext.Current.CancellationToken);
            Assert.False(blockedSend.IsCompleted);

            var exception = await Assert.ThrowsAnyAsync<IOException>(() => blockedSend.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.Contains("(exit code: 3)", exception.Message);
            Assert.Equal("Failed to send message.", exception.InnerException?.Message);

            exception = await Assert.ThrowsAnyAsync<IOException>(() => session.SendMessageAsync(
                new JsonRpcNotification { Method = NotificationMethods.InitializedNotification },
                TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.Contains("(exit code: 3)", exception.Message);
            Assert.Equal("The server's input has been closed.", exception.InnerException?.InnerException?.Message);
        }
        finally
        {
            KillIfRunning(orphanId);
        }
    }

    [Fact(Skip = "Platform not supported by this test.", SkipUnless = nameof(IsUnixWithStdErrCallbackSupported))]
    public async Task SendMessageAsync_CancelledWhileBlocked_ThrowsWithCallersToken()
    {
        // The server never reads its stdin, so a large send blocks on the full pipe until the caller cancels it.
        StdioClientTransport transport = new(new() { Command = "sleep", Arguments = ["60"], ShutdownTimeout = TimeSpan.FromMilliseconds(500) }, LoggerFactory);
        await using ITransport session = await transport.ConnectAsync(TestContext.Current.CancellationToken);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Task blockedSend = session.SendMessageAsync(
            new JsonRpcNotification { Method = NotificationMethods.InitializedNotification, Params = JsonValue.Create(new string('x', 4 * 1024 * 1024)) },
            cts.Token);
        Assert.False(blockedSend.IsCompleted);
        cts.Cancel();

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blockedSend.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Equal(cts.Token, exception.CancellationToken);
    }

    private static void KillIfRunning(int processId)
    {
        if (processId != 0)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                process.Kill();
            }
            catch
            {
            }
        }
    }

    [Fact(Skip = "Platform not supported by this test.", SkipUnless = nameof(IsUnixWithStdErrCallbackSupported))]
    public async Task ConnectSendAndDispose_ServerExitsImmediately_CompletesWithExitDetails()
    {
        // A server that exits at once makes the transport close the server's stdin while the first send
        // may still be writing to it. On Unix, closing the pipe at that moment could hang the send forever,
        // and a send that failed before the exit was observed reported a bare "Failed to send message.".
        // Both races are narrow, so run many short sessions in parallel. A slow machine stops starting sessions
        // after a while and runs fewer of them, so only a session that hangs exceeds the timeout. Thousands of
        // sessions would flood the test output, so this test does not log.
        const int WorkerCount = 16;
        const int SessionsPerWorker = 200;
        TimeSpan startSessionsFor = TimeSpan.FromSeconds(20);
        string id = Guid.NewGuid().ToString("N");

        StdioClientTransport transport = new(new()
        {
            Command = "sh",
            Arguments = ["-c", $"echo {id} >&2; exit 3"],
            ShutdownTimeout = TestConstants.DefaultTimeout,
        });

        int sendFailuresWithoutExitDetails = 0;
        var stopwatch = Stopwatch.StartNew();
        Task[] workers = Enumerable.Range(0, WorkerCount).Select(_ => Task.Run(async () =>
        {
            for (int i = 0; i < SessionsPerWorker && stopwatch.Elapsed < startSessionsFor; i++)
            {
                await using ITransport session = await transport.ConnectAsync(TestContext.Current.CancellationToken);
                try
                {
                    await session.SendMessageAsync(
                        new JsonRpcNotification { Method = NotificationMethods.InitializedNotification },
                        TestContext.Current.CancellationToken);
                }
                catch (IOException ex)
                {
                    if (!ex.Message.Contains(id))
                    {
                        Interlocked.Increment(ref sendFailuresWithoutExitDetails);
                    }
                }
            }
        }, TestContext.Current.CancellationToken)).ToArray();

        try
        {
            await Task.WhenAll(workers).WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);
        }
        catch (TimeoutException)
        {
            Assert.Fail($"{workers.Count(w => !w.IsCompleted)} of {WorkerCount} workers did not complete.");
        }

        Assert.Equal(0, sendFailuresWithoutExitDetails);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("argument with spaces")]
    [InlineData("&")]
    [InlineData("|")]
    [InlineData(">")]
    [InlineData("<")]
    [InlineData("^")]
    [InlineData(" & ")]
    [InlineData(" | ")]
    [InlineData(" > ")]
    [InlineData(" < ")]
    [InlineData(" ^ ")]
    [InlineData("& ")]
    [InlineData("| ")]
    [InlineData("> ")]
    [InlineData("< ")]
    [InlineData("^ ")]
    [InlineData(" &")]
    [InlineData(" |")]
    [InlineData(" >")]
    [InlineData(" <")]
    [InlineData(" ^")]
    [InlineData("^&<>|")]
    [InlineData("^&<>| ")]
    [InlineData(" ^&<>|")]
    [InlineData("\t^&<>")]
    [InlineData("^&\t<>")]
    [InlineData("ls /tmp | grep foo.txt > /dev/null")]
    [InlineData("let rec Y f x = f (Y f) x")]
    [InlineData("value with \"quotes\" and spaces")]
    [InlineData("C:\\Program Files\\Test App\\app.dll")]
    [InlineData("C:\\EndsWithBackslash\\")]
    [InlineData("--already-looks-like-flag")]
    [InlineData("-starts-with-dash")]
    [InlineData("name=value=another")]
    [InlineData("$(echo injected)")]
    [InlineData("value-with-\"quotes\"-and-\\backslashes\\")]
    [InlineData("http://localhost:1234/callback?foo=1&bar=2")]
    public async Task EscapesCliArgumentsCorrectly(string? cliArgumentValue)
    {
        if (PlatformDetection.IsMonoRuntime && cliArgumentValue?.EndsWith("\\") is true)
        {
            Assert.Skip("mono runtime does not handle arguments ending with backslash correctly.");
        }

        const string OutputPrefix = "CLI_ARG:";
        var capturedArgument = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        string cliArgument = $"--cli-arg={cliArgumentValue}";
        string testServerExecutable = Path.Combine(AppContext.BaseDirectory, "TestServer.exe");
        string testServerDll = Path.Combine(AppContext.BaseDirectory, "TestServer.dll");

        StdioClientTransportOptions options = new()
        {
            Name = "TestServer",
            Command = (PlatformDetection.IsMonoRuntime, PlatformDetection.IsWindows) switch
            {
                (true, _) => "mono",
                (_, true) => testServerExecutable,
                _ => "dotnet",
            },
            Arguments = (PlatformDetection.IsMonoRuntime, PlatformDetection.IsWindows) switch
            {
                (true, _) => [testServerExecutable, "--echo-cli-arg-and-exit", cliArgument],
                (_, true) => ["--echo-cli-arg-and-exit", cliArgument],
                _ => [testServerDll, "--echo-cli-arg-and-exit", cliArgument],
            },
            StandardErrorLines = line =>
            {
                if (line.StartsWith(OutputPrefix, StringComparison.Ordinal))
                {
                    capturedArgument.TrySetResult(line[OutputPrefix.Length..]);
                }
            },
        };

        var transport = new StdioClientTransport(options, LoggerFactory);
        await using var session = await transport.ConnectAsync(TestContext.Current.CancellationToken);

        string serializedArgument = await capturedArgument.Task.WaitAsync(
            TestConstants.DefaultTimeout,
            TestContext.Current.CancellationToken);
        JsonElement parsedArgument = JsonElement.Parse(serializedArgument);
        Assert.Equal(cliArgumentValue ?? "", parsedArgument.GetString());

        var exception = await Assert.ThrowsAsync<ClientTransportClosedException>(
            async () => await session.MessageReader.Completion.WaitAsync(
                TestConstants.DefaultTimeout,
                TestContext.Current.CancellationToken));
        var completionDetails = Assert.IsType<StdioClientCompletionDetails>(exception.Details);
        Assert.Equal(0, completionDetails.ExitCode);
    }

    [Fact(Skip = "Platform not supported by this test.", SkipUnless = nameof(IsStdErrCallbackSupported))]
    public async Task InheritEnvironmentVariables_DefaultTrue_ChildSeesParentEnvVars()
    {
        // Check the same variable the False test checks for absence (HOME on Unix, USERNAME on Windows)
        // so the two tests form a direct symmetric pair: one asserts it IS set, the other asserts it is NOT.
        var tcs = new TaskCompletionSource<string>();
        StdioClientTransport transport = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ?
            new(new() { Command = "cmd", Arguments = ["/c", "if defined USERNAME (echo USERNAME_IS_SET >&2) else (echo USERNAME_NOT_SET >&2) & exit /b 1"], StandardErrorLines = line => tcs.TrySetResult(line) }, LoggerFactory) :
            new(new() { Command = "sh", Arguments = ["-c", "if [ -n \"$HOME\" ]; then echo HOME_IS_SET >&2; else echo HOME_NOT_SET >&2; fi; exit 1"], StandardErrorLines = line => tcs.TrySetResult(line) }, LoggerFactory);

        await Assert.ThrowsAnyAsync<IOException>(() => McpClient.CreateAsync(transport, loggerFactory: LoggerFactory, cancellationToken: TestContext.Current.CancellationToken));

        using var cts = new CancellationTokenSource(TestConstants.DefaultTimeout);
        string capturedLine = await tcs.Task.WaitAsync(cts.Token);

        Assert.Equal(RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "USERNAME_IS_SET" : "HOME_IS_SET", capturedLine.Trim());
    }

    [Fact(Skip = "Platform not supported by this test.", SkipUnless = nameof(IsStdErrCallbackSupported))]
    public async Task InheritEnvironmentVariables_False_ChildDoesNotSeeParentEnvVars()
    {
        // Pass PATH so cmd/sh can be located. Verify that HOME (Unix) / USERNAME (Windows),
        // which are always set in the parent, are absent because they were not explicitly provided.
        var tcs = new TaskCompletionSource<string>();
        StdioClientTransport transport = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ?
            new(new()
            {
                Command = "cmd",
                Arguments = ["/c", "if defined USERNAME (echo USERNAME_IS_SET >&2) else (echo USERNAME_NOT_SET >&2) & exit /b 1"],
                InheritEnvironmentVariables = false,
                EnvironmentVariables = new Dictionary<string, string?> { ["PATH"] = Environment.GetEnvironmentVariable("PATH") },
                StandardErrorLines = line => tcs.TrySetResult(line)
            }, LoggerFactory) :
            new(new()
            {
                Command = "sh",
                Arguments = ["-c", "if [ -n \"$HOME\" ]; then echo HOME_IS_SET >&2; else echo HOME_NOT_SET >&2; fi; exit 1"],
                InheritEnvironmentVariables = false,
                EnvironmentVariables = new Dictionary<string, string?> { ["PATH"] = Environment.GetEnvironmentVariable("PATH") },
                StandardErrorLines = line => tcs.TrySetResult(line)
            }, LoggerFactory);

        await Assert.ThrowsAnyAsync<IOException>(() => McpClient.CreateAsync(transport, loggerFactory: LoggerFactory, cancellationToken: TestContext.Current.CancellationToken));

        using var cts = new CancellationTokenSource(TestConstants.DefaultTimeout);
        string capturedLine = await tcs.Task.WaitAsync(cts.Token);

        // HOME / USERNAME were in the parent but not passed — should be absent in the child.
        Assert.Equal(RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "USERNAME_NOT_SET" : "HOME_NOT_SET", capturedLine.Trim());
    }

    [Fact(Skip = "Platform not supported by this test.", SkipUnless = nameof(IsStdErrCallbackSupported))]
    public async Task InheritEnvironmentVariables_False_WithExplicitVars_ChildSeesOnlyExplicitVars()
    {
        // Pass PATH + one explicit var. Verify HOME (Unix) / USERNAME (Windows) is absent,
        // and the explicitly provided variable is visible.
        const string explicitVarName = "MCP_STDIO_TEST_EXPLICIT_VAR";
        const string explicitVarValue = "explicit_test_value";

        var capturedLines = new List<string>();
        var lineCount = 0;
        var tcs = new TaskCompletionSource<bool>();
        void CaptureLines(string line)
        {
            lock (capturedLines)
            {
                capturedLines.Add(line.Trim());
                if (Interlocked.Increment(ref lineCount) >= 2)
                    tcs.TrySetResult(true);
            }
        }

        StdioClientTransport transport = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ?
            new(new()
            {
                Command = "cmd",
                Arguments = ["/c",
                    $"if defined USERNAME (echo USERNAME_IS_SET >&2) else (echo USERNAME_NOT_SET >&2) " +
                    $"& if defined {explicitVarName} (echo EXPLICIT_IS_SET >&2) else (echo EXPLICIT_NOT_SET >&2) " +
                    $"& exit /b 1"],
                InheritEnvironmentVariables = false,
                EnvironmentVariables = new Dictionary<string, string?> { ["PATH"] = Environment.GetEnvironmentVariable("PATH"), [explicitVarName] = explicitVarValue },
                StandardErrorLines = CaptureLines
            }, LoggerFactory) :
            new(new()
            {
                Command = "sh",
                Arguments = ["-c",
                    $"if [ -n \"$HOME\" ]; then echo HOME_IS_SET >&2; else echo HOME_NOT_SET >&2; fi; " +
                    $"if [ -n \"${explicitVarName}\" ]; then echo EXPLICIT_IS_SET >&2; else echo EXPLICIT_NOT_SET >&2; fi; exit 1"],
                InheritEnvironmentVariables = false,
                EnvironmentVariables = new Dictionary<string, string?> { ["PATH"] = Environment.GetEnvironmentVariable("PATH"), [explicitVarName] = explicitVarValue },
                StandardErrorLines = CaptureLines
            }, LoggerFactory);

        await Assert.ThrowsAnyAsync<IOException>(() => McpClient.CreateAsync(transport, loggerFactory: LoggerFactory, cancellationToken: TestContext.Current.CancellationToken));

        using var cts = new CancellationTokenSource(TestConstants.DefaultTimeout);
        await tcs.Task.WaitAsync(cts.Token);

        string allOutput = string.Join(Environment.NewLine, capturedLines);
        Assert.Contains(RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "USERNAME_NOT_SET" : "HOME_NOT_SET", allOutput);
        Assert.Contains("EXPLICIT_IS_SET", allOutput);
    }

    [Fact]
    public void GetDefaultEnvironmentVariables_ReturnsFreshDictionaryEachCall()
    {
        var first = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
        var second = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
        Assert.NotSame(first, second);
    }

    [Fact]
    public void GetDefaultEnvironmentVariables_ReturnsCorrectComparer()
    {
        var result = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            Assert.Equal(StringComparer.OrdinalIgnoreCase, result.Comparer);
        }
        else
        {
            Assert.Equal(StringComparer.Ordinal, result.Comparer);
        }
    }

    [Fact]
    public void GetDefaultEnvironmentVariables_ContainsOnlyAllowlistedKeys()
    {
        HashSet<string> allowedKeys = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? new(StringComparer.OrdinalIgnoreCase)
            {
                "APPDATA", "HOMEDRIVE", "HOMEPATH", "LOCALAPPDATA", "PATH", "PATHEXT",
                "PROCESSOR_ARCHITECTURE", "PROGRAMFILES", "SYSTEMDRIVE", "SYSTEMROOT",
                "TEMP", "USERNAME", "USERPROFILE",
            }
            : new(StringComparer.Ordinal)
            {
                "HOME", "LOGNAME", "PATH", "SHELL", "TERM", "USER",
            };

        var result = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
        foreach (var key in result.Keys)
        {
            Assert.Contains(key, allowedKeys);
        }
    }

    [Fact]
    public void GetDefaultEnvironmentVariables_ExcludesShellFunctionValues()
    {
        // Verify the postcondition: no returned values start with "()" (shell function markers).
        var result = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
        foreach (var kvp in result)
        {
            Assert.False(kvp.Value?.StartsWith("()") ?? false,
                $"Value for '{kvp.Key}' starts with '()' and should have been filtered as a shell function.");
        }
    }

    [Fact]
    public void GetDefaultEnvironmentVariables_PathIsPresent_WhenSetInEnvironment()
    {
        // PATH is always set in a real process environment; verify it is included.
        var result = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
        if (Environment.GetEnvironmentVariable("PATH") is not null)
        {
            Assert.True(result.ContainsKey("PATH"), "PATH should be present when it exists in the parent environment.");
        }
    }

    [Fact]
    public void GetDefaultEnvironmentVariables_DoesNotIncludeNonAllowlistedKeys()
    {
        // Keys that are definitely not on the allowlist must never appear.
        var result = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
        Assert.False(result.ContainsKey("AWS_SECRET_ACCESS_KEY"));
        Assert.False(result.ContainsKey("GITHUB_TOKEN"));
        Assert.False(result.ContainsKey("OPENAI_API_KEY"));
    }

    [Fact]
    public async Task SendMessageAsync_Should_Use_LF_Not_CRLF()
    {
        using var serverInput = new MemoryStream();
        Pipe serverOutputPipe = new();

        var transport = new StreamClientTransport(serverInput, serverOutputPipe.Reader.AsStream(), LoggerFactory);
        await using var sessionTransport = await transport.ConnectAsync(TestContext.Current.CancellationToken);

        var message = new JsonRpcRequest { Method = "test", Id = new RequestId(44) };

        await sessionTransport.SendMessageAsync(message, TestContext.Current.CancellationToken);

        byte[] bytes = serverInput.ToArray();

        // The output should end with exactly \n (0x0A), not \r\n (0x0D 0x0A).
        Assert.True(bytes.Length > 1, "Output should contain message data");
        Assert.Equal((byte)'\n', bytes[^1]);
        Assert.NotEqual((byte)'\r', bytes[^2]);

        // Also verify the JSON content is valid
        var json = Encoding.UTF8.GetString(bytes).TrimEnd('\n');
        var expected = JsonSerializer.Serialize(message, McpJsonUtilities.DefaultOptions);
        Assert.Equal(expected, json);
    }

    [Fact]
    public async Task ReadMessagesAsync_Should_Accept_CRLF_Delimited_Messages()
    {
        Pipe serverInputPipe = new();
        Pipe serverOutputPipe = new();

        var transport = new StreamClientTransport(serverInputPipe.Writer.AsStream(), serverOutputPipe.Reader.AsStream(), LoggerFactory);
        await using var sessionTransport = await transport.ConnectAsync(TestContext.Current.CancellationToken);

        var message = new JsonRpcRequest { Method = "test", Id = new RequestId(44) };
        var json = JsonSerializer.Serialize(message, McpJsonUtilities.DefaultOptions);

        // Write a \r\n-delimited message to the server's output (which the client reads)
        await serverOutputPipe.Writer.WriteAsync(Encoding.UTF8.GetBytes($"{json}\r\n"), TestContext.Current.CancellationToken);

        var canRead = await sessionTransport.MessageReader.WaitToReadAsync(TestContext.Current.CancellationToken);

        Assert.True(canRead, "Should be able to read a \\r\\n-delimited message");
        Assert.True(sessionTransport.MessageReader.TryPeek(out var readMessage));
        Assert.NotNull(readMessage);
        Assert.IsType<JsonRpcRequest>(readMessage);
        Assert.Equal("44", ((JsonRpcRequest)readMessage).Id.ToString());
    }
}
