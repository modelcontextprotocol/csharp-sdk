namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// The media types the extension knows: a small extension-to-media-type map (unknown types are
/// <c>application/octet-stream</c>), and the leading bytes of those types whose content can be sniffed.
/// </summary>
internal static class MediaTypes
{
    private const string Zip = "application/zip";
    private static readonly byte[] s_zipSignature = "PK\u0003\u0004"u8.ToArray();

    private static readonly Dictionary<string, string> s_map = new(StringComparer.OrdinalIgnoreCase)
    {
        [".txt"] = "text/plain",
        [".md"] = "text/markdown",
        [".csv"] = "text/csv",
        [".html"] = "text/html",
        [".json"] = "application/json",
        [".xml"] = "application/xml",
        [".pdf"] = "application/pdf",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".svg"] = "image/svg+xml",
        [".zip"] = Zip,
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
    };

    private static readonly Dictionary<string, byte[]> s_signatures = new(StringComparer.OrdinalIgnoreCase)
    {
        ["application/pdf"] = "%PDF-"u8.ToArray(),
        ["application/x-pdf"] = "%PDF-"u8.ToArray(), // an older name
        ["image/png"] = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A],
        ["image/jpeg"] = [0xFF, 0xD8, 0xFF],
        ["image/jpg"] = [0xFF, 0xD8, 0xFF], // a common misspelling
        ["image/gif"] = "GIF8"u8.ToArray(),

        // Office Open XML documents are zip archives.
        [Zip] = s_zipSignature,
        ["application/x-zip-compressed"] = s_zipSignature, // what browsers on Windows declare
        [s_map[".docx"]] = s_zipSignature,
        [s_map[".xlsx"]] = s_zipSignature,
        [s_map[".pptx"]] = s_zipSignature,
    };

    /// <summary>The media type without parameters, in lower case: <c>text/plain</c> for <c>Text/Plain; charset=utf-8</c>.</summary>
    public static string BaseType(string mimeType) => mimeType.Split(';')[0].Trim().ToLowerInvariant();

    public static string FromFileName(string fileName) =>
        s_map.TryGetValue(Path.GetExtension(fileName), out var type) ? type : "application/octet-stream";

    /// <summary>
    /// The bytes a file of the given base media type (such as <c>image/png</c>) or file extension (such as
    /// <c>.png</c>) starts with, or <see langword="null"/> if the type has no known signature.
    /// </summary>
    public static byte[]? Signature(string mediaTypeOrExtension) =>
        mediaTypeOrExtension.StartsWith(".", StringComparison.Ordinal)
            ? s_map.TryGetValue(mediaTypeOrExtension, out var type) ? Signature(type) : null
            : s_signatures.TryGetValue(mediaTypeOrExtension, out var signature) ? signature : null;
}
