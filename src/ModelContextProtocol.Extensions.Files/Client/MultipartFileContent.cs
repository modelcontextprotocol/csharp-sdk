using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// <c>multipart/form-data</c> as the draft requires it: fields in order, then the file as the last part; quoted names,
/// a UTF-8 filename with <c>%22</c>/<c>%0D</c>/<c>%0A</c> escapes and no <c>filename*</c>; a 128-bit random boundary;
/// a known length. Like <see cref="FileBodyContent"/>, it is sent at most once.
/// </summary>
internal sealed class MultipartFileContent : HttpContent
{
    private readonly byte[] _head;
    private readonly byte[] _tail;
    private readonly Stream _file;
    private readonly long _fileLength;
    private int _sent;

    public MultipartFileContent(JsonObject form, Stream file, FileInput input)
    {
        var boundary = "mcp-" + CryptoHelpers.ToHex(CryptoHelpers.RandomBytes(16));
        var head = new StringBuilder();
        foreach (var field in form["fields"]!.AsArray())
        {
            head.Append("--").Append(boundary).Append("\r\n")
                .Append("Content-Disposition: form-data; name=\"").Append(Escape(field!["name"]!.GetValue<string>())).Append("\"\r\n\r\n")
                .Append(field["value"]!.GetValue<string>()).Append("\r\n");
        }

        var mimeType = PartContentType(input.MimeType);
        head.Append("--").Append(boundary).Append("\r\n")
            .Append("Content-Disposition: form-data; name=\"").Append(Escape(form["fileField"]!.GetValue<string>()))
            .Append("\"; filename=\"").Append(Escape(FileName(input.Name))).Append("\"\r\n")
            .Append("Content-Type: ").Append(mimeType).Append("\r\n\r\n");
        _head = Encoding.UTF8.GetBytes(head.ToString());
        _tail = Encoding.UTF8.GetBytes($"\r\n--{boundary}--\r\n");
        _file = file;
        _fileLength = input.Size;
        Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={boundary}");
        Headers.ContentLength = _head.Length + _fileLength + _tail.Length;
    }

    /// <summary>
    /// The file part's <c>Content-Type</c>: the media type as parsed and written back by
    /// <see cref="MediaTypeHeaderValue"/> if it is a valid <c>type/subtype</c>, otherwise <c>application/octet-stream</c>.
    /// </summary>
    internal static string PartContentType(string? mimeType)
    {
        if (mimeType is not null && MediaTypeHeaderValue.TryParse(mimeType, out var parsed) &&
            parsed.MediaType is { } mediaType && mediaType.IndexOf('/') is > 0 and var slash && slash < mediaType.Length - 1)
        {
            var normalized = parsed.ToString();
            if (TargetRules.IsHeaderValue(normalized))
            {
                return normalized;
            }
        }

        return "application/octet-stream";
    }

    private static string Escape(string value) => value.Replace("\"", "%22").Replace("\r", "%0D").Replace("\n", "%0A");

    private static string FileName(string? name)
    {
        var baseName = (name ?? string.Empty).Split('/', '\\')[^1];
        return baseName is "" or "." or ".." ? "file" : baseName;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeAsync(stream, CancellationToken.None);

#if NET
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
        SerializeAsync(stream, cancellationToken);
#endif

    private async Task SerializeAsync(Stream stream, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _sent, 1) != 0)
        {
            throw new BodyResentException();
        }

        await stream.WriteAsync(_head, 0, _head.Length, cancellationToken).ConfigureAwait(false);
        await _file.CopyToAsync(stream, 81920, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(_tail, 0, _tail.Length, cancellationToken).ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _file.Dispose();
        }

        base.Dispose(disposing);
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _head.Length + _fileLength + _tail.Length;
        return true;
    }
}
