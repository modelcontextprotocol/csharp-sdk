using ModelContextProtocol.Protocol;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace ModelContextProtocol.Client;

/// <summary>Fetches experimental SEP-2127 discovery metadata before an MCP connection.</summary>
/// <remarks>Discovery metadata is advisory. Verify its claims against the live MCP connection.</remarks>
[Experimental(Experimentals.SpecificationFeature_DiagnosticId, Message = Experimentals.ServerCard_Message, UrlFormat = Experimentals.ServerCard_Url)]
public sealed class McpServerCardDiscovery
{
    private static readonly HttpClient s_client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
    });

    private readonly HttpClient _client;
    private readonly bool _redirectsDisabled;

    /// <summary>Creates a discovery client that does not send cookies or follow redirects.</summary>
    public McpServerCardDiscovery()
    {
        _client = s_client;
        _redirectsDisabled = true;
    }

    /// <summary>Creates a discovery client using a caller-owned HTTP client.</summary>
    /// <param name="httpClient">The client that controls credentials, redirects, and other HTTP policy.</param>
    /// <param name="redirectsDisabled">
    /// Set to <see langword="true"/> only when the entire handler pipeline is configured not to
    /// follow redirects. Otherwise no trusted origin is returned, even if the final URL matches.
    /// </param>
    public McpServerCardDiscovery(HttpClient httpClient, bool redirectsDisabled = false)
    {
        Throw.IfNull(httpClient);
        _client = httpClient;
        _redirectsDisabled = redirectsDisabled;
    }

    /// <summary>Fetches and validates a hosted Server Card at a known URL.</summary>
    /// <param name="url">The absolute HTTPS card URL, normally the MCP endpoint plus <c>/server-card</c>. Loopback HTTP is allowed for development.</param>
    /// <param name="entityTag">An optional validator previously returned for this URL.</param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>The card, caching headers, and eligible HTTPS origin. The card is null on a 304 response.</returns>
    public Task<(JsonElement? Card, EntityTagHeaderValue? EntityTag, CacheControlHeaderValue? CacheControl, Uri? TrustedOrigin)> FetchServerCardAsync(
        Uri url, EntityTagHeaderValue? entityTag = null, CancellationToken cancellationToken = default)
    {
        ValidateUrl(url);
        return FetchAsync(url, catalog: false, entityTag, cancellationToken);
    }

    /// <summary>Fetches and validates an AI Catalog.</summary>
    /// <param name="url">An HTTPS origin for well-known discovery, or the full catalog URL. Loopback HTTP is allowed for development.</param>
    /// <param name="entityTag">An optional validator previously returned for this catalog.</param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>The catalog and caching headers. The catalog is null on a 304 response.</returns>
    public async Task<(JsonElement? Catalog, EntityTagHeaderValue? EntityTag, CacheControlHeaderValue? CacheControl)> FetchCatalogAsync(
        Uri url, EntityTagHeaderValue? entityTag = null, CancellationToken cancellationToken = default)
    {
        ValidateUrl(url);
        if (url.AbsolutePath == "/" && url.Query.Length == 0)
        {
            url = new Uri(url, McpServerCard.CatalogPath);
        }

        var (catalog, tag, cacheControl, _) = await FetchAsync(url, catalog: true, entityTag, cancellationToken).ConfigureAwait(false);
        return (catalog, tag, cacheControl);
    }

    /// <summary>Discovers hosted and inline Server Cards listed in a validated AI Catalog.</summary>
    /// <param name="catalog">The catalog to validate and discover from.</param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>One result per Server Card entry in catalog order. Inline cards have no trusted origin. Hosted fetch failures are returned per entry.</returns>
    public async Task<IReadOnlyList<(string Identifier, JsonElement? Card, Uri? TrustedOrigin, Exception? Error)>> DiscoverServerCardsAsync(
        JsonElement catalog, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        McpServerCard.ValidateCatalog(catalog);
        List<(string, JsonElement?, Uri?, Exception?)> results = [];
        foreach (var entry in catalog.GetProperty("entries").EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.GetProperty("type").GetString() != McpServerCard.MediaType)
            {
                continue;
            }

            var identifier = entry.GetProperty("identifier").GetString()!;
            if (entry.TryGetProperty("data", out var card))
            {
                results.Add((identifier, card.Clone(), null, null));
                continue;
            }

            var url = new Uri(entry.GetProperty("url").GetString()!);
            if (!IsAllowedUrl(url))
            {
                results.Add((identifier, null, null, new ArgumentException("Discovery requires HTTPS except on loopback.")));
                continue;
            }

            try
            {
                var (hostedCard, _, _, origin) = await FetchServerCardAsync(url, cancellationToken: cancellationToken).ConfigureAwait(false);
                results.Add((identifier, hostedCard, origin, null));
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException ||
                ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                results.Add((identifier, null, null, ex));
            }
        }

        return results;
    }

    /// <summary>Gets extension information only when the expanded remote URL matches the card's trusted HTTPS origin.</summary>
    /// <param name="remote">The remote from the card whose trusted origin is supplied.</param>
    /// <param name="remoteUrl">The remote's absolute URL after any variable substitutions.</param>
    /// <param name="trustedOrigin">The trusted origin returned for this particular card, or null.</param>
    /// <returns>The remote's extension information, if present and eligible for use.</returns>
    public static JsonElement? GetTrustedExtensionsInfo(JsonElement remote, Uri remoteUrl, Uri? trustedOrigin) =>
        trustedOrigin is { IsAbsoluteUri: true, Scheme: "https" } &&
        remoteUrl is { IsAbsoluteUri: true, Scheme: "https", UserInfo.Length: 0 } &&
        remoteUrl.Port == trustedOrigin.Port &&
        string.Equals(remoteUrl.IdnHost, trustedOrigin.IdnHost, StringComparison.OrdinalIgnoreCase) &&
        remote.ValueKind == JsonValueKind.Object &&
        remote.TryGetProperty("extensionsInfo", out var info) && info.ValueKind == JsonValueKind.Object ? info : null;

    private async Task<(JsonElement?, EntityTagHeaderValue?, CacheControlHeaderValue?, Uri?)> FetchAsync(
        Uri url, bool catalog, EntityTagHeaderValue? entityTag, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new(catalog ? McpServerCard.CatalogMediaType : McpServerCard.MediaType));
        if (entityTag is not null)
        {
            request.Headers.IfNoneMatch.Add(entityTag);
        }

        using var response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (entityTag is not null && response.StatusCode == HttpStatusCode.NotModified)
        {
            return (null, response.Headers.ETag ?? entityTag, response.Headers.CacheControl, null);
        }

        response.EnsureSuccessStatusCode();
#if NET
        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
#else
        using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
#endif
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (catalog)
        {
            McpServerCard.ValidateCatalog(document.RootElement);
        }
        else
        {
            McpServerCard.Validate(document.RootElement);
        }

        // A matching final URL cannot by itself rule out an intervening redirect.
        Uri? origin = !catalog && _redirectsDisabled && url.Scheme == "https" &&
            response.RequestMessage?.RequestUri == url
            ? new Uri(url.GetLeftPart(UriPartial.Authority))
            : null;
        return (document.RootElement.Clone(), response.Headers.ETag, response.Headers.CacheControl, origin);
    }

    private static bool IsAllowedUrl(Uri? url) =>
        url is { IsAbsoluteUri: true, UserInfo.Length: 0, Host.Length: > 0 } &&
        (url.Scheme == "https" || (url.Scheme == "http" && url.IsLoopback));

    private static void ValidateUrl(Uri url)
    {
        if (!IsAllowedUrl(url))
        {
            throw new ArgumentException("Discovery requires an absolute HTTPS URL or a loopback HTTP URL without credentials.", nameof(url));
        }
    }
}
