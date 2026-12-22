using ModelContextProtocol.Protocol;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ModelContextProtocol.Client;

/// <summary>Fetches experimental SEP-2127 discovery metadata before an MCP connection.</summary>
/// <remarks>Discovery metadata is advisory. Use the live MCP connection as the authority for runtime behavior.</remarks>
[Experimental(Experimentals.SpecificationFeature_DiagnosticId, Message = Experimentals.ServerCard_Message, UrlFormat = Experimentals.ServerCard_Url)]
public static class McpServerCardDiscovery
{
    private static readonly HttpClient s_client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
    })
    {
        MaxResponseContentBufferSize = 1024 * 1024,
    };

    /// <summary>Fetches the domain-wide AI Catalog, removing extension information from inline Server Cards.</summary>
    /// <param name="origin">An HTTPS URL on the domain to discover. Loopback HTTP is allowed for development.</param>
    /// <param name="entityTag">An optional validator previously returned for this catalog URL.</param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>The catalog and caching headers. The document is null only when the server returns 304 Not Modified.</returns>
    public static Task<(JsonElement? Document, EntityTagHeaderValue? EntityTag, CacheControlHeaderValue? CacheControl)> FetchCatalogAsync(
        Uri origin, EntityTagHeaderValue? entityTag = null, CancellationToken cancellationToken = default)
    {
        ValidateUrl(origin);
        return FetchAsync(s_client, new Uri(origin, McpServerCard.CatalogPath), catalog: true, entityTag, cancellationToken);
    }

    /// <summary>Fetches a hosted Server Card at the URL advertised by an AI Catalog.</summary>
    /// <param name="url">The hosted HTTPS URL. Loopback HTTP is allowed for development.</param>
    /// <param name="entityTag">An optional validator previously returned for this card URL.</param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>The card and caching headers. The document is null only when the server returns 304 Not Modified.</returns>
    /// <remarks>
    /// Extension information is retained only for an untemplated remote on the card's HTTPS origin,
    /// and only if the request never crossed origins. Validators are not returned across origins.
    /// </remarks>
    public static Task<(JsonElement? Document, EntityTagHeaderValue? EntityTag, CacheControlHeaderValue? CacheControl)> FetchServerCardAsync(
        Uri url, EntityTagHeaderValue? entityTag = null, CancellationToken cancellationToken = default)
    {
        ValidateUrl(url);
        return FetchAsync(s_client, url, catalog: false, entityTag, cancellationToken);
    }

    private static async Task<(JsonElement? Document, EntityTagHeaderValue? EntityTag, CacheControlHeaderValue? CacheControl)> FetchAsync(
        HttpClient client, Uri url, bool catalog, EntityTagHeaderValue? entityTag, CancellationToken cancellationToken)
    {
        bool sameOrigin = true;
        var current = url;

        for (int redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.Accept.Add(new(catalog ? McpServerCard.CatalogMediaType : McpServerCard.MediaType));
            if (sameOrigin && entityTag is not null)
            {
                request.Headers.IfNoneMatch.Add(entityTag);
            }

            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                if (redirects == 5 || response.Headers.Location is not Uri location ||
                    !Uri.TryCreate(current, location, out var next) || !IsAllowedUrl(next) ||
                    (current.Scheme == "https" && next.Scheme != "https"))
                {
                    throw new HttpRequestException("The discovery endpoint returned an invalid or excessive redirect.");
                }

                sameOrigin &= HasSameOrigin(url, next);
                current = next;
                continue;
            }

            if (response.StatusCode == HttpStatusCode.NotModified && sameOrigin && entityTag is not null)
            {
                return (null, response.Headers.ETag ?? entityTag, response.Headers.CacheControl);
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
                var filtered = (JsonObject)JsonNode.Parse(document.RootElement.GetRawText())!;
                foreach (var entry in filtered["entries"]!.AsArray())
                {
                    if ((string?)entry!["type"] == McpServerCard.MediaType && entry["data"] is JsonObject card)
                    {
                        FilterExtensionInfo(card, trustedOrigin: null);
                    }
                }

                return (ToElement(filtered), sameOrigin ? response.Headers.ETag : null, response.Headers.CacheControl);
            }

            McpServerCard.Validate(document.RootElement);
            var hostedCard = (JsonObject)JsonNode.Parse(document.RootElement.GetRawText())!;
            FilterExtensionInfo(hostedCard, sameOrigin && current.Scheme == "https" ? current : null);
            return (ToElement(hostedCard), sameOrigin ? response.Headers.ETag : null, response.Headers.CacheControl);
        }
    }

    private static void FilterExtensionInfo(JsonObject card, Uri? trustedOrigin)
    {
        if (card["remotes"] is not JsonArray remotes)
        {
            return;
        }

        foreach (var item in remotes)
        {
            var remote = item!.AsObject();
            var address = (string)remote["url"]!;
            if (trustedOrigin is null || address.IndexOfAny(['{', '}']) >= 0 ||
                !McpServerCard.TryGetHttpUri(address, out var url) || !HasSameOrigin(trustedOrigin, url))
            {
                remote.Remove("extensionsInfo");
            }
        }
    }

    private static JsonElement ToElement(JsonObject value)
    {
        using var document = JsonDocument.Parse(value.ToJsonString());
        return document.RootElement.Clone();
    }

    private static bool HasSameOrigin(Uri left, Uri right) =>
        left.Scheme == right.Scheme && left.Port == right.Port &&
        string.Equals(left.IdnHost, right.IdnHost, StringComparison.OrdinalIgnoreCase);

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
