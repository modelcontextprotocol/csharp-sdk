using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// The value of a file argument (<c>FileInput</c>).
/// </summary>
/// <remarks>
/// <see cref="Size"/>, <see cref="MimeType"/> and <see cref="Digest"/> are client-asserted. The server checks
/// them against the bytes before the tool runs. A tool parameter of type <see cref="IMcpFile"/> gets the same metadata
/// and can open the confirmed bytes itself.
/// </remarks>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public sealed class FileInput
{
    /// <summary>Gets or sets the file's identifier, 1 to 128 characters, unique within the call.</summary>
    [JsonPropertyName("id")]
    public required string Id { get; set; }

    /// <summary>Gets or sets the file's display name.</summary>
    [JsonPropertyName("name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

    /// <summary>Gets or sets the media type; <c>application/octet-stream</c> if unknown.</summary>
    [JsonPropertyName("mimeType")]
    public required string MimeType { get; set; }

    /// <summary>Gets or sets the decoded size in bytes.</summary>
    [JsonPropertyName("size")]
    [JsonConverter(typeof(FileSizeJsonConverter))]
    public required long Size { get; set; }

    /// <summary>Gets or sets the SHA-256 digest of the bytes.</summary>
    [JsonPropertyName("digest")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FileDigest? Digest { get; set; }

    /// <summary>Gets or sets the base64 bytes for inline transfer; absent for out-of-band transfer and empty files.</summary>
    [JsonPropertyName("data")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Data { get; set; }
}

/// <summary>A digest of a file's bytes.</summary>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public sealed class FileDigest
{
    /// <summary>Gets or sets the algorithm; always <see cref="McpFiles.Sha256"/>.</summary>
    [JsonPropertyName("algorithm")]
    public string Algorithm { get; set; } = McpFiles.Sha256;

    /// <summary>Gets or sets the digest, base64url without padding.</summary>
    [JsonPropertyName("value")]
    public required string Value { get; set; }
}
