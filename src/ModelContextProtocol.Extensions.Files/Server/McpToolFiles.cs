using System.Diagnostics.CodeAnalysis;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// Per-call access to download targets, and to the confirmed bytes of <see cref="FileInput"/> parameters. Take it as a
/// tool parameter; it is resolved from the request's services.
/// </summary>
/// <remarks>
/// A tool that only reads files does not need it: take <see cref="IMcpFile"/> parameters, which open their bytes
/// themselves. For a tool created with <c>McpServerTool.Create</c>, set <c>McpServerToolCreateOptions.Services</c>. The
/// <see cref="FileInput"/> metadata is client-asserted: <see cref="FileInput.MimeType"/> is checked only when the tool
/// restricts types, and <see cref="FileInput.Name"/> never; use <see cref="GetSafeName(FileInput)"/>.
/// </remarks>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public sealed class McpToolFiles
{
    private readonly List<DownloadTarget> _downloads = [];
    private IReadOnlyDictionary<string, Func<CancellationToken, ValueTask<Stream>>> _sources =
        new Dictionary<string, Func<CancellationToken, ValueTask<Stream>>>();

    /// <summary>Gets a value indicating whether the request declared <c>download</c>, so that the result can offer download targets.</summary>
    public bool ClientAcceptsDownloads { get; internal set; }

    internal IReadOnlyList<DownloadTarget> Downloads => _downloads;

    /// <summary>Opens the confirmed bytes of a file argument.</summary>
    /// <param name="file">The file argument.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>A readable stream the caller disposes.</returns>
    /// <exception cref="InvalidOperationException">The file is not an argument of this call.</exception>
    public ValueTask<Stream> OpenReadAsync(FileInput file, CancellationToken cancellationToken = default)
    {
        Throw.IfNull(file);
        return _sources.TryGetValue(file.Id, out var open)
            ? open(cancellationToken)
            : throw new InvalidOperationException($"File '{file.Id}' is not a confirmed file argument of this call.");
    }

    /// <summary>Adds a download target to the result's <c>_meta</c>. Requires <see cref="ClientAcceptsDownloads"/>.</summary>
    /// <param name="target">The target, issued by your storage once the file can be fetched.</param>
    /// <exception cref="InvalidOperationException">
    /// The request did not declare <c>download</c>, or calls share this instance, because <c>McpServerOptions.ScopeRequests</c> is disabled.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// The target breaks a rule of the draft, or the call did not arrive over Streamable HTTP and the target is not a
    /// <c>url</c> target with <c>credentials: "omit"</c>.
    /// </exception>
    /// <remarks>Describe the file in the result's content as well; a client may not fetch it.</remarks>
    public void AddDownload(DownloadTarget target)
    {
        Throw.IfNull(target);
        if (_shared)
        {
            throw new InvalidOperationException(
                $"This {nameof(McpToolFiles)} is shared between calls, so a download could reach another call. Keep {nameof(Server.McpServerOptions)}.{nameof(Server.McpServerOptions.ScopeRequests)} enabled.");
        }

        if (!ClientAcceptsDownloads)
        {
            throw new InvalidOperationException("The request did not declare the 'download' setting of the files extension.");
        }

        if (ServerTargetChecks.CheckDownload(target, HasMcpAddress) is { } problem)
        {
            throw new ArgumentException($"Invalid download target: {problem}.", nameof(target));
        }

        _downloads.Add(target);
    }

    private int _claimed;
    private volatile bool _shared;

    /// <summary>Whether the call arrived over Streamable HTTP; otherwise only <c>url</c> targets with <c>credentials: "omit"</c> are allowed.</summary>
    internal bool HasMcpAddress { get; set; }

    /// <summary>
    /// Reduces the client-asserted <see cref="FileInput.Name"/> to a single file name that is safe on common file
    /// systems: no directory parts, reserved or control characters, or device names; at most 255 characters; <c>file</c>
    /// when nothing is left.
    /// </summary>
    /// <param name="file">The file argument.</param>
    /// <returns>A non-empty file name without directory parts.</returns>
    /// <remarks>The client still chose it: it can collide with an existing file, and its extension need not match the content.</remarks>
    public static string GetSafeName(FileInput file)
    {
        Throw.IfNull(file);
        var name = file.Name ?? string.Empty;
        name = name.Substring(Math.Max(name.LastIndexOf('/'), name.LastIndexOf('\\')) + 1);

        var builder = new System.Text.StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (!char.IsControl(c) && c is not ('<' or '>' or ':' or '"' or '|' or '?' or '*') &&
                System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) is not (System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator))
            {
                builder.Append(c);
            }
        }

        name = builder.ToString().Trim().Trim('.', ' ');
        if (name.Length > 255)
        {
            var dot = name.LastIndexOf('.');
            var extension = dot > 0 && name.Length - dot <= 16 ? name.Substring(dot) : string.Empty;
            name = name.Substring(0, 255 - extension.Length).TrimEnd('.', ' ') + extension;
        }

        // CON, PRN, AUX, NUL, COM1-9 and LPT1-9, also with an extension, name devices on Windows.
        var stem = (name.IndexOf('.') is var first and >= 0 ? name.Substring(0, first) : name).TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && stem[3] is >= '0' and <= '9'))
        {
            name = "_" + name;
        }

        return name.Length == 0 ? "file" : name;
    }

    /// <summary>Takes this instance for one call; <see langword="false"/> if another call already has it.</summary>
    internal bool TryClaim() => Interlocked.Exchange(ref _claimed, 1) == 0;

    /// <summary>A second call runs with this instance: refuses every further download, whichever call adds it.</summary>
    internal void MarkShared() => _shared = true;

    internal void Attach(IReadOnlyDictionary<string, Func<CancellationToken, ValueTask<Stream>>> sources) => _sources = sources;
}
