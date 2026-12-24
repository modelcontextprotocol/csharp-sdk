namespace ModelContextProtocol.Extensions.Files;

/// <summary>What the outer filter hands to the inner one through the request's items.</summary>
/// <remarks>
/// Exactly one party owns the staged bytes of a call at a time and must delete them or hand them on. The transitions,
/// each under a lock:
/// <list type="bullet">
/// <item><c>Call</c> to <c>Tool</c>: the inner filter takes them while the outer one waits (<see cref="ClaimForTool"/>).</item>
/// <item><c>Call</c> to <c>HandedOff</c>: the outer filter returned before the tool started, for example with a task (<see cref="Settle"/>).</item>
/// <item><c>HandedOff</c> to <c>Detached</c>: the tool started later and won them back from the cleanup (<see cref="TakeBackFromHandOff"/>).</item>
/// <item><c>Tool</c> to <c>Detached</c>: the outer filter returned while the tool still runs (<see cref="Settle"/>).</item>
/// <item><c>Tool</c> to <c>AwaitingWrap</c>: the tool asked for input while the outer filter waits (<see cref="ReleaseFromTool"/>).</item>
/// <item><c>Call</c> or <c>AwaitingWrap</c> to <c>Wrapped</c>: the outer filter wrapped the input request (<see cref="Settle"/>).</item>
/// <item>Any owner to <c>Discarded</c>: the owner deleted them.</item>
/// </list>
/// </remarks>
internal sealed class FileCallState
{
    private enum Owner
    {
        Call,
        Tool,
        HandedOff,
        Discarded,
        AwaitingWrap,
        Wrapped,

        /// <summary>The tool runs without the outer filter waiting (in a task); the inner filter deletes the bytes when it returns.</summary>
        Detached,
    }

    /// <summary>What the outer filter must do with the staged bytes once it has its outcome.</summary>
    public enum Settlement
    {
        None,
        Wrap,
        HandOff,
        Delete,
    }

    /// <summary>What the inner filter found when it went to take the staged bytes.</summary>
    public enum ToolClaim
    {
        Owned,

        /// <summary>A cleanup owns them; the tool may win them back with <see cref="TakeBackFromHandOff"/>.</summary>
        HandedOff,

        /// <summary>Deleted, or owned by a wrapped input request: the tool must not run.</summary>
        Gone,
    }

    private readonly object _gate = new();
    private Owner _owner;

    public Dictionary<string, Func<CancellationToken, ValueTask<Stream>>> Sources { get; } = new(StringComparer.Ordinal);

    /// <summary>The file arguments the checks ran on, as the tool receives them; an <see cref="IMcpFile"/> binds only to one of these.</summary>
    public IReadOnlyList<ParsedFile> Files { get; set; } = [];

    /// <summary>Whether the call arrived over Streamable HTTP, which has an MCP address for <c>path</c> targets.</summary>
    public bool HasMcpAddress { get; init; }

    /// <summary>The confirmed uploads; <see langword="null"/> without out-of-band files.</summary>
    public List<McpFileUpload>? Staged { get; set; }

    /// <summary>The state the uploads were confirmed under, for a later input request of the tool.</summary>
    public FilesRequestState? Record { get; set; }

    /// <summary>The id a cleanup and a late-starting tool compete for after a hand-off.</summary>
    public string HandoffId { get; } = TokenProtector.NewId();

    public DateTimeOffset HandoffExpiresAt { get; set; }

    /// <summary>
    /// The outer filter has its outcome: an input request to wrap, an alternate result that runs the tool later or never
    /// (<paramref name="handOff"/>), or neither.
    /// </summary>
    public Settlement Settle(bool inputRequired, bool handOff)
    {
        lock (_gate)
        {
            (_owner, var settlement) = _owner switch
            {
                Owner.Call or Owner.AwaitingWrap when inputRequired => (Owner.Wrapped, Settlement.Wrap),
                Owner.Call when handOff => (Owner.HandedOff, Settlement.HandOff),

                // Also a tool's input request that a filter in between replaced: nothing wraps it.
                Owner.Call or Owner.AwaitingWrap => (Owner.Discarded, Settlement.Delete),
                Owner.Tool => (Owner.Detached, Settlement.None),
                var owner => (owner, Settlement.None),
            };

            return settlement;
        }
    }

    public ToolClaim ClaimForTool()
    {
        lock (_gate)
        {
            switch (_owner)
            {
                case Owner.Call:
                    _owner = Owner.Tool;
                    return ToolClaim.Owned;

                case Owner.HandedOff:
                    return ToolClaim.HandedOff;

                default:
                    return ToolClaim.Gone;
            }
        }
    }

    public void TakeBackFromHandOff()
    {
        lock (_gate)
        {
            _owner = Owner.Detached;
        }
    }

    /// <summary>
    /// The tool returned. If it asked for input while the outer filter waits (<paramref name="keepForWrap"/>), the outer
    /// filter gets the bytes to wrap; otherwise they are discarded. Returns whether the caller must delete them.
    /// </summary>
    public bool ReleaseFromTool(bool keepForWrap)
    {
        lock (_gate)
        {
            if (keepForWrap && _owner == Owner.Tool)
            {
                _owner = Owner.AwaitingWrap;
                return false;
            }

            _owner = Owner.Discarded;
            return true;
        }
    }

    public void MarkDiscarded()
    {
        lock (_gate)
        {
            _owner = Owner.Discarded;
        }
    }
}
