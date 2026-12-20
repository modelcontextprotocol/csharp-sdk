using System.Text.Json;

namespace ModelContextProtocol.Extensions.Files;

internal sealed record ParsedFile(FileParameter Parameter, string Id, string? Name, string MimeType, long Size, string? Digest, string? Data);

/// <summary>Reads and checks the file arguments of a call.</summary>
internal static class FileArgumentParser
{
    /// <summary>Reads the file arguments from the raw JSON, so that <c>"data": null</c> is told apart from an absent member.</summary>
    /// <exception cref="McpFileRejectedException">A file argument fails a check.</exception>
    public static List<ParsedFile> ParseFiles(IDictionary<string, JsonElement>? arguments, FileParameter[] parameters, int maxFilesPerCall)
    {
        var parsed = new List<ParsedFile>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var parameter in parameters)
        {
            if (arguments is null || !arguments.TryGetValue(parameter.Name, out var value) || value.ValueKind is JsonValueKind.Null)
            {
                continue;
            }

            if (parameter.IsArray && value.ValueKind != JsonValueKind.Array)
            {
                throw new McpFileRejectedException($"Argument '{parameter.Name}' is not an array of files.");
            }

            IEnumerable<JsonElement> items = parameter.IsArray ? value.EnumerateArray() : [value];
            foreach (var item in items)
            {
                var file = ParseFile(parameter, item);
                if (!ids.Add(file.Id))
                {
                    throw new McpFileRejectedException($"File id '{file.Id}' appears more than once.");
                }

                if (maxFilesPerCall > 0 && ids.Count > maxFilesPerCall)
                {
                    throw new McpFileRejectedException($"The call has more than {maxFilesPerCall} files.");
                }

                parsed.Add(file);
            }
        }

        return parsed;
    }

    private static bool Is(JsonProperty member, string name) => string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Rejects an object whose members the tool could bind differently than this parser reads them: the tool binds
    /// <see cref="FileInput"/> without regard to case, and the last of two equal names wins. So every member named like
    /// one of <paramref name="known"/> must be spelled exactly so, and appear once.
    /// </summary>
    private static void CheckMemberNames(JsonElement value, string[] known, string what)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in value.EnumerateObject())
        {
            if (!seen.Add(member.Name) ||
                (known.FirstOrDefault(name => Is(member, name)) is { } match && !string.Equals(match, member.Name, StringComparison.Ordinal)))
            {
                throw new McpFileRejectedException($"{what} has a duplicate or misspelled member '{member.Name}'.");
            }
        }
    }

    private static readonly string[] FileMembers = ["id", "name", "mimeType", "size", "digest", "data"];
    private static readonly string[] DigestMembers = ["algorithm", "value"];

    private static ParsedFile ParseFile(FileParameter parameter, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new McpFileRejectedException($"Argument '{parameter.Name}' is not a FileInput object.");
        }

        CheckMemberNames(value, FileMembers, $"A file of argument '{parameter.Name}'");

        var id = value.TryGetProperty("id", out var idValue) && idValue.ValueKind == JsonValueKind.String ? idValue.GetString()! : null;
        var mimeType = value.TryGetProperty("mimeType", out var mime) && mime.ValueKind == JsonValueKind.String ? mime.GetString()! : null;
        long? size = value.TryGetProperty("size", out var sizeValue) && sizeValue.ValueKind == JsonValueKind.Number &&
                     sizeValue.TryGetDecimal(out var s) && s >= 0 && s == decimal.Truncate(s) && s <= long.MaxValue ? (long)s : null;
        if (id is null || id.Length is < 1 or > 128 || mimeType is null || size is null)
        {
            throw new McpFileRejectedException($"A file of argument '{parameter.Name}' needs an id of 1 to 128 characters, a mimeType, and a non-negative integer size.");
        }

        string? data = null;
        if (value.TryGetProperty("data", out var dataValue))
        {
            if (dataValue.ValueKind != JsonValueKind.String)
            {
                throw new McpFileRejectedException($"The data of file '{id}' is not a base64 string.");
            }

            // Present, even if empty: a non-empty file with empty data fails the size check, not an upload request.
            data = dataValue.GetString();
        }

        string? digest = null;
        if (value.TryGetProperty("digest", out var digestValue))
        {
            if (digestValue.ValueKind == JsonValueKind.Object)
            {
                CheckMemberNames(digestValue, DigestMembers, $"The digest of file '{id}'");
            }

            if (digestValue.ValueKind != JsonValueKind.Object ||
                !digestValue.TryGetProperty("algorithm", out var algorithm) || algorithm.ValueKind != JsonValueKind.String || algorithm.GetString() != McpFiles.Sha256 ||
                !digestValue.TryGetProperty("value", out var digestText) || digestText.ValueKind != JsonValueKind.String)
            {
                throw new McpFileRejectedException($"The digest of file '{id}' must be {{ \"algorithm\": \"sha-256\", \"value\": \"…\" }}.");
            }

            digest = digestText.GetString();
        }
        else if (parameter.RequireDigest)
        {
            throw new McpFileRejectedException($"File '{id}' needs a digest.");
        }

        var name = value.TryGetProperty("name", out var nameValue) && nameValue.ValueKind == JsonValueKind.String ? nameValue.GetString() : null;
        if (parameter.MaxSize > 0 && size > parameter.MaxSize)
        {
            throw new McpFileRejectedException($"File '{id}' has {size} bytes; the tool accepts at most {parameter.MaxSize}.");
        }

        if (!Accepts(parameter, mimeType, name))
        {
            throw new McpFileRejectedException($"File '{id}' ({mimeType}) is not an accepted type: {string.Join(", ", parameter.Accept)}.");
        }

        return new ParsedFile(parameter, id, name, mimeType, size.Value, digest, data);
    }

    private static bool Accepts(FileParameter parameter, string mimeType, string? name)
    {
        if (!parameter.RestrictsType)
        {
            return true;
        }

        var baseType = MediaTypes.BaseType(mimeType);
        return parameter.Accept.Any(accept => AcceptsOne(accept, baseType, name));
    }

    private static bool AcceptsOne(string accept, string baseType, string? name) =>
        accept switch
        {
            _ when accept.StartsWith(".", StringComparison.Ordinal) => name?.EndsWith(accept, StringComparison.OrdinalIgnoreCase) is true,
            _ when accept.EndsWith("/*", StringComparison.Ordinal) => baseType.StartsWith(accept[..^1], StringComparison.OrdinalIgnoreCase),
            _ => string.Equals(accept, baseType, StringComparison.OrdinalIgnoreCase),
        };

    private static readonly string s_emptySha256 = McpFiles.Base64Url(CryptoHelpers.Sha256([]));

    /// <summary>
    /// Whether the file is empty, with no bytes to transfer: its size is 0, and it has no data or an empty data
    /// string, which is the same empty file.
    /// </summary>
    /// <exception cref="McpFileRejectedException">The file is empty, but its digest is not that of an empty file.</exception>
    public static bool IsEmpty(ParsedFile file)
    {
        if (file.Size != 0 || file.Data is { Length: > 0 })
        {
            return false;
        }

        if (file.Digest is not null && file.Digest != s_emptySha256)
        {
            throw new McpFileRejectedException($"The digest of file '{file.Id}' does not match an empty file.");
        }

        return true;
    }

    /// <summary>
    /// Decodes the inline data of a file and checks it against the declared size and digest, and the call's inline
    /// data against <paramref name="maxInlineBytes"/> in total, of which <paramref name="inlineTotal"/> were used.
    /// </summary>
    /// <exception cref="McpFileRejectedException">The data fails a check.</exception>
    public static byte[] DecodeInlineData(ParsedFile file, long maxInlineBytes, ref long inlineTotal)
    {
        var data = file.Data!;
        if (maxInlineBytes == 0)
        {
            throw new McpFileRejectedException("This server does not accept inline file data.");
        }

        // Bound the decoded size before decoding.
        if ((long)data.Length / 4 * 3 > maxInlineBytes - inlineTotal + 2)
        {
            throw new McpFileRejectedException($"Inline file data exceeds {maxInlineBytes} bytes in total.");
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(data);
        }
        catch (FormatException)
        {
            throw new McpFileRejectedException($"The data of file '{file.Id}' is not valid base64.");
        }

        inlineTotal += bytes.Length;
        if (inlineTotal > maxInlineBytes)
        {
            throw new McpFileRejectedException($"Inline file data exceeds {maxInlineBytes} bytes in total.");
        }

        if (bytes.Length != file.Size)
        {
            throw new McpFileRejectedException($"File '{file.Id}' has {bytes.Length} bytes of data but declares size {file.Size}.");
        }

        if (file.Digest is not null && McpFiles.Base64Url(CryptoHelpers.Sha256(bytes)) != file.Digest)
        {
            throw new McpFileRejectedException($"The digest of file '{file.Id}' does not match its data.");
        }

        return bytes;
    }
}
