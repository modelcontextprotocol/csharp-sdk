using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using System.Diagnostics;

namespace ModelContextProtocol.Client;

/// <summary>Provides the client side of a stdio-based session transport.</summary>
internal sealed class StdioClientSessionTransport(
    StdioClientTransportOptions options, Process process, string endpointName, Queue<string> stderrRollingLog, DataReceivedEventHandler errorHandler, ILoggerFactory? loggerFactory) :
    StreamClientSessionTransport(process.StandardInput.BaseStream, process.StandardOutput.BaseStream, encoding: null, endpointName, loggerFactory)
{
    // These must stay initializers rather than constructor assignments: C# runs initializers before the base
    // constructor, which starts the read loop, and a server that exits at once can have that loop call CleanupAsync
    // before a constructor body would have run.
    private readonly StdioClientTransportOptions _options = options;
    private readonly Process _process = process;
    private readonly Queue<string> _stderrRollingLog = stderrRollingLog;
    private readonly DataReceivedEventHandler _errorHandler = errorHandler;
    private int _cleanedUp = 0;
    private bool _disposing;
    private readonly int? _processId = GetProcessId(process);
    private readonly TaskCompletionSource<string?> _exitMessage = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // How long a failed send gives the server's exit to be noticed, and the rest of its stderr to arrive, while no
    // cleanup has started. That takes milliseconds on an idle machine and hundreds of them on a busy one. Only a server
    // that closed its stdin and keeps running, which no message can reach any more, or one whose stderr another process
    // holds open makes a send wait this long. ShutdownTimeout does not apply here: it can be infinite.
    private static readonly TimeSpan s_exitNoticeTimeout = TimeSpan.FromSeconds(2);

    private static int? GetProcessId(Process process)
    {
        try { return process.Id; } catch { return null; }
    }

    /// <inheritdoc/>
    public override async Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
    {
        try
        {
            await base.SendMessageAsync(message, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            // We failed to send due to an I/O error. If the server process has exited, which is then very likely the cause
            // for the I/O error, we should throw an exception for that instead. A pipe can break before the exit that broke
            // it is noticed, so a broken pipe is worth the wait for one. Any other failure of a send to a server that is
            // still running fails the send at once.
            if ((ex.InnerException is IOException || IsExiting()) &&
                await GetExitMessageAsync(cancellationToken).ConfigureAwait(false) is string exitMessage)
            {
                throw new IOException(exitMessage, ex);
            }

            throw;
        }
    }

    /// <inheritdoc/>
    public override ValueTask DisposeAsync()
    {
        // A server that exits once the client starts shutting it down exits because of the shutdown: no failure to report.
        Volatile.Write(ref _disposing, true);
        return base.DisposeAsync();
    }

    /// <inheritdoc/>
    protected override async ValueTask CleanupAsync(Exception? error = null, CancellationToken cancellationToken = default)
    {
        // Only run the full stdio cleanup once (handler detach, process kill, etc.).
        // If another call is already handling cleanup, cancel the shutdown token
        // to unblock it (e.g. if it's stuck in WaitForExitAsync) and let it
        // call SetDisconnected with full StdioClientCompletionDetails.
        if (Interlocked.Exchange(ref _cleanedUp, 1) != 0)
        {
            CancelShutdown();
            return;
        }

        bool disposing = Volatile.Read(ref _disposing);
        try
        {
            // We've not yet forcefully terminated the server. If it's already shut down, something went wrong,
            // so create an exception with details about that, and record them at once for a failed send to report.
            if (error is null && await GetUnexpectedExitExceptionAsync().ConfigureAwait(false) is Exception exitException)
            {
                error = exitException;
                _exitMessage.TrySetResult(exitException.Message);
            }
            else if (disposing)
            {
                // The client is shutting down a server that is still running, so there is no exit to report.
                _exitMessage.TrySetResult(null);
            }

            // Closing the server's stdin is the portable graceful-shutdown signal for stdio transports.
            // Do this before waiting so a well-behaved server can finish its own cleanup and exit.
            _ = CloseServerInputAsync();

            // Ensure all pending ErrorDataReceived events are drained before detaching
            // the handler. GetUnexpectedExitExceptionAsync does this when HasExited is
            // true, but there is a narrow window on Linux where the process has closed
            // stdout (causing EOF in ReadMessagesAsync) yet hasn't been fully reaped,
            // so HasExited returns false and the drain is skipped. An unconditional
            // wait here covers that gap. When the drain already happened above, the
            // call returns immediately.
            await WaitForProcessExitAsync(_options.ShutdownTimeout).ConfigureAwait(false);

            // Detach the stderr handler so no further ErrorDataReceived events
            // are dispatched during or after process disposal.
            _process.ErrorDataReceived -= _errorHandler;

            // When the server ended its output itself, record its exit for a failed send while the process can still
            // be read (a client shutdown has recorded its result above). A server still running records nothing: the
            // kill below is the client's doing, not an exit to report.
            _exitMessage.TrySetResult(StdioClientTransport.HasExited(_process) ? GetExitMessage() : null);

            // Terminate the server process (or confirm it already exited), then build
            // and publish strongly-typed completion details while the process handle
            // is still valid so we can read the exit code.
            try
            {
                StdioClientTransport.DisposeProcess(
                    _process,
                    processRunning: true,
                    _options.ShutdownTimeout,
                    beforeDispose: () => SetDisconnected(new ClientTransportClosedException(BuildCompletionDetails(error))));
            }
            catch (Exception ex)
            {
                LogTransportShutdownFailed(Name, ex);
                SetDisconnected(new ClientTransportClosedException(BuildCompletionDetails(error)));
            }
        }
        finally
        {
            // Never leave a failed send waiting for an exit this cleanup did not record.
            _exitMessage.TrySetResult(null);
        }

        // And handle cleanup in the base type. SetDisconnected has already been
        // called above, so the base call is a no-op for disconnect state but
        // still performs other cleanup (cancelling the read task, etc.).
        await base.CleanupAsync(error, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<Exception?> GetUnexpectedExitExceptionAsync()
    {
        if (!StdioClientTransport.HasExited(_process))
        {
            return null;
        }

        Debug.Assert(StdioClientTransport.HasExited(_process));

        await WaitForProcessExitAsync(_options.ShutdownTimeout).ConfigureAwait(false);

        return new IOException(GetExitMessage());
    }

    private bool IsExiting() => Volatile.Read(ref _cleanedUp) != 0 || StdioClientTransport.HasExited(_process);

    /// <summary>
    /// Gets the message for the server's exit, or <see langword="null"/> if there is no exit to report: from the process
    /// while no cleanup has started, otherwise from what <see cref="CleanupAsync"/> records before it disposes the process.
    /// </summary>
    private async Task<string?> GetExitMessageAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _cleanedUp) == 0)
        {
#if NET
            Task exitNoticed = Task.WhenAny(_exitMessage.Task, WaitForProcessExitAsync(s_exitNoticeTimeout));
#else
            // Waiting for the process blocks a thread here, for as long as another process holds its stderr open, so a
            // send waits only for a cleanup.
            Task exitNoticed = _exitMessage.Task;
#endif
            try
            {
                await exitNoticed.WaitAsync(s_exitNoticeTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }

            string? exitMessage = StdioClientTransport.HasExited(_process) ? GetExitMessage() : null;

            // A cleanup that has started since may have disposed the process while it was read, so take its record instead.
            if (Volatile.Read(ref _cleanedUp) == 0)
            {
                return exitMessage;
            }
        }

        return await _exitMessage.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private string GetExitMessage()
    {
        string errorMessage = "MCP server process exited unexpectedly";

        string? exitCode = null;
        try
        {
            exitCode = $" (exit code: {(uint)_process.ExitCode})";
        }
        catch { }

        lock (_stderrRollingLog)
        {
            if (_stderrRollingLog.Count > 0)
            {
                errorMessage =
                    $"{errorMessage}{exitCode}{Environment.NewLine}" +
                    $"Server's stderr tail:{Environment.NewLine}" +
                    $"{string.Join(Environment.NewLine, _stderrRollingLog)}";
            }
        }

        return errorMessage;
    }

    /// <summary>
    /// Waits for the process to exit within <paramref name="timeout"/>
    /// and flushes pending <see cref="Process.ErrorDataReceived"/> events.
    /// </summary>
    /// <remarks>
    /// On .NET, <c>Process.WaitForExitAsync</c> also waits for asynchronous output readers
    /// to complete, ensuring all events have been dispatched. On .NET Framework,
    /// <see cref="Process.WaitForExit(int)"/> does not guarantee this; the parameterless
    /// <see cref="Process.WaitForExit()"/> overload is needed to flush the event queue.
    /// This method is idempotent—calling it after the process has already been waited on
    /// returns immediately.
    /// </remarks>
    private async Task WaitForProcessExitAsync(TimeSpan timeout)
    {
        try
        {
#if NET
            using var timeoutCts = new CancellationTokenSource(timeout);
            await _process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
#else
            if (_process.WaitForExit((int)timeout.TotalMilliseconds))
            {
                _process.WaitForExit();
            }
#endif
        }
        catch { }
    }

    private StdioClientCompletionDetails BuildCompletionDetails(Exception? error)
    {
        StdioClientCompletionDetails details = new()
        {
            Exception = error,
            ProcessId = _processId,
        };
        
        try
        {
            if (StdioClientTransport.HasExited(_process))
            {
                details.ExitCode = _process.ExitCode;
            }
        }
        catch { }

        lock (_stderrRollingLog)
        {
            if (_stderrRollingLog.Count > 0)
            {
                details.StandardErrorTail = _stderrRollingLog.ToArray();
            }
        }

        return details;
    }
}
