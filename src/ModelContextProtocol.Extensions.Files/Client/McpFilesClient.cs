using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// The client side of the draft MCP Files extension for one MCP server: fills file arguments inline or out of band, and
/// hands download targets to the host.
/// </summary>
/// <remarks>
/// <para>
/// Create one instance per <see cref="McpClient"/> and <see cref="Register"/> it on the options of that client. Add a file
/// with <see cref="AddFileAsync"/> or <c>AddFile</c> once the user approved sending it, put the returned
/// <see cref="FileInput"/> into the tool's arguments, call the tool as usual, and <see cref="RemoveFile"/> it afterwards.
/// </para>
/// <para>
/// The request filter fills added files only where the tool's schema has <c>x-mcp-file</c> on a top-level property or
/// its <c>items</c> (listing the tools if it has not seen them), sends them inline or answers the upload request, and
/// strips download targets from every tool result before handing them to
/// <see cref="McpFilesClientOptions.DownloadHandler"/>.
/// </para>
/// <para>
/// A call throws <see cref="InvalidOperationException"/> for usage errors (the server lacks the extension or the tool,
/// a duplicate id, a file outside an <c>x-mcp-file</c> position, a file too large to send) and
/// <see cref="McpFileTransferException"/> when a file changed, a target is rejected, or a transfer fails; in both cases
/// the tool did not run.
/// </para>
/// </remarks>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public sealed class McpFilesClient : IDisposable
{
    // The client's MRTR loop passes the same message context to every round of a logical call.
    private const string CallStateKey = "ModelContextProtocol.Extensions.Files.CallState";

    // The instance registered on each options object: a second one would share the state of a call with the first.
    private static readonly ConditionalWeakTable<McpClientOptions, McpFilesClient> s_registrations = new();

    // The Tasks extension's method that returns a task's final result; named here so this package needs no reference to it.
    private const string TasksGetMethod = "tasks/get";

    private readonly ConcurrentDictionary<string, RegisteredFile> _files = new(StringComparer.Ordinal);
    private readonly object _registrationLock = new();
    private readonly McpFilesClientOptions _options;
    private readonly FileTransferClient _transfers;
    private readonly ToolSchemas _schemas = new();
    private readonly OfferedTasks _offeredTasks = new();
    private McpClientOptions? _registered;
    private McpClient? _client;
    private volatile bool _disposed;

    /// <summary>Initializes a new instance of the <see cref="McpFilesClient"/> class.</summary>
    /// <param name="options">The options. They are copied: later changes to them have no effect on this instance.</param>
    /// <exception cref="ArgumentException">
    /// <see cref="McpFilesClientOptions.ServerAddress"/> is not an absolute http or https address, or
    /// <see cref="McpFilesClientOptions.CanonicalUri"/> is set without it or is not absolute.
    /// </exception>
    public McpFilesClient(McpFilesClientOptions? options = null)
    {
        FilesLogRedaction.EnsureRegistered();
        _options = (options ?? new()).Clone();
        if (_options.ServerAddress is { } address &&
            (!address.IsAbsoluteUri || (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp)))
        {
            throw new ArgumentException("The server address must be an absolute http or https address.", nameof(options));
        }

        if (_options.CanonicalUri is { } canonical && (_options.ServerAddress is null || !canonical.IsAbsoluteUri))
        {
            throw new ArgumentException("A canonical URI must be absolute and needs a server address.", nameof(options));
        }

        _transfers = new FileTransferClient(_options);
    }

    /// <summary>
    /// Declares the extension in <paramref name="clientOptions"/> and adds the files request filter.
    /// </summary>
    /// <param name="clientOptions">The options of the client for the server this instance serves.</param>
    /// <exception cref="InvalidOperationException">
    /// This instance is already registered on other options, or another instance is registered on <paramref name="clientOptions"/>.
    /// </exception>
    /// <remarks>
    /// Create one <see cref="McpClient"/> from those options, for the server <see cref="McpFilesClientOptions.ServerAddress"/>
    /// names. This instance serves the first client that sends <c>tools/list</c>, <c>tools/call</c> or <c>tasks/get</c>;
    /// those requests of any other client fail with <see cref="InvalidOperationException"/>, since it may talk to a server
    /// that must not get the files or the credential. Filters added before this one must pass
    /// <see cref="JsonRpcMessage.Context"/> through.
    /// </remarks>
    public void Register(McpClientOptions clientOptions)
    {
        Throw.IfNull(clientOptions);
        ThrowIfDisposed();
        lock (_registrationLock)
        {
            if (ReferenceEquals(_registered, clientOptions))
            {
                return;
            }

            if (_registered is not null)
            {
                throw new InvalidOperationException(
                    "This McpFilesClient is already registered on other options. Create one McpFilesClient for each McpClient.");
            }

            if (!ReferenceEquals(s_registrations.GetValue(clientOptions, _ => this), this))
            {
                throw new InvalidOperationException(
                    "Another McpFilesClient is already registered on these options. Create one McpClientOptions for each McpFilesClient.");
            }

            _registered = clientOptions;
        }

        var settings = new JsonObject();
        if (_options.Upload)
        {
            settings["upload"] = new JsonObject();
        }

        if (_options.DownloadHandler is not null)
        {
            settings["download"] = new JsonObject();
        }

        clientOptions.Capabilities ??= new ClientCapabilities();
        clientOptions.Capabilities.Extensions ??= new Dictionary<string, object>();
        clientOptions.Capabilities.Extensions[McpFiles.ExtensionId] = settings;
        clientOptions.RequestFilters.Add(next => (client, request, cancellationToken) => request.Method switch
        {
            RequestMethods.ToolsCall => CallToolAsync(next, Bind(client), request, cancellationToken),
            RequestMethods.ToolsList => ListToolsAsync(next, Bind(client), request, cancellationToken),
            TasksGetMethod => GetTaskAsync(next, Bind(client), request, cancellationToken),
            _ => next(client, request, cancellationToken),
        });
    }

    /// <summary>Binds this instance to the first client that uses it, and refuses any other, which may talk to another server.</summary>
    /// <remarks>Requests this filter passes through do not bind it, so that connecting can be tried again after a failure.</remarks>
    private McpClient Bind(McpClient client) =>
        Interlocked.CompareExchange(ref _client, client, null) is not { } bound || ReferenceEquals(bound, client)
            ? client
            : throw new InvalidOperationException(
                "This McpFilesClient already serves another McpClient. Create one McpFilesClient, with its own McpClientOptions, for each McpClient.");

    /// <summary>Adds a local file for use as a file argument in calls to this server.</summary>
    /// <param name="path">The file's path. If it changes before the call reads it, the call fails.</param>
    /// <param name="name">The name sent to the server; the file name when <see langword="null"/>.</param>
    /// <param name="mimeType">The media type; guessed from the extension when <see langword="null"/>.</param>
    /// <returns>The value for the file argument.</returns>
    /// <remarks>
    /// The file is read once, synchronously, to compute its digest; prefer <see cref="AddFileAsync"/>. Call
    /// <see cref="RemoveFile"/> once the call that uses the file has completed.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">This instance has been disposed.</exception>
    public FileInput AddFile(string path, string? name = null, string? mimeType = null)
    {
        Throw.IfNullOrWhiteSpace(path);
        ThrowIfDisposed();
        var info = new FileInfo(path);
        using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: false);
        var digest = CryptoHelpers.Sha256(stream);
        return AddLocal(info, name, mimeType, stream.Position, digest);
    }

    /// <summary>Adds a local file for use as a file argument in calls to this server, computing its digest asynchronously.</summary>
    /// <param name="path">The file's path. If it changes before the call reads it, the call fails.</param>
    /// <param name="name">The name sent to the server; the file name when <see langword="null"/>.</param>
    /// <param name="mimeType">The media type; guessed from the extension when <see langword="null"/>.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The value for the file argument.</returns>
    /// <remarks>Call <see cref="RemoveFile"/> once the call that uses the file has completed.</remarks>
    /// <exception cref="ObjectDisposedException">This instance has been disposed.</exception>
    public async Task<FileInput> AddFileAsync(string path, string? name = null, string? mimeType = null, CancellationToken cancellationToken = default)
    {
        Throw.IfNullOrWhiteSpace(path);
        ThrowIfDisposed();
        var info = new FileInfo(path);
        using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var (length, digest) = await CryptoHelpers.HashAsync(stream, long.MaxValue, cancellationToken).ConfigureAwait(false);
        return AddLocal(info, name, mimeType, length, digest);
    }

    /// <summary>Adds bytes in memory for use as a file argument in calls to this server.</summary>
    /// <param name="content">The file's bytes. They are copied.</param>
    /// <param name="name">The name sent to the server.</param>
    /// <param name="mimeType">The media type.</param>
    /// <returns>The value for the file argument.</returns>
    /// <remarks>The bytes are kept until <see cref="RemoveFile"/>; call it once the call that uses the file has completed.</remarks>
    /// <exception cref="ObjectDisposedException">This instance has been disposed.</exception>
    public FileInput AddFile(ReadOnlyMemory<byte> content, string? name, string mimeType)
    {
        Throw.IfNullOrWhiteSpace(mimeType);
        ThrowIfDisposed();
        var bytes = content.ToArray();
        return Add(name, mimeType, bytes.Length, CryptoHelpers.Sha256(bytes),
            _ => new(new MemoryStream(bytes, writable: false)));
    }

    /// <summary>Removes a file added with <see cref="AddFileAsync"/> or an <c>AddFile</c> overload.</summary>
    /// <param name="file">The value returned when the file was added, or any <see cref="FileInput"/> with its id.</param>
    /// <returns><see langword="true"/> if the file was removed.</returns>
    /// <remarks>A call that already started keeps the file it found; later calls no longer send it.</remarks>
    public bool RemoveFile(FileInput file)
    {
        Throw.IfNull(file);
        return _files.TryRemove(file.Id, out _);
    }

    /// <summary>Removes every added file and releases the HTTP clients this instance created.</summary>
    /// <remarks>
    /// Afterwards, <see cref="AddFileAsync"/>, the <c>AddFile</c> overloads, <see cref="Register"/> and
    /// <see cref="McpFileDownload.DownloadAsync"/> throw <see cref="ObjectDisposedException"/>, and so does a tool call
    /// that receives an upload request.
    /// </remarks>
    public void Dispose()
    {
        _disposed = true;
        _files.Clear();
        _transfers.Dispose();
    }

    /// <summary>Downloads a target this instance's filter received from its server; see <see cref="McpFileDownload.DownloadAsync"/>.</summary>
    internal Task DownloadAsync(JsonObject target, Stream destination, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return _transfers.DownloadAsync(target, destination, cancellationToken);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(McpFilesClient));
        }
    }

    private FileInput AddLocal(FileInfo info, string? name, string? mimeType, long length, byte[] digest)
    {
        var fullName = info.FullName;
        return Add(
            name ?? info.Name,
            mimeType ?? MediaTypes.FromFileName(info.Name),
            length,
            digest,
            _ => new(new FileStream(fullName, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true)));
    }

    private FileInput Add(string? name, string mimeType, long size, byte[] digest, Func<CancellationToken, ValueTask<Stream>> open)
    {
        var input = new FileInput
        {
            Id = "file-" + McpFiles.Base64Url(CryptoHelpers.RandomBytes(12)),
            Name = name,
            MimeType = mimeType,
            Size = size,
            Digest = new FileDigest { Value = McpFiles.Base64Url(digest) },
        };

        // The registered copy is never handed out, so changes the caller makes to the returned value cannot alter it.
        _files[input.Id] = new RegisteredFile(input, open);
        if (_disposed)
        {
            // Dispose ran concurrently and may have missed this file.
            _ = _files.TryRemove(input.Id, out _);
            ThrowIfDisposed();
        }

        return Copy(input);
    }

    private static FileInput Copy(FileInput input) => new()
    {
        Id = input.Id,
        Name = input.Name,
        MimeType = input.MimeType,
        Size = input.Size,
        Digest = input.Digest is { } digest ? new FileDigest { Algorithm = digest.Algorithm, Value = digest.Value } : null,
    };

    /// <summary>Keeps the input schemas of the server's tools, so that files are filled only at <c>x-mcp-file</c> positions.</summary>
    private async ValueTask<JsonRpcResponse> ListToolsAsync(
        McpClientSendRequestHandler next, McpClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        var response = await next(client, request, cancellationToken).ConfigureAwait(false);
        _schemas.RecordPage(request, response);
        return response;
    }

    /// <summary>
    /// Handles the tool result of a completed task (Tasks extension), which arrives in a <c>tasks/get</c> response rather
    /// than the <c>tools/call</c> response, like a final <c>tools/call</c> result: its targets are removed and handed to
    /// the download handler. The Tasks extension is referenced by its method name only.
    /// </summary>
    private async ValueTask<JsonRpcResponse> GetTaskAsync(
        McpClientSendRequestHandler next, McpClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        var response = await next(client, request, cancellationToken).ConfigureAwait(false);
        if (response.Result is JsonObject task && task["status"] is JsonValue status &&
            status.TryGetValue(out string? statusText) && statusText == "completed" && task["result"] is JsonObject toolResult)
        {
            // Every tasks/get of a completed task repeats its result: offer its targets once, and only remove them from the
            // repeats. A task without an id is offered each time.
            var taskId = task["taskId"] is JsonValue id && id.TryGetValue(out string? text) ? text : null;
            if (taskId is not null && !_offeredTasks.TryAdd(taskId))
            {
                await FileDownloads.HandleFinalResultAsync(this, _options, toolResult, toolName: null, cancellationToken, offer: false).ConfigureAwait(false);
                return response;
            }

            try
            {
                await FileDownloads.HandleFinalResultAsync(this, _options, toolResult, toolName: null, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // The handler failed (or was canceled): a later tasks/get offers the targets again.
                if (taskId is not null)
                {
                    _offeredTasks.Remove(taskId);
                }

                throw;
            }
        }

        return response;
    }

    /// <summary>
    /// The completed tasks whose targets the handler received, so that later <c>tasks/get</c> responses for them
    /// do not run it again. Bounded: past <see cref="Capacity"/>, the oldest are forgotten.
    /// </summary>
    private sealed class OfferedTasks
    {
        internal const int Capacity = 4096;

        private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
        private readonly Queue<string> _order = new();

        public bool TryAdd(string taskId)
        {
            lock (_ids)
            {
                if (!_ids.Add(taskId))
                {
                    return false;
                }

                _order.Enqueue(taskId);
                while (_order.Count > Capacity)
                {
                    _ = _ids.Remove(_order.Dequeue());
                }

                return true;
            }
        }

        public void Remove(string taskId)
        {
            lock (_ids)
            {
                // The queue keeps the id until it is dequeued; removing a stale id there is harmless.
                _ = _ids.Remove(taskId);
            }
        }
    }

    private async ValueTask<JsonRpcResponse> CallToolAsync(
        McpClientSendRequestHandler next, McpClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        // The first round prepares the arguments; later rounds of the same logical call reuse them and the record of an
        // answered upload request. The state lives as long as the call, so nothing is left behind if no retry is sent.
        request.Context ??= new();
        var items = request.Context.Items ??= new Dictionary<string, object?>();
        if (!items.TryGetValue(CallStateKey, out var stored) || stored is not ToolCallState state)
        {
            state = await FileArguments.PrepareAsync(client, request, _files, _options, _schemas, cancellationToken).ConfigureAwait(false);
            items[CallStateKey] = state;
        }

        try
        {
            var prepared = request;
            if (state.Arguments is not null && request.Params is JsonObject parameters)
            {
                var clone = (JsonObject)parameters.DeepClone();
                clone["arguments"] = state.Arguments.DeepClone();
                prepared = new JsonRpcRequest { Id = request.Id, Method = request.Method, Params = clone, Context = request.Context };
            }

            var response = await next(client, prepared, cancellationToken).ConfigureAwait(false);

            if (response.Result is not JsonObject result ||
                result["resultType"] is not JsonValue type || !type.TryGetValue(out string? resultType) || resultType != "input_required")
            {
                // The logical call is over; a reused request object starts a new one.
                _ = items.Remove(CallStateKey);
                if (response.Result is JsonObject finalResult)
                {
                    var toolName = JsonNodes.AsString(request.Params?["name"]);
                    await FileDownloads.HandleFinalResultAsync(this, _options, finalResult, toolName, cancellationToken).ConfigureAwait(false);
                }
                return response;
            }

            var meta = result["_meta"] as JsonObject;
            RejectDuplicateMembers(meta);
            var files = meta?[McpFiles.ExtensionId] as JsonObject;
            RejectDuplicateMembers(files);

            if (files?["uploads"] is not { } uploadsNode)
            {
                // Another kind of input request; the call goes on.
                return response;
            }

            // An upload request. The client must answer it or end the call; the client's MRTR loop sends the retry.
            await AnswerUploadRequestAsync(state, result, uploadsNode, cancellationToken).ConfigureAwait(false);
            return response;
        }
        catch
        {
            // The call ends here; a reused request object starts a new one.
            _ = items.Remove(CallStateKey);
            throw;
        }
    }

    private static void RejectDuplicateMembers(JsonObject? obj)
    {
        if (obj is not null && !JsonNodes.HasUniqueMembers(obj))
        {
            throw new McpFileTransferException("The _meta of the input request has a member that appears more than once.");
        }
    }

    private async ValueTask AnswerUploadRequestAsync(ToolCallState state, JsonObject result, JsonNode uploadsNode, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (state.UploadRequestAnswered)
        {
            throw new McpFileTransferException("The server sent a second upload request in one call.");
        }

        if (result["requestState"] is not JsonValue newStateValue || !newStateValue.TryGetValue(out string? _))
        {
            throw new McpFileTransferException("The upload request has no string requestState.");
        }

        if (result["inputRequests"] is not null)
        {
            throw new McpFileTransferException("The upload request carries inputRequests.");
        }

        if (uploadsNode is not JsonArray uploads)
        {
            throw new McpFileTransferException("The uploads of the upload request are not an array.");
        }

        // The upload request must list every non-empty file without data, and this client can send only added files.
        if (state.Unfillable.Count > 0)
        {
            throw new McpFileTransferException(
                $"The server asked for an out-of-band upload, but file '{state.Unfillable[0]}' was not added to this client and has no data, so its bytes cannot be sent.");
        }

        var targets = new List<(JsonObject Target, Uri Uri, bool Trusted, RegisteredFile File)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in uploads)
        {
            if (node is not JsonObject target)
            {
                throw new McpFileTransferException("An upload target is not an object.");
            }

            var (uri, trusted) = await _transfers.ValidateAsync(target, upload: true, cancellationToken).ConfigureAwait(false);
            var fileId = target["fileId"]!.GetValue<string>();
            if (!state.Pending.TryGetValue(fileId, out var file) || !seen.Add(fileId))
            {
                throw new McpFileTransferException($"The upload request names file '{fileId}', which is not pending or appears twice.");
            }

            targets.Add((target, uri, trusted, file));
        }

        if (seen.Count != state.Pending.Count)
        {
            throw new McpFileTransferException("The upload request does not list every file sent without data.");
        }

        // Recorded before any transfer: whatever happens next, this call answers no other upload request.
        state.UploadRequestAnswered = true;
        await UploadAllAsync(targets, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs the transfers with at most <see cref="McpFilesClientOptions.MaxConcurrentUploads"/> at a time; the first
    /// failure cancels the others and is rethrown once all have stopped.
    /// </summary>
    private async Task UploadAllAsync(List<(JsonObject Target, Uri Uri, bool Trusted, RegisteredFile File)> targets, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var next = -1;
        ExceptionDispatchInfo? failure = null;

        async Task WorkAsync()
        {
            int index;
            while ((index = Interlocked.Increment(ref next)) < targets.Count && !stop.IsCancellationRequested)
            {
                var (target, uri, trusted, file) = targets[index];
                try
                {
                    await _transfers.UploadAsync(target, uri, trusted, file, stop.Token).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    // A transfer cancelled because another failed does not replace that failure.
                    _ = Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(e), null);
                    stop.Cancel();
                    return;
                }
            }
        }

        var workers = new Task[Math.Min(_options.MaxConcurrentUploads, targets.Count)];
        for (var i = 0; i < workers.Length; i++)
        {
            workers[i] = WorkAsync();
        }

        await Task.WhenAll(workers).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        failure?.Throw();
    }
}
