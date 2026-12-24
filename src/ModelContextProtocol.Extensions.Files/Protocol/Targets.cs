using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>Where and how the client sends the bytes of one file out of band.</summary>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public sealed class UploadTarget
{
    /// <summary>Gets or sets the <see cref="FileInput.Id"/> of the file.</summary>
    [JsonPropertyName("fileId")]
    public required string FileId { get; set; }

    /// <summary>Gets or sets an absolute https URL. Exactly one of <see cref="Url"/> and <see cref="Path"/> is set.</summary>
    [JsonPropertyName("url")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Url { get; set; }

    /// <summary>Gets or sets a path under the MCP address. Exactly one of <see cref="Url"/> and <see cref="Path"/> is set.</summary>
    [JsonPropertyName("path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Path { get; set; }

    /// <summary>Gets or sets <c>PUT</c> (the default when absent) or <c>POST</c>.</summary>
    [JsonPropertyName("method")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Method { get; set; }

    /// <summary>Gets or sets the form for a <c>multipart/form-data</c> <c>POST</c>.</summary>
    [JsonPropertyName("form")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UploadForm? Form { get; set; }

    /// <summary>Gets or sets headers the client sends with the transfer.</summary>
    [JsonPropertyName("headers")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IDictionary<string, string>? Headers { get; set; }

    /// <summary>Gets or sets <c>omit</c> (the target carries its own authorization) or <c>include</c> (the client attaches its MCP credential).</summary>
    [JsonPropertyName("credentials")]
    public string Credentials { get; set; } = "omit";

    /// <summary>Gets or sets the advisory latest start of the transfer.</summary>
    [JsonPropertyName("expiresAt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>Gets or sets metadata that is not used for the transfer.</summary>
    [JsonPropertyName("_meta")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObject? Meta { get; set; }
}

/// <summary>The form of a <c>multipart/form-data</c> upload.</summary>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public sealed class UploadForm
{
    /// <summary>Gets or sets the fields the client sends before the file, in order.</summary>
    [JsonPropertyName("fields")]
    public IList<UploadFormField> Fields { get; set; } = [];

    /// <summary>Gets or sets the name of the field that carries the file.</summary>
    [JsonPropertyName("fileField")]
    public required string FileField { get; set; }
}

/// <summary>A field of an <see cref="UploadForm"/>.</summary>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public sealed class UploadFormField
{
    /// <summary>Gets or sets the field name.</summary>
    [JsonPropertyName("name")]
    public required string Name { get; set; }

    /// <summary>Gets or sets the field value.</summary>
    [JsonPropertyName("value")]
    public required string Value { get; set; }
}

/// <summary>A file a tool result offers for download.</summary>
/// <remarks>The working group has not reviewed the download shape yet.</remarks>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public sealed class DownloadTarget
{
    /// <summary>Gets or sets the file's display name.</summary>
    [JsonPropertyName("name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

    /// <summary>Gets or sets the media type.</summary>
    [JsonPropertyName("mimeType")]
    public required string MimeType { get; set; }

    /// <summary>Gets or sets the size in bytes.</summary>
    [JsonPropertyName("size")]
    [JsonConverter(typeof(FileSizeJsonConverter))]
    public required long Size { get; set; }

    /// <summary>Gets or sets the SHA-256 digest of the bytes.</summary>
    [JsonPropertyName("digest")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FileDigest? Digest { get; set; }

    /// <summary>Gets or sets an absolute https URL. Exactly one of <see cref="Url"/> and <see cref="Path"/> is set.</summary>
    [JsonPropertyName("url")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Url { get; set; }

    /// <summary>Gets or sets a path under the MCP address. Exactly one of <see cref="Url"/> and <see cref="Path"/> is set.</summary>
    [JsonPropertyName("path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Path { get; set; }

    /// <summary>Gets or sets headers the client sends with the request.</summary>
    [JsonPropertyName("headers")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IDictionary<string, string>? Headers { get; set; }

    /// <summary>Gets or sets <c>omit</c> or <c>include</c>, as for <see cref="UploadTarget.Credentials"/>.</summary>
    [JsonPropertyName("credentials")]
    public string Credentials { get; set; } = "omit";

    /// <summary>Gets or sets the advisory latest start of the download.</summary>
    [JsonPropertyName("expiresAt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>Gets or sets metadata that is not used for the transfer.</summary>
    [JsonPropertyName("_meta")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObject? Meta { get; set; }
}

/// <summary>The extension's entry in the <c>_meta</c> of an <c>input_required</c> result (an upload request).</summary>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public sealed class UploadRequestMeta
{
    /// <summary>Gets or sets one target for each file the client sends out of band.</summary>
    [JsonPropertyName("uploads")]
    public IList<UploadTarget> Uploads { get; set; } = [];
}

/// <summary>The extension's entry in the <c>_meta</c> of a <c>CallToolResult</c>.</summary>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public sealed class ResultFilesMeta
{
    /// <summary>Gets or sets the files offered for download.</summary>
    [JsonPropertyName("downloads")]
    public IList<DownloadTarget> Downloads { get; set; } = [];
}
