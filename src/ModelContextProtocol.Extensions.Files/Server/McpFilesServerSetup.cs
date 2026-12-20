using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static ModelContextProtocol.Extensions.Files.FilesRequestContext;

namespace ModelContextProtocol.Extensions.Files;

internal sealed partial class McpFilesServerSetup : IConfigureOptions<McpServerOptions>, IPostConfigureOptions<McpServerOptions>
{
    private const string StateKey = McpFiles.ExtensionId;

    /// <summary>The longest time before a <c>requestState</c> expires at which its cleanup is due.</summary>
    internal static readonly TimeSpan MaxCleanupLead = TimeSpan.FromMinutes(1);

    /// <summary>The purpose that isolates <c>requestState</c> within the application's Data Protection key ring.</summary>
    internal const string RequestStatePurpose = "ModelContextProtocol.Extensions.Files.RequestState.v1";

    private readonly McpFilesServerOptions _options;
    private readonly McpFileUploadStore? _store;
    private readonly FileToolAnalyzer _analyzer;
    private readonly FileContentChecker _content;
    private readonly TokenProtector _state;
    private readonly ILogger _logger;

    /// <summary>
    /// How long before a <c>requestState</c> expires its cleanup is due: <see cref="MaxCleanupLead"/>, or half the time
    /// between the latest start of a transfer and the expiry if that is shorter, so that a transfer started late can
    /// still be followed by its retry.
    /// </summary>
    private readonly TimeSpan _cleanupLead;

    /// <summary>The ids of <c>requestState</c> whose retry is being checked on this instance.</summary>
    private readonly ConcurrentDictionary<string, byte> _retrying = new(StringComparer.Ordinal);

    public McpFilesServerSetup(McpFilesServerOptions options, McpFileUploadStore? store, IDataProtectionProvider dataProtection, ILogger? logger = null)
    {
        FilesLogRedaction.EnsureRegistered();
        _logger = logger ?? NullLogger.Instance;
        _options = options;
        _store = store;
        _analyzer = new(options.MaxFileSize, options.TrustUnverifiedMediaTypes);
        _content = new(options.ContentInspector);
        _state = new(dataProtection, RequestStatePurpose, "mcpf1.", options.ProtectionDiscriminator);
        _cleanupLead = TimeSpan.FromTicks(Math.Min(MaxCleanupLead.Ticks, (options.RequestStateLifetime - options.UploadTargetLifetime).Ticks / 2));
    }

    public void Configure(McpServerOptions serverOptions)
    {
        var settings = new JsonObject();
        if (_store is not null)
        {
            settings["upload"] = new JsonObject();
        }

        if (_options.MaxInlineBytes > 0)
        {
            settings["maxInlineBytes"] = _options.MaxInlineBytes;
        }

        serverOptions.Capabilities ??= new ServerCapabilities();
        serverOptions.Capabilities.Extensions ??= new Dictionary<string, object>();
        serverOptions.Capabilities.Extensions[McpFiles.ExtensionId] = settings;

        // Tools are marked eagerly in PostConfigure and when the collection changes; marking again here catches a tool
        // added another way, and is a cache lookup otherwise.
        serverOptions.Filters.Request.ListToolsFilters.Add(next => async (request, cancellationToken) =>
        {
            var fileTools = _analyzer.MarkTools(serverOptions.ToolCollection);
            var result = await next(request, cancellationToken).ConfigureAwait(false);
            if (_options.HideFileToolsFromClientsWithoutExtension && ClientSettings(request.JsonRpcRequest, request.Server) is null)
            {
                // A client that does not declare the extension cannot fill an x-mcp-file argument.
                foreach (var tool in result.Tools.Where(t => fileTools.Contains(t.Name)).ToList())
                {
                    result.Tools.Remove(tool);
                }
            }

            return result;
        });

        // First among the configured alternate-result filters, so the upload request precedes task creation (Tasks
        // adds its filter in Configure too). Authorization inserts itself first in PostConfigure and still wraps this.
        serverOptions.Filters.Request.CallToolWithAlternateFilters.Insert(0, CallToolAsync);
    }

    public void PostConfigure(string? name, McpServerOptions serverOptions)
    {
        // Last, so that it runs next to the tool: inside the Tasks filter, in the task's own scope.
        serverOptions.Filters.Request.CallToolWithAlternateFilters.Add(RunToolAsync);

        // Write the marked input schemas now, before the server serves a tools/list that reads them, and again for tools
        // added later.
        if (serverOptions.ToolCollection is { } tools)
        {
            _analyzer.MarkTools(tools);
            tools.Changed += (_, _) => _analyzer.MarkTools(tools);
        }
    }

    /// <summary>The outer filter: checks files, issues the upload request, confirms the bytes, and keeps the upload record.</summary>
    private async ValueTask<ResultOrAlternate<CallToolResult>> CallToolAsync(
        RequestContext<CallToolRequestParams> request,
        McpRequestHandler<CallToolRequestParams, ResultOrAlternate<CallToolResult>> next,
        CancellationToken cancellationToken)
    {
        var requestState = request.Params?.RequestState;
        var analysis = request.MatchedPrimitive is McpServerTool matched ? _analyzer.Analyze(matched) : null;
        var hasMcpAddress = HasMcpAddress(request.JsonRpcRequest);
        if (analysis is { RequiresDownload: true } && !HasClientSetting(request.JsonRpcRequest, request.Server, "download"))
        {
            throw MissingClientSetting("download",
                $"Tool '{request.Params?.Name}' returns its result only as a download, which requires the 'download' setting of the '{McpFiles.ExtensionId}' extension.");
        }

        if (analysis is not { Parameters.Length: > 0 })
        {
            // A requestState of this filter is bound to a file tool: on any other tool, the tool name differs from it.
            if (requestState is not null && _state.IsOurs(requestState))
            {
                throw new McpProtocolException("The tool name of the retry differs from the requestState.", McpErrorCode.InvalidParams);
            }

            if (analysis is { Unsupported: true })
            {
                // Its files could not be checked: the tool must not run with bytes this filter did not validate.
                return Error($"Tool '{request.Params?.Name}' {analysis.UnsupportedReason}; the tool did not run.");
            }

            if (analysis is not null and not { ToolFiles: ToolFilesParameter.No })
            {
                request.Items[StateKey] = new FileCallState { HasMcpAddress = hasMcpAddress };
            }

            return await next(request, cancellationToken).ConfigureAwait(false);
        }

        var call = new FileCallState { HasMcpAddress = hasMcpAddress };
        try
        {
            if (requestState is not null && _state.IsOurs(requestState))
            {
                await RetryAsync(request, requestState, analysis.Parameters, call, cancellationToken).ConfigureAwait(false);
            }
            else if (await InitialCallAsync(request, analysis.Parameters, call, cancellationToken).ConfigureAwait(false) is { } uploadRequest)
            {
                return ResultOrAlternate<CallToolResult>.FromAlternate(uploadRequest, McpJsonUtilities.DefaultOptions.GetTypeInfo<InputRequiredResult>());
            }
        }
        catch (McpFileRejectedException e)
        {
            // For example, the store failed to finalize the bytes of a consumed retry: they are this call's to delete.
            await SettleAsync(call, inputRequired: null, handOff: false).ConfigureAwait(false);
            return Error(e.Message);
        }
        catch
        {
            await SettleAsync(call, inputRequired: null, handOff: false).ConfigureAwait(false);
            throw;
        }

        request.Items[StateKey] = call;
        if (call.Staged is not null)
        {
            call.HandoffExpiresAt = _store!.TimeProvider.GetUtcNow() + _options.RequestStateLifetime;
        }

        ResultOrAlternate<CallToolResult> result;
        try
        {
            result = await next(request, cancellationToken).ConfigureAwait(false);
        }
        catch (InputRequiredException e)
        {
            await SettleAsync(call, e.Result, handOff: false).ConfigureAwait(false);
            throw;
        }
        catch
        {
            // For example, the Tasks filter refused the call after the upload.
            await SettleAsync(call, inputRequired: null, handOff: false).ConfigureAwait(false);
            throw;
        }

        // An input request is wrapped; another alternate result, such as a created task, runs the tool later or never;
        // a result means that the tool ran, or that a filter in between answered without running it.
        var inputRequired = result.Alternate as InputRequiredResult;
        await SettleAsync(call, inputRequired, handOff: result.IsAlternate && inputRequired is null).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Decides, once the outer filter has its outcome, what happens to the staged bytes it may still own, or that the
    /// tool left for it with an input request: wraps <paramref name="inputRequired"/> in a state that owns them, hands
    /// them to a cleanup (<paramref name="handOff"/>), or deletes them. If the tool still runs, as in a task, the tool's
    /// filter deletes them when it returns.
    /// </summary>
    private async ValueTask SettleAsync(FileCallState call, InputRequiredResult? inputRequired, bool handOff)
    {
        if (call.Staged is null)
        {
            return;
        }

        switch (call.Settle(inputRequired is not null, handOff))
        {
            case FileCallState.Settlement.Wrap:
                await WrapAsync(inputRequired!, call).ConfigureAwait(false);
                break;

            case FileCallState.Settlement.HandOff:
                await HandOffAsync(call).ConfigureAwait(false);
                break;

            case FileCallState.Settlement.Delete:
                await DeleteStagedAsync(call).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>
    /// The call returned an alternate result before the tool started, for example a task that runs it later. A cleanup
    /// owns the bytes until the tool's filter claims them: if the tool never starts, they are deleted.
    /// </summary>
    private async ValueTask HandOffAsync(FileCallState call)
    {
        try
        {
            await _store!.OnRequestStateIssuedAsync(new McpFileUploadCleanup
            {
                RequestStateId = call.HandoffId,
                ExpiresAt = call.HandoffExpiresAt,
                DueAt = call.HandoffExpiresAt - _cleanupLead,
                Uploads = [.. call.Staged!.Select(u => u with { ExpiresAt = call.HandoffExpiresAt, Name = null, Digest = null, HasMcpAddress = false })],
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // The task exists, and its tool may already be running with the files, so the call must still return it: a
            // JSON-RPC error would tell the client that the tool did not run, and a retry could run it twice. No cleanup
            // was arranged, so take the bytes back unless the tool already claimed them; the task then reports that its
            // files were deleted before the tool started.
            var reclaimed = false;
            try
            {
                reclaimed = await _store!.TryConsumeAsync(call.HandoffId, call.HandoffExpiresAt, CancellationToken.None).ConfigureAwait(false);
                if (reclaimed)
                {
                    await DiscardAsync(call).ConfigureAwait(false);
                }
            }
            catch (Exception reclaimError)
            {
                // The bytes stay until the store removes expired files.
                LogHandOffFailed(_logger, "the staged files could not be reclaimed", reclaimError);
            }

            LogHandOffFailed(_logger, reclaimed ? "deleted the files; the task will fail" : "the task's tool already has the files", e);
        }
    }

    /// <summary>The owner gives up the staged bytes: marks them discarded, then deletes them.</summary>
    private ValueTask DiscardAsync(FileCallState call)
    {
        call.MarkDiscarded();
        return DeleteStagedAsync(call);
    }

    /// <summary>Deletes the staged bytes, once the call's state says they are discarded.</summary>
    /// <remarks>
    /// Best effort: a store that fails to delete must not turn the outcome of a call, which may be a tool that already ran,
    /// into an error, nor hide the exception a cleanup runs for. The bytes then stay until the store removes expired files.
    /// </remarks>
    private async ValueTask DeleteStagedAsync(FileCallState call)
    {
        foreach (var upload in call.Staged!)
        {
            try
            {
                await _store!.DeleteAsync(upload, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                LogStagedDeleteFailed(_logger, e);
            }
        }
    }

    /// <summary>The inner filter, next to the tool: hands it the bytes, attaches downloads, deletes staged bytes.</summary>
    private async ValueTask<ResultOrAlternate<CallToolResult>> RunToolAsync(
        RequestContext<CallToolRequestParams> request,
        McpRequestHandler<CallToolRequestParams, ResultOrAlternate<CallToolResult>> next,
        CancellationToken cancellationToken)
    {
        var call = request.Items.TryGetValue(StateKey, out var value) ? value as FileCallState : null;
        var toolFiles = request.MatchedPrimitive is McpServerTool tool ? _analyzer.Analyze(tool).ToolFiles : ToolFilesParameter.No;
        if (call is null && toolFiles == ToolFilesParameter.No)
        {
            return await next(request, cancellationToken).ConfigureAwait(false);
        }

        var owned = false;
        if (call?.Staged is not null)
        {
            switch (call.ClaimForTool())
            {
                case FileCallState.ToolClaim.Owned:
                    owned = true;
                    break;

                case FileCallState.ToolClaim.HandedOff:
                    // A task that started after the call returned: take the bytes back from the cleanup, unless it ran.
                    if (!await _store!.TryConsumeAsync(call.HandoffId, call.HandoffExpiresAt, cancellationToken).ConfigureAwait(false))
                    {
                        return Error("The uploaded files of this call were deleted before the tool started; the tool did not run.");
                    }

                    call.TakeBackFromHandOff();
                    owned = true;
                    break;

                default:
                    return Error("The uploaded files of this call were deleted; the tool did not run.");
            }
        }

        McpToolFiles? files;
        try
        {
            files = request.Services?.GetService<McpToolFiles>();
        }
        catch (InvalidOperationException)
        {
            files = null; // a scoped service resolved from the root provider
        }

        // Each call needs its own instance: without a request scope, calls would share files and downloads.
        if (files is null || !files.TryClaim())
        {
            if (toolFiles == ToolFilesParameter.Unknown && call is not { Files.Count: > 0 })
            {
                // The tool may not take one, so it runs; if it does, a shared instance refuses its downloads.
                files?.MarkShared();
                return await next(request, cancellationToken).ConfigureAwait(false);
            }

            if (owned)
            {
                await ReleaseFromToolAsync(call!, keepForWrap: false).ConfigureAwait(false);
            }

            throw new InvalidOperationException(
                $"A file tool call needs a request scope of its own, for its {nameof(McpToolFiles)}. Keep {nameof(McpServerOptions.ScopeRequests)} enabled.");
        }

        files.ClientAcceptsDownloads = HasClientSetting(request.JsonRpcRequest, request.Server, "download");
        files.HasMcpAddress = call?.HasMcpAddress ?? HasMcpAddress(request.JsonRpcRequest);
        if (call is not null)
        {
            files.Attach(call.Sources);
        }

        var asksForInput = false;
        try
        {
            // The tool's arguments are read inside next: IMcpFile values bind to this call's files.
            var result = await McpFileJsonConverter.RunInCallAsync(call, () => next(request, cancellationToken)).ConfigureAwait(false);
            asksForInput = result.Alternate is InputRequiredResult;
            if (!result.IsAlternate && files is { Downloads.Count: > 0, ClientAcceptsDownloads: true })
            {
                var callResult = result.Result!;
                callResult.Meta ??= [];
                callResult.Meta[McpFiles.ExtensionId] = JsonSerializer.SerializeToNode(
                    new ResultFilesMeta { Downloads = [.. files.Downloads] }, McpFilesJsonContext.Default.ResultFilesMeta);
            }

            return result;
        }
        catch (InputRequiredException)
        {
            asksForInput = true;
            throw;
        }
        finally
        {
            if (owned)
            {
                await ReleaseFromToolAsync(call!, keepForWrap: asksForInput).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// The tool returned: deletes its staged bytes, unless it asked for input (<paramref name="keepForWrap"/>) while the
    /// outer filter waits for the result, which then carries them into the tool's next retry. In a task, or after the
    /// outer filter returned for any other reason, no retry can follow, so they are deleted whatever the tool returned.
    /// </summary>
    private async ValueTask ReleaseFromToolAsync(FileCallState call, bool keepForWrap)
    {
        if (call.ReleaseFromTool(keepForWrap))
        {
            await DeleteStagedAsync(call).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Wraps the tool's later input request in a state that keeps the upload record and the confirmed files. The
    /// staged bytes now belong to that state: they are deleted if no retry uses it. The state gets a fresh lifetime, so
    /// that the user has the full time to answer; that is safe, since the bytes were confirmed and the target cannot
    /// write the slot again. If the state cannot be issued, the bytes are deleted, and the call fails.
    /// </summary>
    private async ValueTask WrapAsync(InputRequiredResult inputRequired, FileCallState call)
    {
        try
        {
            var record = call.Record!;
            var wrapped = record with
            {
                Id = TokenProtector.NewId(),
                ExpiresAt = _store!.TimeProvider.GetUtcNow() + _options.RequestStateLifetime,
                Confirmed = true,
                Inner = inputRequired.RequestState,
                InputResponses = null,
            };

            var protectedState = _state.Protect(wrapped, FilesServerJsonContext.Default.FilesRequestState);
            await _store.OnRequestStateIssuedAsync(ToCleanup(wrapped, toolReturned: true), CancellationToken.None).ConfigureAwait(false);
            inputRequired.RequestState = protectedState;
        }
        catch
        {
            // Without a cleanup (or a state the client gets), nothing would delete the bytes before DeleteExpired.
            await DiscardAsync(call).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>What the store needs to delete the staged bytes of <paramref name="state"/> if no retry uses it.</summary>
    private McpFileUploadCleanup ToCleanup(FilesRequestState state, bool toolReturned = false) => new()
    {
        RequestStateId = state.Id,
        ExpiresAt = state.ExpiresAt,
        DueAt = state.ExpiresAt - _cleanupLead,
        Uploads = [.. state.Files.Select(file => state.ToUpload(file, hasMcpAddress: false))],
        ToolReturned = toolReturned,
    };

    /// <summary>Checks metadata and inline data; returns an upload request, or <see langword="null"/> to run the tool.</summary>
    /// <exception cref="McpFileRejectedException">A file fails a check.</exception>
    private async ValueTask<InputRequiredResult?> InitialCallAsync(
        RequestContext<CallToolRequestParams> request, FileParameter[] parameters, FileCallState call, CancellationToken cancellationToken)
    {
        var toolName = request.Params!.Name;
        var parsed = FileArgumentParser.ParseFiles(request.Params.Arguments, parameters, _options.MaxFilesPerCall);
        call.Files = parsed;

        long inlineTotal = 0;
        var outOfBand = new List<ParsedFile>();
        foreach (var file in parsed)
        {
            byte[] bytes;
            if (FileArgumentParser.IsEmpty(file))
            {
                bytes = [];
            }
            else if (file.Data is null)
            {
                _content.EnsureCheckable(file);
                outOfBand.Add(file);
                continue;
            }
            else
            {
                bytes = FileArgumentParser.DecodeInlineData(file, _options.MaxInlineBytes, ref inlineTotal);
            }

            await _content.CheckAsync(toolName, file, InlineSource(bytes), cancellationToken).ConfigureAwait(false);
            call.Sources[file.Id] = InlineSource(bytes);
        }

        if (outOfBand.Count == 0)
        {
            return null;
        }

        var store = _store ?? throw new McpFileRejectedException($"File '{outOfBand[0].Id}' has no data, and this server accepts files inline only.");
        if (!HasClientSetting(request.JsonRpcRequest, request.Server, "upload"))
        {
            throw MissingClientSetting("upload",
                $"A non-empty file without data requires the 'upload' setting of the '{McpFiles.ExtensionId}' extension.");
        }

        // An upload request is an input_required result, which only 2026-07-28 and later clients retry.
        if (!McpProtocolVersions.IsJuly2026OrLaterProtocolVersion(request.JsonRpcRequest.Context?.ProtocolVersion ?? request.Server.NegotiatedProtocolVersion))
        {
            throw new McpFileRejectedException($"File '{outOfBand[0].Id}' has no data, and out-of-band uploads need protocol revision {McpProtocolVersions.July2026ProtocolVersion} or later.");
        }

        var (principal, authenticated) = PrincipalId(request);
        if (authenticated && principal is null)
        {
            throw new McpFileRejectedException(
                "This server cannot bind an upload to the authenticated user, who has no name identifier, sub or oid claim; send the file inline.");
        }

        // One clock for requestState, ticket and consumed-record expiry: the store's.
        var now = store.TimeProvider.GetUtcNow();
        var id = TokenProtector.NewId();
        var state = new FilesRequestState
        {
            Id = id,
            Tool = toolName,
            ArgumentsHash = CanonicalJson.Hash(request.Params.Arguments),
            Principal = principal,
            ExpiresAt = now + _options.RequestStateLifetime,
            TargetExpiresAt = now + _options.UploadTargetLifetime,
            Files = [.. outOfBand.Select(f => new StagedFile { FileId = f.Id, UploadId = TokenProtector.NewId(), Size = f.Size, MimeType = f.MimeType })],

            // The retry does not repeat the inputResponses of this request, nor the requestState they answer.
            Inner = request.Params.RequestState,
            InputResponses = request.Params.InputResponses is { Count: > 0 } responses
                ? JsonSerializer.SerializeToElement(responses, McpJsonUtilities.DefaultOptions.GetTypeInfo<IDictionary<string, InputResponse>>())
                : null,
        };

        var uploads = new List<UploadTarget>(state.Files.Count);
        var issued = new List<McpFileUpload>(state.Files.Count);
        try
        {
            for (var i = 0; i < state.Files.Count; i++)
            {
                var file = outOfBand[i];
                var upload = state.ToUpload(state.Files[i], call.HasMcpAddress, file.Name, file.Digest);
                var target = await store.CreateTargetAsync(upload, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The upload store issued no target.");
                issued.Add(upload);
                CheckTarget(target, call.HasMcpAddress);
                target.FileId = file.Id;
                if (target.ExpiresAt is null || target.ExpiresAt > state.TargetExpiresAt)
                {
                    target.ExpiresAt = state.TargetExpiresAt;
                }

                uploads.Add(target);
            }

            await store.OnRequestStateIssuedAsync(ToCleanup(state), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // No target reaches the client: delete the slots already issued, so that the store frees what it reserved
            // for them (for example when its limit refused a later file) and their targets accept no write.
            foreach (var upload in issued)
            {
                try
                {
                    await store.DeleteAsync(upload, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Best effort: the store removes expired slots by other means.
                }
            }

            throw;
        }

        return new InputRequiredResult
        {
            RequestState = _state.Protect(state, FilesServerJsonContext.Default.FilesRequestState),
            Meta = new JsonObject
            {
                [McpFiles.ExtensionId] = JsonSerializer.SerializeToNode(new UploadRequestMeta { Uploads = uploads }, McpFilesJsonContext.Default.UploadRequestMeta),
            },
        };
    }

    private static Func<CancellationToken, ValueTask<Stream>> InlineSource(byte[] bytes) =>
        bytes.Length == 0 ? static _ => new(Stream.Null) : _ => new(new MemoryStream(bytes, writable: false));

    /// <summary>Opens the staged bytes of <paramref name="upload"/>, which must still be there.</summary>
    private Func<CancellationToken, ValueTask<Stream>> StagedSource(McpFileUpload upload) =>
        async ct => await _store!.OpenAsync(upload, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"The staged bytes of file '{upload.FileId}' are gone.");

    /// <summary>
    /// A target issued by the store must have a shape the client can accept (including the draft's rules for
    /// <c>form</c> targets), and without an MCP address (stdio and other non-HTTP transports) be a <c>url</c> target
    /// with <c>credentials: "omit"</c>.
    /// </summary>
    private static void CheckTarget(UploadTarget target, bool hasMcpAddress)
    {
        if (ServerTargetChecks.CheckUpload(target, hasMcpAddress) is { } problem)
        {
            throw new InvalidOperationException($"The upload store issued an invalid target: {problem}.");
        }
    }

    /// <summary>
    /// A retry with this filter's <c>requestState</c>: verify the state, compare the call, confirm the bytes, consume
    /// the state, finalize, then restore the inner <c>requestState</c> and <c>inputResponses</c> for the tool.
    /// </summary>
    /// <exception cref="McpFileRejectedException">A file fails a check.</exception>
    private async ValueTask<FilesRequestState> RetryAsync(
        RequestContext<CallToolRequestParams> request, string requestState, FileParameter[] parameters, FileCallState call, CancellationToken cancellationToken)
    {
        var state = _state.Unprotect(requestState, FilesServerJsonContext.Default.FilesRequestState);
        if (state is null || _store is null || state.ExpiresAt < _store.TimeProvider.GetUtcNow() ||
            await _store.IsConsumedAsync(state.Id, cancellationToken).ConfigureAwait(false))
        {
            throw new McpProtocolException("requestState fails verification, has expired, or was already used.", McpErrorCode.InvalidParams);
        }

        var (principal, authenticated) = PrincipalId(request);
        if (state.Tool != request.Params!.Name ||
            state.ArgumentsHash != CanonicalJson.Hash(request.Params.Arguments) ||
            state.Principal != principal ||
            (authenticated && principal is null))
        {
            throw new McpProtocolException("The tool name, arguments, or principal of the retry differ from the requestState.", McpErrorCode.InvalidParams);
        }

        // At most one retry of a requestState reads its staged bytes at a time: concurrent copies of the retry would
        // each read every file before one of them consumes the state. Only one of them could consume it, so refusing
        // the others at once changes no outcome.
        if (!_retrying.TryAdd(state.Id, 0))
        {
            throw new McpProtocolException("Another retry with this requestState is in progress.", McpErrorCode.InvalidParams);
        }

        try
        {
            return await ConfirmAsync(request, state, parameters, call, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _retrying.TryRemove(state.Id, out _);
        }
    }

    /// <summary>Confirms the staged bytes of a verified retry, consumes its state, finalizes, and restores the tool's own state.</summary>
    /// <exception cref="McpFileRejectedException">A file fails a check.</exception>
    private async ValueTask<FilesRequestState> ConfirmAsync(
        RequestContext<CallToolRequestParams> request, FilesRequestState state, FileParameter[] parameters, FileCallState call, CancellationToken cancellationToken)
    {
        var store = _store!;

        // The arguments are those of the initial call, which passed these checks.
        var parsed = FileArgumentParser.ParseFiles(request.Params!.Arguments, parameters, _options.MaxFilesPerCall);
        call.Files = parsed;
        var confirmed = new List<(ParsedFile File, StagedFile Staged, McpFileUpload Upload)>();
        foreach (var file in parsed)
        {
            var staged = state.Files.Find(s => s.FileId == file.Id);
            if (staged is null)
            {
                // Inline data here passed its checks on the initial call, whose arguments the retry repeats.
                call.Sources[file.Id] =
                    file.Data is { } data ? InlineSource(Convert.FromBase64String(data)) :
                    file.Size == 0 ? InlineSource([]) :
                    throw new McpFileRejectedException($"File '{file.Id}' has no data and was not part of the upload request.");
                continue;
            }

            var upload = state.ToUpload(staged, call.HasMcpAddress, file.Name, file.Digest);
            if (!state.Confirmed)
            {
                upload = await ConfirmFileAsync(state, file, staged, upload, cancellationToken).ConfigureAwait(false);
            }

            confirmed.Add((file, staged, upload));
        }

        // Without knowing whether the tool is safe to run twice, accept each requestState once.
        if (!await store.TryConsumeAsync(state.Id, state.ExpiresAt, cancellationToken).ConfigureAwait(false))
        {
            throw ConsumeFailed(state);
        }

        // The bytes now belong to this call: the caller deletes them if anything below fails, or the tool will not run.
        var record = state with { Files = [.. confirmed.Select(c => c.Staged)] };
        call.Record = record;
        call.Staged = [.. confirmed.Select(c => c.Upload)];
        if (!state.Confirmed)
        {
            // Draft retry step 5: finalize what was confirmed, before the tool runs.
            for (var i = 0; i < confirmed.Count; i++)
            {
                var upload = confirmed[i].Upload;
                var handle = await store.FinalizeAsync(upload, cancellationToken).ConfigureAwait(false);
                call.Staged[i] = upload with { Handle = handle };
            }

            call.Record = record = record with
            {
                Files = [.. confirmed.Select((c, i) => c.Staged with { Handle = call.Staged[i].Handle })],
            };
        }

        foreach (var upload in call.Staged)
        {
            call.Sources[upload.FileId!] = StagedSource(upload);
        }

        request.Params.RequestState = state.Inner;
        if (state.InputResponses is { } inputResponses && request.Params.InputResponses is not { Count: > 0 })
        {
            request.Params.InputResponses = inputResponses.Deserialize(McpJsonUtilities.DefaultOptions.GetTypeInfo<IDictionary<string, InputResponse>>());
        }

        return record;
    }

    /// <summary>
    /// Draft retry step 3 for one file: confirms with the store that the bytes arrived, then checks size, digest (by the
    /// store's SHA-256, or by hashing the bytes here) and, if the tool restricts types, the content.
    /// </summary>
    /// <returns>The upload, with the handle the store returned.</returns>
    /// <exception cref="McpFileRejectedException">The file fails a check; the call's bytes are deleted.</exception>
    private async ValueTask<McpFileUpload> ConfirmFileAsync(
        FilesRequestState state, ParsedFile file, StagedFile staged, McpFileUpload upload, CancellationToken cancellationToken)
    {
        var store = _store!;
        try
        {
            var verification = await store.VerifyAsync(upload, cancellationToken).ConfigureAwait(false)
                ?? throw NotArrived(file);
            if (verification.Length != staged.Size)
            {
                throw SizeDiffers(file, staged);
            }

            upload = upload with { Handle = verification.Handle };
            if (file.Digest is not null)
            {
                var sha256 = verification.Sha256;
                if (sha256 is null)
                {
                    using var stream = await store.OpenAsync(upload, cancellationToken).ConfigureAwait(false) ?? throw NotArrived(file);
                    var (length, hash) = await CryptoHelpers.HashAsync(stream, staged.Size, cancellationToken).ConfigureAwait(false);
                    if (length != staged.Size)
                    {
                        throw SizeDiffers(file, staged); // the store's stream disagrees with its own verification
                    }

                    sha256 = McpFiles.Base64Url(hash);
                }

                if (sha256 != file.Digest)
                {
                    throw new McpFileRejectedException($"The bytes of file '{file.Id}' fail the digest check.");
                }
            }

            // Bytes that vanish now fail the file like bytes that never arrived (StagedSource would throw a bug instead).
            await _content.CheckAsync(
                state.Tool,
                file,
                async ct => await store.OpenAsync(upload, ct).ConfigureAwait(false) ?? throw NotArrived(file),
                cancellationToken).ConfigureAwait(false);
            return upload;
        }
        catch (McpFileRejectedException e)
        {
            throw await FailAsync(state, e.Message, cancellationToken).ConfigureAwait(false);
        }
    }

    private static McpFileRejectedException NotArrived(ParsedFile file) =>
        new($"The bytes of file '{file.Id}' have not arrived; the tool did not run.");

    private static McpFileRejectedException SizeDiffers(ParsedFile file, StagedFile staged) =>
        new($"File '{file.Id}' arrived with a size other than the declared {staged.Size} bytes.");

    /// <summary>
    /// Ends the logical call after its bytes failed: the store's <see cref="McpFileUploadStore.OnRetryFailedAsync"/>
    /// consumes the <c>requestState</c>, so that no later retry can use the staged bytes, and only then deletes them. If a
    /// concurrent retry consumed it first, that retry owns the bytes, and this one gets the answer for a consumed
    /// <c>requestState</c>.
    /// </summary>
    /// <returns>The exception to throw: <see cref="McpFileRejectedException"/> with <paramref name="message"/>, once the store has cleaned up as far as it can.</returns>
    private async ValueTask<Exception> FailAsync(FilesRequestState state, string message, CancellationToken cancellationToken)
    {
        try
        {
            if (!await _store!.OnRetryFailedAsync(ToCleanup(state), cancellationToken).ConfigureAwait(false))
            {
                return ConsumeFailed(state);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Best effort, as in DeleteStagedAsync: the client must learn why its file was refused, not that the cleanup failed.
            LogStagedDeleteFailed(_logger, e);
        }

        return new McpFileRejectedException(message);
    }

    /// <summary>
    /// The answer when <see cref="McpFileUploadStore.TryConsumeAsync"/> refuses: the state expired while its bytes were
    /// checked, or another retry used it. Its staged bytes are left alone, since that retry may still read them.
    /// </summary>
    private McpProtocolException ConsumeFailed(FilesRequestState state) =>
        new(state.ExpiresAt < _store!.TimeProvider.GetUtcNow() ? "requestState has expired." : "requestState was already used.", McpErrorCode.InvalidParams);

    [LoggerMessage(EventId = 1, EventName = "FilesHandOffFailed", Level = LogLevel.Error,
        Message = "The upload store could not arrange the cleanup of the staged files handed to a task ({Outcome}).")]
    private static partial void LogHandOffFailed(ILogger logger, string outcome, Exception exception);

    [LoggerMessage(EventId = 2, EventName = "FilesStagedDeleteFailed", Level = LogLevel.Warning,
        Message = "The upload store could not clean up staged files; they stay until it removes expired files.")]
    private static partial void LogStagedDeleteFailed(ILogger logger, Exception exception);
}
