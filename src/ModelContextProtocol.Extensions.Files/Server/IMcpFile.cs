using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// A file argument of a tool call, with access to its confirmed bytes. Take it as a tool parameter, alone or as an array,
/// in place of <see cref="FileInput"/>.
/// </summary>
/// <remarks>
/// <para>
/// The client sends a <see cref="FileInput"/> object, and the parameter gets the same schema. When the tool runs, the
/// server has already checked size, digest and, if the tool restricts types, the content type of every file, and
/// <see cref="OpenReadAsync"/> returns those checked bytes, whether the file arrived inline or out of band.
/// </para>
/// <para>
/// Take it as a top-level parameter of a tool created from a method, or an array or list of them. It binds only to a file
/// argument the server checked, with the same id and metadata: anything else, such as a file nested in another argument
/// (unless it repeats a top-level file exactly), fails the call. The server deletes uploaded bytes when the tool returns:
/// read the file before then, or copy it. The metadata is client-asserted: <see cref="MimeType"/> is checked only when
/// the tool restricts types, and <see cref="Name"/> never; use <see cref="SafeName"/> for a file name.
/// </para>
/// <para>
/// It serializes as a <see cref="FileInput"/> without <see cref="FileInput.Data"/>, so that its bytes never reach a log.
/// Deserializing one outside a tool call throws <see cref="JsonException"/>; to test a tool, implement the interface.
/// </para>
/// </remarks>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
[JsonConverter(typeof(McpFileJsonConverter))]
public interface IMcpFile
{
    /// <summary>Gets the file's identifier, unique within the call.</summary>
    string Id { get; }

    /// <summary>Gets the file name the client gave, or <see langword="null"/>. Never use it as a path; see <see cref="SafeName"/>.</summary>
    string? Name { get; }

    /// <summary>Gets <see cref="Name"/> reduced to a single file name that is safe on common file systems.</summary>
    /// <remarks>See <see cref="McpToolFiles.GetSafeName(FileInput)"/>.</remarks>
    string SafeName { get; }

    /// <summary>Gets the media type the client declared.</summary>
    string MimeType { get; }

    /// <summary>Gets the size in bytes, which the server checked against the bytes.</summary>
    long Size { get; }

    /// <summary>Gets the SHA-256 digest the client sent, which the server checked against the bytes, or <see langword="null"/>.</summary>
    FileDigest? Digest { get; }

    /// <summary>
    /// Gets whether the client sent the bytes inline, in <see cref="FileInput.Data"/>, rather than uploading them out of band.
    /// </summary>
    /// <remarks>The bytes and their checks are the same either way; this tells only how they arrived, for diagnostics.</remarks>
    bool IsInline { get; }

    /// <summary>Opens the confirmed bytes of the file.</summary>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>A readable stream the caller disposes.</returns>
    ValueTask<Stream> OpenReadAsync(CancellationToken cancellationToken = default);
}

/// <summary>The server's <see cref="IMcpFile"/>: a checked file argument and the opener of its confirmed bytes.</summary>
internal sealed class BoundMcpFile(FileInput input, Func<CancellationToken, ValueTask<Stream>> open) : IMcpFile
{
    public string Id => input.Id;

    public string? Name => input.Name;

    public string SafeName => McpToolFiles.GetSafeName(input);

    public string MimeType => input.MimeType;

    public long Size => input.Size;

    public FileDigest? Digest => input.Digest;

    public bool IsInline => input.Data is not null;

    public ValueTask<Stream> OpenReadAsync(CancellationToken cancellationToken = default) => open(cancellationToken);
}

/// <summary>
/// Reads an <see cref="IMcpFile"/> as a <see cref="FileInput"/>, binding it to a checked file argument of the running tool
/// call, and writes its metadata.
/// </summary>
/// <remarks>
/// Public because the <see cref="JsonConverterAttribute"/> on <see cref="IMcpFile"/> is honored by an application's own
/// source-generated serializer context only when the converter type is accessible to it.
/// </remarks>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public sealed class McpFileJsonConverter : JsonConverter<IMcpFile>
{
    // A holder, cleared when the tool returns: an execution context captured while it runs (a timer, say) neither keeps
    // the call's bytes alive nor binds to the call later.
    private static readonly AsyncLocal<CallHolder?> s_call = new();

    /// <summary>Runs <paramref name="next"/>, in which the tool reads its arguments, with <paramref name="call"/> as the call to bind to.</summary>
    internal static async ValueTask<T> RunInCallAsync<T>(FileCallState? call, Func<ValueTask<T>> next)
    {
        // A value set in an async method flows only into what it awaits, and is restored for the caller when it returns.
        var holder = new CallHolder { Call = call };
        s_call.Value = holder;
        try
        {
            return await next().ConfigureAwait(false);
        }
        finally
        {
            holder.Call = null;
        }
    }

    /// <inheritdoc/>
    /// <exception cref="JsonException">The file is not a checked file argument of the running tool call.</exception>
    public override IMcpFile Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        Bind(JsonSerializer.Deserialize(ref reader, McpFilesJsonContext.Default.FileInput)!); // JSON null never reaches this converter

    /// <inheritdoc/>
    /// <remarks>Writes the metadata only: inline data would put the file's bytes into whatever serializes the arguments, such as a log.</remarks>
    public override void Write(Utf8JsonWriter writer, IMcpFile value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(
            writer,
            new FileInput { Id = value.Id, Name = value.Name, MimeType = value.MimeType, Size = value.Size, Digest = value.Digest },
            McpFilesJsonContext.Default.FileInput);

    /// <summary>
    /// Binds a file read from the tool's arguments to its confirmed bytes, if it is one of the file arguments the checks ran
    /// on: same id and metadata. Anything else, such as a file nested in another argument, which no check saw, is refused;
    /// a nested exact copy of a checked file binds to the same checked bytes.
    /// </summary>
    private static BoundMcpFile Bind(FileInput input)
    {
        var call = s_call.Value?.Call;
        var match = call?.Files.FirstOrDefault(f => f.Id == input.Id);
        if (call is null || match is null || match.Name != input.Name || match.MimeType != input.MimeType || match.Size != input.Size ||
            match.Digest != input.Digest?.Value || (input.Digest is { } digest && digest.Algorithm != McpFiles.Sha256) ||
            !call.Sources.TryGetValue(input.Id, out var open))
        {
            throw new JsonException(
                $"File '{input.Id}' is not a file argument this server checked. An {nameof(IMcpFile)} binds only to a top-level " +
                "parameter, or an array of them, of a tool created from a method.");
        }

        return new BoundMcpFile(input, open);
    }

    private sealed class CallHolder
    {
        public FileCallState? Call { get; set; }
    }
}
