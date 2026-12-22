using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Microsoft.AspNetCore.Builder;

/// <summary>Maps opt-in HTTP endpoints for experimental SEP-2127 discovery.</summary>
public static class McpServerCardEndpointRouteBuilderExtensions
{
    /// <summary>Serves a public Server Card, normally at the Streamable HTTP route plus <c>/server-card</c>.</summary>
    /// <param name="endpoints">The application's endpoint route builder.</param>
    /// <param name="pattern">The route where the card is hosted.</param>
    /// <param name="card">The public Server Card document, validated when the route is mapped.</param>
    /// <returns>A builder for additional endpoint conventions.</returns>
    [Experimental(Experimentals.SpecificationFeature_DiagnosticId, Message = Experimentals.ServerCard_Message, UrlFormat = Experimentals.ServerCard_Url)]
    public static IEndpointConventionBuilder MapMcpServerCard(
        this IEndpointRouteBuilder endpoints, [StringSyntax("Route")] string pattern, JsonElement card)
    {
        McpServerCard.Validate(card);
        var representation = new Representation(card);
        return MapDocument(endpoints, pattern, McpServerCard.MediaType, _ => representation);
    }

    /// <summary>Serves a public Server Card generated for the request.</summary>
    /// <param name="endpoints">The application's endpoint route builder.</param>
    /// <param name="pattern">The route where the card is hosted.</param>
    /// <param name="createCard">Creates a public card from trusted configuration. The result is validated before serving.</param>
    /// <returns>A builder for additional endpoint conventions.</returns>
    [Experimental(Experimentals.SpecificationFeature_DiagnosticId, Message = Experimentals.ServerCard_Message, UrlFormat = Experimentals.ServerCard_Url)]
    public static IEndpointConventionBuilder MapMcpServerCard(
        this IEndpointRouteBuilder endpoints, [StringSyntax("Route")] string pattern, Func<HttpContext, JsonElement> createCard)
    {
        ArgumentNullException.ThrowIfNull(createCard);
        return MapDocument(endpoints, pattern, McpServerCard.MediaType, context =>
        {
            var card = createCard(context);
            McpServerCard.Validate(card);
            return new Representation(card);
        });
    }

    /// <summary>Serves the domain-wide public AI Catalog at <c>/.well-known/ai-catalog.json</c>.</summary>
    /// <param name="endpoints">The application's root endpoint route builder.</param>
    /// <param name="catalog">The public AI Catalog document, validated when the route is mapped.</param>
    /// <returns>A builder for additional endpoint conventions.</returns>
    [Experimental(Experimentals.SpecificationFeature_DiagnosticId, Message = Experimentals.ServerCard_Message, UrlFormat = Experimentals.ServerCard_Url)]
    public static IEndpointConventionBuilder MapMcpAiCatalog(this IEndpointRouteBuilder endpoints, JsonElement catalog)
    {
        McpServerCard.ValidateCatalog(catalog);
        var representation = new Representation(catalog);
        return MapDocument(endpoints, McpServerCard.CatalogPath, McpServerCard.CatalogMediaType, _ => representation);
    }

    private static IEndpointConventionBuilder MapDocument(
        IEndpointRouteBuilder endpoints, string pattern, string mediaType, Func<HttpContext, Representation> getRepresentation)
    {
        return endpoints.MapMethods(pattern, [HttpMethods.Get, HttpMethods.Options], async context =>
        {
            var response = context.Response;
            response.Headers.AccessControlAllowOrigin = "*";
            response.Headers.AccessControlAllowMethods = HttpMethods.Get;
            response.Headers.AccessControlAllowHeaders = "Content-Type, If-None-Match";
            response.Headers.AccessControlExposeHeaders = "ETag";

            if (HttpMethods.IsOptions(context.Request.Method))
            {
                response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }

            var representation = getRepresentation(context);
            response.Headers.CacheControl = "public, max-age=3600";
            response.GetTypedHeaders().ETag = representation.EntityTag;
            if (context.Request.GetTypedHeaders().IfNoneMatch.Any(candidate =>
                candidate.Equals(EntityTagHeaderValue.Any) || candidate.Compare(representation.EntityTag, useStrongComparison: false)))
            {
                response.StatusCode = StatusCodes.Status304NotModified;
                return;
            }

            response.ContentType = mediaType;
            response.ContentLength = representation.Body.Length;
            await response.Body.WriteAsync(representation.Body, context.RequestAborted).ConfigureAwait(false);
        });
    }

    private sealed class Representation(JsonElement document)
    {
        public byte[] Body { get; } = Encoding.UTF8.GetBytes(document.GetRawText());

        public EntityTagHeaderValue EntityTag => field ??= new($"\"{Convert.ToHexString(SHA256.HashData(Body))}\"");
    }
}
