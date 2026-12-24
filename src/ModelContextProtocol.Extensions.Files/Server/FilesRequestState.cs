using System.Text.Json;
using System.Text.Json.Serialization;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>What a <c>requestState</c> binds. Encrypted and authenticated with Data Protection.</summary>
internal sealed record FilesRequestState
{
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("tool")] public required string Tool { get; init; }
    [JsonPropertyName("args")] public required string ArgumentsHash { get; init; }
    [JsonPropertyName("sub")] public string? Principal { get; init; }
    [JsonPropertyName("exp")] public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>When the targets of the upload request stop accepting transfers.</summary>
    [JsonPropertyName("te")] public required DateTimeOffset TargetExpiresAt { get; init; }

    [JsonPropertyName("files")] public required List<StagedFile> Files { get; init; }

    /// <summary>The bytes were confirmed on an earlier retry; this state belongs to a later input request of the tool.</summary>
    [JsonPropertyName("ok")] public bool Confirmed { get; init; }

    /// <summary>The <c>requestState</c> of the tool (or of filters after this one) that this state wraps.</summary>
    [JsonPropertyName("in")] public string? Inner { get; init; }

    /// <summary>The <c>inputResponses</c> of the request that got the upload request, which the retry does not repeat.</summary>
    [JsonPropertyName("ir")] public JsonElement? InputResponses { get; init; }

    /// <summary>The upload of one of this state's files, as the store sees it.</summary>
    public McpFileUpload ToUpload(StagedFile file, bool hasMcpAddress, string? name = null, string? digest = null) => new()
    {
        UploadId = file.UploadId,
        Size = file.Size,
        MimeType = file.MimeType,
        ExpiresAt = ExpiresAt,
        TargetExpiresAt = TargetExpiresAt,
        FileId = file.FileId,
        Name = name,
        Digest = digest,
        ToolName = Tool,
        PrincipalId = Principal,
        HasMcpAddress = hasMcpAddress,
        Handle = file.Handle,
    };
}

internal sealed record StagedFile
{
    [JsonPropertyName("id")] public required string FileId { get; init; }
    [JsonPropertyName("u")] public required string UploadId { get; init; }
    [JsonPropertyName("s")] public required long Size { get; init; }
    [JsonPropertyName("t")] public required string MimeType { get; init; }

    /// <summary>The store's handle of the confirmed bytes, from <see cref="McpFileUploadStore.VerifyAsync"/> or <see cref="McpFileUploadStore.FinalizeAsync"/>.</summary>
    [JsonPropertyName("h")] public string? Handle { get; init; }
}

[JsonSerializable(typeof(FilesRequestState))]
internal sealed partial class FilesServerJsonContext : JsonSerializerContext;
