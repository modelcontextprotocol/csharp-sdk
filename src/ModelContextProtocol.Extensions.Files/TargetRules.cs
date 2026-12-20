namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// The draft's rules for upload and download targets ("Targets" section), shared by the client, which must reject a
/// target that breaks them, and the server, which refuses to issue one.
/// </summary>
internal static class TargetRules
{
    /// <summary><c>Authorization</c>, <c>Cookie</c>, and the Fetch spec's forbidden request headers.</summary>
    private static readonly HashSet<string> s_forbiddenHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization", "Cookie", "Accept-Charset", "Accept-Encoding", "Access-Control-Request-Headers",
        "Access-Control-Request-Method", "Access-Control-Request-Private-Network", "Connection", "Content-Length", "Cookie2",
        "Date", "DNT", "Expect", "Host", "Keep-Alive", "Origin", "Referer", "Set-Cookie", "TE", "Trailer",
        "Transfer-Encoding", "Upgrade", "Via",
    };

    /// <summary>
    /// Forbidden by Fetch only when their value names a forbidden method. The client applies that rule; the server refuses
    /// them in every target it issues.
    /// </summary>
    public static readonly HashSet<string> MethodOverrideHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "X-HTTP-Method", "X-HTTP-Method-Override", "X-Method-Override",
    };

    /// <summary>
    /// Forbidden on <c>path</c> and <c>credentials: "include"</c> targets, with the method override headers and any name
    /// starting with <c>X-Forwarded-</c>.
    /// </summary>
    private static readonly HashSet<string> s_routingHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Forwarded", "X-Original-URL", "X-Rewrite-URL",
    };

    /// <summary>Forbidden on <c>form</c> targets, whose multipart body the client describes itself.</summary>
    public static readonly HashSet<string> FormForbiddenHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Type", "Content-Encoding", "Content-Range", "Content-Digest", "Repr-Digest",
    };

    /// <summary>Headers that .NET sends only with a body, so a download (a <c>GET</c>) cannot carry them.</summary>
    public static readonly HashSet<string> ContentHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Allow", "Content-Disposition", "Content-Encoding", "Content-Language", "Content-Length", "Content-Location",
        "Content-MD5", "Content-Range", "Content-Type", "Expires", "Last-Modified",
    };

    public static bool IsForbiddenHeader(string name) =>
        s_forbiddenHeaders.Contains(name) ||
        name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Sec-", StringComparison.OrdinalIgnoreCase);

    public static bool IsRoutingHeader(string name) =>
        s_routingHeaders.Contains(name) || MethodOverrideHeaders.Contains(name) ||
        name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase);

    /// <summary>Fetch's rule for the method override headers: a comma-separated value is <c>CONNECT</c>, <c>TRACE</c> or <c>TRACK</c>.</summary>
    public static bool NamesForbiddenMethod(string value) =>
        value.Split(',').Any(m => m.Trim(' ', '\t').ToUpperInvariant() is "CONNECT" or "TRACE" or "TRACK");

    /// <summary>An RFC 9110 <c>token</c>.</summary>
    public static bool IsHeaderName(string name) =>
        name.Length > 0 && name.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or
            '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~');

    /// <summary>An RFC 9110 <c>field-value</c> in ASCII: visible characters, space and tab, without leading or trailing whitespace.</summary>
    public static bool IsHeaderValue(string value) =>
        value.All(c => c is (>= ' ' and < '\x7f') or '\t') &&
        (value.Length == 0 || (value[0] is not (' ' or '\t') && value[value.Length - 1] is not (' ' or '\t')));

    /// <summary><c>1*( "/" segment )</c>, where a segment is one or more of <c>A-Za-z0-9-_~.</c> and not <c>.</c> or <c>..</c>.</summary>
    public static bool IsValidPath(string path) =>
        path.Length >= 2 && path[0] == '/' &&
        path.Substring(1).Split('/').All(segment =>
            segment.Length > 0 && segment is not ("." or "..") &&
            segment.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_' or '~' or '.'));

    /// <summary>A form <c>fileField</c> or field name: not empty, without control characters, <c>"</c> or <c>\</c>.</summary>
    public static bool IsFormName(string? name) =>
        !string.IsNullOrEmpty(name) && !name!.Any(c => char.IsControl(c) || c is '"' or '\\');

    /// <summary>A form field value: no CR, LF or NUL.</summary>
    public static bool IsFormValue(string value) => !value.Any(c => c is '\r' or '\n' or '\0');

    /// <summary>A SHA-256 digest in base64url without padding: 43 characters, the last carrying 4 bits of hash and 2 zero bits.</summary>
    public static bool IsSha256Digest(string? value) =>
        value is { Length: 43 } &&
        value.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_') &&
        "AEIMQUYcgkosw048".IndexOf(value[42]) >= 0;
}
