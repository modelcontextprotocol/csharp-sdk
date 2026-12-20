using System.Diagnostics.CodeAnalysis;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>Options for <see cref="McpFilesClient"/>, which copies them when it is created.</summary>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public sealed class McpFilesClientOptions
{
    private TimeSpan _transferTimeout = TimeSpan.FromMinutes(10);
    private TimeSpan _clockSkew = TimeSpan.FromSeconds(30);
    private long _maxInlineBytes = 4 * 1024 * 1024;
    private long _maxInlineBytesWithoutUpload = 32 * 1024 * 1024;
    private int _maxDownloadsPerResult = 32;
    private long _maxDownloadBytes = 1024L * 1024 * 1024;
    private int _maxPutAttempts = 3;
    private int _maxConcurrentUploads = 4;
    private TimeProvider _timeProvider = TimeProvider.System;

    /// <summary>
    /// Gets or sets the MCP address of the server, as reached after any redirect; <see langword="null"/> on stdio, where
    /// only <c>url</c> targets with <c>credentials: "omit"</c> are accepted. <c>path</c> targets resolve against it.
    /// </summary>
    public Uri? ServerAddress { get; set; }

    /// <summary>
    /// Gets or sets the server's canonical URI, the origin <c>credentials: "include"</c> <c>url</c> targets must have.
    /// Defaults to <see cref="ServerAddress"/>, which it requires.
    /// </summary>
    public Uri? CanonicalUri { get; set; }

    /// <summary>
    /// Gets or sets a callback that returns this server's <c>Authorization</c> header value, attached only to its
    /// <c>credentials: "include"</c> targets. Set it whenever the MCP connection is authenticated.
    /// </summary>
    public Func<CancellationToken, ValueTask<string?>>? GetAuthorizationAsync { get; set; }

    /// <summary>
    /// Gets or sets the HTTP handler for transfers. When <see langword="null"/>, the client creates one without cookies,
    /// credentials, client certificates, proxy or redirects that, on .NET 10 and later, connects only to globally
    /// reachable addresses.
    /// </summary>
    /// <remarks>
    /// A handler you provide is not disposed, and is responsible for the transfer rules the created one enforces: it must
    /// not follow redirects or attach cookies, credentials or client certificates, must refuse addresses that are not
    /// globally reachable when it connects, must use no system proxy (set <c>UseProxy</c> to <see langword="false"/>) or
    /// only a forward proxy that enforces that rule, and must decompress responses. So that targets do not get the host's
    /// trace context and their URLs are not recorded, set <c>ActivityHeadersPropagator</c> of a <c>SocketsHttpHandler</c> to
    /// <see langword="null"/>. Targets are still checked once before the transfer, and a followed redirect fails the transfer.
    /// </remarks>
    public HttpMessageHandler? HttpMessageHandler { get; set; }

    /// <summary>
    /// Gets the operator allowlist of origins (such as <c>https://uploads.example.com</c>) for <c>url</c> targets.
    /// </summary>
    /// <remarks>
    /// When not empty, <c>url</c> targets with <c>credentials: "omit"</c> must use one of these origins. Listed origins
    /// may be private or http on loopback and are not address-checked. An intranet server that issues <c>include</c>
    /// <c>url</c> targets must list its own origin.
    /// </remarks>
    public IList<string> AllowedOrigins { get; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether the netstandard2.0 build may send to <c>url</c> targets with
    /// <c>credentials: "omit"</c> outside <see cref="AllowedOrigins"/>, checking their address only on validation, which
    /// DNS rebinding can get around. No effect on .NET 10 and later or with a custom <see cref="HttpMessageHandler"/>.
    /// Default <see langword="false"/>.
    /// </summary>
    public bool AllowUncheckedConnections { get; set; }

    /// <summary>Gets or sets a value indicating whether to declare <c>upload</c> (out-of-band uploads). Default <see langword="true"/>.</summary>
    public bool Upload { get; set; } = true;

    /// <summary>
    /// Gets or sets the handler that receives a tool result's download targets before the call returns; <c>download</c>
    /// is declared only when it is set. Targets are always removed from results. An exception it throws fails the call,
    /// although the tool ran. For a task (Tasks extension), it runs on the first <c>tasks/get</c> response that carries the
    /// completed result, and not again for that task; if it throws, the next <c>tasks/get</c> runs it again.
    /// </summary>
    public Func<McpFileDownloadContext, CancellationToken, ValueTask>? DownloadHandler { get; set; }

    /// <summary>Gets or sets a value indicating whether to send files out of band even if they fit inline.</summary>
    public bool PreferOutOfBand { get; set; }

    /// <summary>Gets or sets how often a failed <c>PUT</c> transfer is tried, at least 1. Default 3.</summary>
    public int MaxPutAttempts
    {
        get => _maxPutAttempts;
        set
        {
            if (value < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "At least one attempt is needed.");
            }

            _maxPutAttempts = value;
        }
    }

    /// <summary>Gets or sets how many files of one call are uploaded at the same time, at least 1. Default 4.</summary>
    public int MaxConcurrentUploads
    {
        get => _maxConcurrentUploads;
        set
        {
            if (value < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "At least one upload must be allowed.");
            }

            _maxConcurrentUploads = value;
        }
    }

    /// <summary>
    /// Gets or sets the most bytes of added files sent inline in one call when the server accepts uploads; the rest go
    /// out of band. The server's <c>maxInlineBytes</c> always applies. Default 4 MiB.
    /// </summary>
    public long MaxInlineBytes
    {
        get => _maxInlineBytes;
        set
        {
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "The limit must not be negative.");
            }

            _maxInlineBytes = value;
        }
    }

    /// <summary>
    /// Gets or sets the most bytes of added files sent inline in one call when they cannot go out of band. The server's
    /// <c>maxInlineBytes</c> always applies. Default 32 MiB; at most 512 MiB.
    /// </summary>
    public long MaxInlineBytesWithoutUpload
    {
        get => _maxInlineBytesWithoutUpload;
        set
        {
            if (value < 0 || value > 512L * 1024 * 1024)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "The limit must be between 0 and 512 MiB.");
            }

            _maxInlineBytesWithoutUpload = value;
        }
    }

    /// <summary>
    /// Gets or sets how many download targets of one result are offered, at least 1; the rest are counted in
    /// <see cref="McpFileDownloadContext.OmittedCount"/>. Default 32.
    /// </summary>
    public int MaxDownloadsPerResult
    {
        get => _maxDownloadsPerResult;
        set
        {
            if (value < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "At least one download must be allowed.");
            }

            _maxDownloadsPerResult = value;
        }
    }

    /// <summary>Gets or sets the clock that target expiry is checked against. Default <see cref="TimeProvider.System"/>.</summary>
    public TimeProvider TimeProvider
    {
        get => _timeProvider;
        set => _timeProvider = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// Gets or sets how far the server's clock may be behind this client's: a transfer still starts this long after the
    /// target's <c>expiresAt</c>. Default 30 seconds.
    /// </summary>
    public TimeSpan ClockSkew
    {
        get => _clockSkew;
        set
        {
            if (value < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "The allowance must not be negative.");
            }

            _clockSkew = value;
        }
    }

    /// <summary>Gets or sets the largest download accepted, in bytes; 0 means no limit. Default 1 GiB.</summary>
    public long MaxDownloadBytes
    {
        get => _maxDownloadBytes;
        set
        {
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "The limit must not be negative; 0 means no limit.");
            }

            _maxDownloadBytes = value;
        }
    }

    /// <summary>
    /// Gets or sets how long one transfer request (an upload attempt or a download) may run before it fails.
    /// Default 10 minutes; <see cref="Timeout.InfiniteTimeSpan"/> means no limit.
    /// </summary>
    public TimeSpan TransferTimeout
    {
        get => _transferTimeout;
        set
        {
            if (value <= TimeSpan.Zero && value != Timeout.InfiniteTimeSpan)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "The timeout must be positive or infinite.");
            }

            _transferTimeout = value;
        }
    }

    /// <summary>Copies the options, so that later changes to the original do not affect the copy.</summary>
    internal McpFilesClientOptions Clone()
    {
        var copy = new McpFilesClientOptions
        {
            ServerAddress = ServerAddress,
            CanonicalUri = CanonicalUri,
            GetAuthorizationAsync = GetAuthorizationAsync,
            HttpMessageHandler = HttpMessageHandler,
            AllowUncheckedConnections = AllowUncheckedConnections,
            Upload = Upload,
            DownloadHandler = DownloadHandler,
            PreferOutOfBand = PreferOutOfBand,
            MaxPutAttempts = MaxPutAttempts,
            MaxConcurrentUploads = MaxConcurrentUploads,
            MaxDownloadBytes = MaxDownloadBytes,
            MaxInlineBytes = MaxInlineBytes,
            MaxInlineBytesWithoutUpload = MaxInlineBytesWithoutUpload,
            MaxDownloadsPerResult = MaxDownloadsPerResult,
            TransferTimeout = TransferTimeout,
            ClockSkew = ClockSkew,
            TimeProvider = TimeProvider,
        };
        foreach (var origin in AllowedOrigins)
        {
            copy.AllowedOrigins.Add(origin);
        }

        return copy;
    }
}
