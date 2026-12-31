using System.Net;
using System.Text.Json.Nodes;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>The client-side checks of the draft's "Targets" section, applied to the raw JSON before any transfer.</summary>
/// <param name="serverAddress">The MCP address of the one server whose targets are checked; <see langword="null"/> on stdio.</param>
/// <param name="canonicalUri">The server's canonical URI, for <c>include</c> url targets; <see langword="null"/> to use <paramref name="serverAddress"/>.</param>
/// <param name="allowedOrigins">The operator allowlist of origins.</param>
/// <param name="policy">How addresses of url targets that are not allowlisted are checked.</param>
internal sealed class TargetValidator(Uri? serverAddress, Uri? canonicalUri, IList<string> allowedOrigins, AddressPolicy policy)
{
    private static readonly HashSet<string> s_uploadMembers = ["fileId", "url", "path", "method", "form", "headers", "credentials", "expiresAt", "_meta"];
    private static readonly HashSet<string> s_downloadMembers = ["name", "mimeType", "size", "digest", "url", "path", "headers", "credentials", "expiresAt", "_meta"];

    /// <summary>Checks a target and resolves the address to send to.</summary>
    /// <returns>The address, and whether the operator trusts it (a <c>path</c> target or an allowlisted origin).</returns>
    public async ValueTask<(Uri Uri, bool Trusted)> ValidateAsync(JsonObject target, bool upload, CancellationToken cancellationToken)
    {
        ValidateShape(target, upload);
        var url = OptionalString(target, "url");
        var path = OptionalString(target, "path");
        var credentials = OptionalString(target, "credentials");

        if (url is not null)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !string.IsNullOrEmpty(uri.UserInfo))
            {
                throw new TargetRejectedException("url is not absolute or has userinfo");
            }

            var allowlisted = IsAllowlisted(uri);
            if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback && allowlisted))
            {
                throw new TargetRejectedException("url is not https");
            }

            if (credentials == "include")
            {
                if (serverAddress is null)
                {
                    throw new TargetRejectedException("include target, but the server has no MCP address (stdio)");
                }

                if (!SameOrigin(uri, canonicalUri ?? serverAddress))
                {
                    throw new TargetRejectedException("include on a url of another origin");
                }
            }

            if (!allowlisted && credentials == "omit" && allowedOrigins.Count > 0)
            {
                throw new TargetRejectedException("origin is not allowed");
            }

            if (!allowlisted && credentials == "omit" && policy == AddressPolicy.AllowlistOnly)
            {
                throw new TargetRejectedException(
                    "origin is not allowlisted, and this build cannot check the address it connects to (see AllowUncheckedConnections)");
            }

            if (!allowlisted && !await IsGloballyReachableAsync(uri, resolveNames: policy != AddressPolicy.CheckedOnConnect, cancellationToken).ConfigureAwait(false))
            {
                throw new TargetRejectedException("url resolves to an address that is not globally reachable");
            }

            return (uri, allowlisted);
        }

        if (serverAddress is null)
        {
            throw new TargetRejectedException("path target, but the server has no MCP address (stdio)");
        }

        if (serverAddress.Scheme != Uri.UriSchemeHttps && !serverAddress.IsLoopback && !IsAllowlisted(serverAddress))
        {
            throw new TargetRejectedException("path target over http on a non-loopback server address");
        }

        // Appended to the MCP address path; the query string is kept, userinfo and fragment are not.
        var resolved = new UriBuilder(serverAddress)
        {
            UserName = string.Empty,
            Password = string.Empty,
            Fragment = string.Empty,
            Path = serverAddress.AbsolutePath.TrimEnd('/') + path,
        };
        return (resolved.Uri, true);
    }

    /// <summary>
    /// Checks everything that does not depend on the server address, the allowlist or DNS: members and their types,
    /// headers, form, <c>expiresAt</c> and the <c>path</c> syntax.
    /// </summary>
    public static void ValidateShape(JsonObject target, bool upload)
    {
        RejectDuplicateMembers(target);

        // A null member counts as absent.
        var allowed = upload ? s_uploadMembers : s_downloadMembers;
        foreach (var member in target)
        {
            if (member.Value is not null && !allowed.Contains(member.Key))
            {
                throw new TargetRejectedException($"unknown member '{member.Key}'");
            }
        }

        // Clients must ignore a target's _meta, whatever its value.

        var url = OptionalString(target, "url");
        var path = OptionalString(target, "path");
        if ((url is null) == (path is null))
        {
            throw new TargetRejectedException("needs exactly one of url and path");
        }

        var credentials = OptionalString(target, "credentials") ?? throw new TargetRejectedException("credentials missing");
        if (credentials is not ("omit" or "include"))
        {
            throw new TargetRejectedException($"credentials '{credentials}' not allowed");
        }

        if (upload)
        {
            _ = OptionalString(target, "fileId") ?? throw new TargetRejectedException("fileId missing");
        }
        else
        {
            _ = OptionalString(target, "mimeType") ?? throw new TargetRejectedException("mimeType missing");
            if (!JsonNodes.TryGetInteger(target["size"], out var size) || size < 0)
            {
                throw new TargetRejectedException("size missing or invalid");
            }

            if (target["digest"] is JsonObject digest)
            {
                foreach (var member in digest)
                {
                    if (member.Value is not null && member.Key is not ("algorithm" or "value"))
                    {
                        throw new TargetRejectedException($"unknown digest member '{member.Key}'");
                    }
                }

                if (OptionalString(digest, "algorithm") != McpFiles.Sha256 || !TargetRules.IsSha256Digest(OptionalString(digest, "value")))
                {
                    throw new TargetRejectedException("digest invalid");
                }
            }
            else if (target["digest"] is not null)
            {
                throw new TargetRejectedException("digest invalid");
            }

            _ = OptionalString(target, "name");
        }

        var method = upload ? OptionalString(target, "method") ?? "PUT" : "GET";
        if (upload && method is not ("PUT" or "POST"))
        {
            throw new TargetRejectedException($"method '{method}' not allowed");
        }

        if (target["expiresAt"] is not null && !Rfc3339.TryParse(OptionalString(target, "expiresAt"), out _))
        {
            throw new TargetRejectedException("expiresAt invalid");
        }

        var headers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (target["headers"] is JsonObject headerObject)
        {
            foreach (var header in headerObject)
            {
                if (header.Value is null)
                {
                    continue;
                }

                var text = header.Value is JsonValue v && v.TryGetValue(out string? s) ? s : throw new TargetRejectedException($"header '{header.Key}' is not a string");
                if (!TargetRules.IsHeaderName(header.Key) || !TargetRules.IsHeaderValue(text))
                {
                    throw new TargetRejectedException($"header '{header.Key}' is not valid");
                }

                if (!upload && TargetRules.ContentHeaders.Contains(header.Key))
                {
                    throw new TargetRejectedException($"header '{header.Key}' cannot be sent with a GET");
                }

                if (TargetRules.IsForbiddenHeader(header.Key))
                {
                    throw new TargetRejectedException($"header '{header.Key}' is forbidden");
                }

                if ((path is not null || credentials == "include") && TargetRules.IsRoutingHeader(header.Key))
                {
                    throw new TargetRejectedException($"header '{header.Key}' is forbidden on path and include targets");
                }

                if (TargetRules.MethodOverrideHeaders.Contains(header.Key) && TargetRules.NamesForbiddenMethod(text))
                {
                    throw new TargetRejectedException($"header '{header.Key}' is forbidden");
                }

                if (!headers.Add(header.Key))
                {
                    throw new TargetRejectedException($"header '{header.Key}' appears more than once");
                }
            }
        }
        else if (target["headers"] is not null)
        {
            throw new TargetRejectedException("headers is not an object");
        }

        if (upload && target["form"] is not null)
        {
            ValidateForm(target["form"], method, headers);
        }

        if (path is not null && !TargetRules.IsValidPath(path))
        {
            throw new TargetRejectedException("path is not valid");
        }
    }

    /// <summary>Rejects a member name that appears twice, in the target or anything in it but its <c>_meta</c>, which clients must ignore.</summary>
    private static void RejectDuplicateMembers(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            if (!JsonNodes.HasUniqueMembers(obj))
            {
                throw new TargetRejectedException("a member appears more than once");
            }

            foreach (var member in obj)
            {
                if (member.Key != "_meta")
                {
                    RejectDuplicateMembers(member.Value);
                }
            }
        }
        else if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                RejectDuplicateMembers(item);
            }
        }
    }

    private static void ValidateForm(JsonNode? node, string method, HashSet<string> headers)
    {
        if (node is not JsonObject form)
        {
            throw new TargetRejectedException("form is not an object");
        }

        if (method != "POST")
        {
            throw new TargetRejectedException("form needs POST");
        }

        if (headers.Any(TargetRules.FormForbiddenHeaders.Contains))
        {
            throw new TargetRejectedException("form target sets a content header");
        }

        foreach (var member in form)
        {
            if (member.Value is not null && member.Key is not ("fields" or "fileField"))
            {
                throw new TargetRejectedException($"unknown form member '{member.Key}'");
            }
        }

        var fileField = OptionalString(form, "fileField") ?? throw new TargetRejectedException("fileField missing");
        CheckFormName(fileField);
        if (form["fields"] is not JsonArray fields)
        {
            throw new TargetRejectedException("fields missing");
        }

        foreach (var field in fields)
        {
            if (field is not JsonObject fieldObject)
            {
                throw new TargetRejectedException("field is not an object");
            }

            foreach (var member in fieldObject)
            {
                if (member.Value is not null && member.Key is not ("name" or "value"))
                {
                    throw new TargetRejectedException($"unknown field member '{member.Key}'");
                }
            }

            var name = OptionalString(fieldObject, "name") ?? throw new TargetRejectedException("field name missing");
            var value = OptionalString(fieldObject, "value") ?? throw new TargetRejectedException("field value missing");
            CheckFormName(name);
            if (name == fileField)
            {
                throw new TargetRejectedException("field name equals fileField");
            }

            if (!TargetRules.IsFormValue(value))
            {
                throw new TargetRejectedException("field value contains CR, LF or NUL");
            }
        }
    }

    private static void CheckFormName(string name)
    {
        if (!TargetRules.IsFormName(name))
        {
            throw new TargetRejectedException($"form name '{name}' is not valid");
        }
    }

    private bool IsAllowlisted(Uri uri) =>
        allowedOrigins.Any(o => Uri.TryCreate(o, UriKind.Absolute, out var origin) && SameOrigin(origin, uri));

    private static bool SameOrigin(Uri a, Uri b) =>
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase) &&
        a.Port == b.Port;

    /// <summary>
    /// Checks an IP literal against the special-purpose registries; a name is resolved and checked only with
    /// <paramref name="resolveNames"/>, since otherwise the connection checks the address it connects to.
    /// </summary>
    private static async ValueTask<bool> IsGloballyReachableAsync(Uri uri, bool resolveNames, CancellationToken cancellationToken)
    {
        IPAddress[] addresses;
        try
        {
            if (IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var literal))
            {
                addresses = [literal];
            }
            else if (!resolveNames)
            {
                return true;
            }
            else
            {
                addresses = await GetHostAddressesAsync(uri.IdnHost, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Any resolution failure means the name is not reachable.
            return false;
        }

        return addresses.Length > 0 && addresses.All(SpecialPurposeAddresses.IsGloballyReachable);
    }

#if NET
    private static Task<IPAddress[]> GetHostAddressesAsync(string host, CancellationToken cancellationToken) => Dns.GetHostAddressesAsync(host, cancellationToken);
#else
    private static Task<IPAddress[]> GetHostAddressesAsync(string host, CancellationToken cancellationToken) => Dns.GetHostAddressesAsync(host);
#endif

    private static string? OptionalString(JsonObject obj, string name) =>
        obj[name] switch
        {
            null => null,
            JsonValue v when v.TryGetValue(out string? s) => s,
            _ => throw new TargetRejectedException($"'{name}' is not a string"),
        };
}

internal sealed class TargetRejectedException(string reason) : Exception($"Target rejected: {reason}.");

/// <summary>How a <see cref="TargetValidator"/> checks the address of a url target that is not allowlisted.</summary>
internal enum AddressPolicy
{
    /// <summary>Every connection checks its address (the created handler on .NET); only IP literals are checked up front.</summary>
    CheckedOnConnect,

    /// <summary>The name is resolved and checked when the target is validated (a caller-supplied handler, or an explicit opt-in).</summary>
    CheckedOnValidation,

    /// <summary>The connection cannot be checked: <c>omit</c> url targets must be allowlisted (the created handler on netstandard2.0).</summary>
    AllowlistOnly,
}
