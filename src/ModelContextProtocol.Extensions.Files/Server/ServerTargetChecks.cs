namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// The draft's target rules, applied by the server to the targets it issues, so that a misconfigured store or tool
/// fails on the server rather than handing the client a target it must reject (or, worse, one it accepts).
/// </summary>
internal static class ServerTargetChecks
{
    /// <summary>Checks an upload target as the draft's "Targets" section has clients check it; returns why it is invalid, or <see langword="null"/>.</summary>
    public static string? CheckUpload(UploadTarget target, bool hasMcpAddress)
    {
        if (target.Method is not (null or "PUT" or "POST"))
        {
            return "method must be PUT or POST";
        }

        return Check(target.Url, target.Path, target.Credentials, target.Headers, hasMcpAddress) ??
            (target.Form is { } form ? CheckForm(form, target.Method, target.Headers) : null);
    }

    /// <summary>Checks a download target as the draft's "Targets" and "Downloads" sections have clients check it; returns why it is invalid, or <see langword="null"/>.</summary>
    public static string? CheckDownload(DownloadTarget target, bool hasMcpAddress)
    {
        if (Check(target.Url, target.Path, target.Credentials, target.Headers, hasMcpAddress) is { } problem)
        {
            return problem;
        }

        if (string.IsNullOrEmpty(target.MimeType) || target.Size < 0)
        {
            return "a download target needs a media type and a non-negative size";
        }

        if (target.Digest is { } digest && (digest.Algorithm != McpFiles.Sha256 || !TargetRules.IsSha256Digest(digest.Value)))
        {
            return $"digest must have algorithm \"{McpFiles.Sha256}\" and the base64url SHA-256 (43 characters, no padding) as its value";
        }

        foreach (var header in target.Headers ?? new Dictionary<string, string>())
        {
            if (TargetRules.ContentHeaders.Contains(header.Key))
            {
                return $"header '{header.Key}' cannot be sent with a GET";
            }
        }

        return null;
    }

    /// <summary>
    /// A form target needs <c>POST</c>, no content headers, a <c>fileField</c> and field names that are not empty and
    /// have no control character, <c>"</c> or <c>\</c>, no field named <c>fileField</c>, and no CR, LF or NUL in a value.
    /// </summary>
    private static string? CheckForm(UploadForm form, string? method, IDictionary<string, string>? headers)
    {
        if (method != "POST")
        {
            return "a form target needs method POST";
        }

        if (headers?.Keys.FirstOrDefault(TargetRules.FormForbiddenHeaders.Contains) is { } contentHeader)
        {
            return $"header '{contentHeader}' is forbidden on a form target";
        }

        if (!TargetRules.IsFormName(form.FileField))
        {
            return "form fileField must be non-empty, without control characters, '\"' or '\\'";
        }

        if (form.Fields is null)
        {
            return "form fields must be an array";
        }

        foreach (var field in form.Fields)
        {
            if (field is null || !TargetRules.IsFormName(field.Name))
            {
                return "form field names must be non-empty, without control characters, '\"' or '\\'";
            }

            if (field.Name == form.FileField)
            {
                return "a form field name equals fileField";
            }

            if (field.Value is null || !TargetRules.IsFormValue(field.Value))
            {
                return $"the value of form field '{field.Name}' is missing or contains CR, LF or NUL";
            }
        }

        return null;
    }

    /// <summary>
    /// Checks the location and headers of a target; returns why it is invalid, or <see langword="null"/>.
    /// <paramref name="hasMcpAddress"/> is <see langword="false"/> on transports without an MCP address (stdio, streams),
    /// where only <c>url</c> targets with <c>credentials: "omit"</c> are allowed.
    /// </summary>
    public static string? Check(string? url, string? path, string? credentials, IDictionary<string, string>? headers, bool hasMcpAddress)
    {
        if ((url is null) == (path is null))
        {
            return "needs exactly one of url and path";
        }

        if (credentials is not ("omit" or "include"))
        {
            return "credentials must be \"omit\" or \"include\"";
        }

        if (!hasMcpAddress && (path is not null || credentials != "omit"))
        {
            return "a server without an MCP address (stdio and other non-HTTP transports) may issue only url targets with credentials \"omit\"";
        }

        if (url is not null && CheckUrl(url) is { } urlProblem)
        {
            return urlProblem;
        }

        if (path is not null && !TargetRules.IsValidPath(path))
        {
            return "path must be one or more \"/segment\" of ASCII letters, digits, '-', '_', '~' or '.', and no segment may be '.' or '..'";
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in headers ?? new Dictionary<string, string>())
        {
            if (header.Key is null || !TargetRules.IsHeaderName(header.Key) || header.Value is null || !TargetRules.IsHeaderValue(header.Value))
            {
                return $"header '{header.Key}' is not a valid HTTP header";
            }

            if (!names.Add(header.Key))
            {
                return $"header '{header.Key}' appears more than once";
            }

            // Stricter than the client: the method override headers are never issued.
            if (TargetRules.IsForbiddenHeader(header.Key) || TargetRules.MethodOverrideHeaders.Contains(header.Key))
            {
                return $"header '{header.Key}' is forbidden";
            }

            if ((path is not null || credentials == "include") && TargetRules.IsRoutingHeader(header.Key))
            {
                return $"header '{header.Key}' is forbidden on path and include targets";
            }
        }

        return null;
    }

    /// <summary>An absolute https URL without userinfo or fragment; http only on loopback, for development.</summary>
    public static string? CheckUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
        {
            return "url must be absolute, without userinfo or fragment";
        }

        return uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)
            ? null
            : "url must use https (http only on loopback)";
    }
}
