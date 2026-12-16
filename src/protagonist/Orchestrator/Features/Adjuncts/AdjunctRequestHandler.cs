using System.Net;
using System.Threading.Tasks;
using DLCS.AWS.S3;
using DLCS.AWS.S3.Models;
using DLCS.Model.Assets;
using DLCS.Web.Auth;
using DLCS.Web.Requests.AssetDelivery;
using DLCS.Web.Response;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orchestrator.Assets;
using Orchestrator.Infrastructure;
using Orchestrator.Infrastructure.ReverseProxy;
using Orchestrator.Settings;

namespace Orchestrator.Features.Adjuncts;

public class AdjunctRequestHandler(
    ILogger<AdjunctRequestHandler> logger,
    AssetRequestProcessor assetRequestProcessor,
    IStorageKeyGenerator storageKeyGenerator,
    S3ProxyPathGenerator proxyPathGenerator,
    IAssetPathGenerator assetPathGenerator,
    AdjunctContentSigner contentSigner,
    IOptions<OrchestratorSettings> orchestratorOptions)
{
    private const string PrivateCacheControl = "private, max-age=600";
    private const string NoStoreCacheControl = "private, no-store";

    /// <summary>
    /// Handle /adjuncts/ request, returning object detailing operation that should be carried out.
    /// </summary>
    /// <param name="httpContext">Incoming <see cref="HttpContext"/> object</param>
    /// <param name="signedRoute">
    /// If true, the request is for /adjuncts-content/, which API redirects '/content' requests to. These must have a
    /// valid signature, and are served without access control.
    /// </param>
    /// <returns><see cref="IProxyActionResult"/> object containing downstream target</returns>
    public async Task<IProxyActionResult> HandleRequest(HttpContext httpContext, bool signedRoute = false)
    {
        if (signedRoute)
        {
            // Signed responses bypass access control so mustn't be stored by any cache layer, whatever the outcome.
            // The signed URL mustn't be sent on as the Referer of any requests made by content displayed in a browser.
            // Set when the response starts, so these replace any headers set while serving the adjunct
            httpContext.Response.OnStarting(() =>
            {
                httpContext.Response.Headers.CacheControl = NoStoreCacheControl;
                httpContext.Response.Headers["Referrer-Policy"] = "no-referrer";
                return Task.CompletedTask;
            });
        }

        var (adjunctRequest, statusCode) =
            await assetRequestProcessor.TryGetAssetDeliveryRequest<AdjunctDeliveryRequest>(httpContext);

        if (statusCode.HasValue || adjunctRequest == null)
        {
            return new StatusCodeResult(statusCode ?? HttpStatusCode.InternalServerError);
        }

        if (adjunctRequest.AdjunctId is not { Length: > 0 })
        {
            logger.LogInformation("AdjunctRequestHandler.HandleRequest called with invalid or missing adjunctId.");
            return new StatusCodeResult(HttpStatusCode.BadRequest);
        }
        // Signed requests come from API's '/content' endpoint, where API credentials have already been checked.
        // Signatures are only accepted on the signed route, 'publicId' requests are unaffected by them
        var isSigned = false;
        if (signedRoute)
        {
            if (contentSigner.Validate(httpContext.Request.Query, adjunctRequest.GetAssetId(),
                    adjunctRequest.AdjunctId) != AdjunctContentSignature.Valid)
            {
                logger.LogDebug("Request for {Path} has a missing, invalid or expired signature",
                    httpContext.Request.Path);
                return new StatusCodeResult(HttpStatusCode.Forbidden);
            }

            isSigned = true;
        }

        // Signed requests get the current adjunct, rather than a cached one, so the result matches what API checked
        // before redirecting here (e.g. content may have just been supplied)
        var orchestrationAdjunct =
            await assetRequestProcessor.GetAdjunct(httpContext, adjunctRequest, refresh: isSigned);
        if (orchestrationAdjunct == null)
        {
            logger.LogDebug("Request for {Path} adjunct not found", httpContext.Request.Path);
            return new StatusCodeResult(HttpStatusCode.NotFound);
        }

        if (orchestrationAdjunct.Origin == null)
        {
            // Nothing to serve: created without content (not yet supplied), or external so not hosted by DLCS
            logger.LogDebug("Request for {Path} adjunct has no hosted content", httpContext.Request.Path);
            return new StatusCodeResult(HttpStatusCode.NotFound);
        }

        var proxyTarget = GetRequestedAdjunctLocation(adjunctRequest, orchestrationAdjunct);
        if (proxyTarget == null)
        {
            return new StatusCodeResult(HttpStatusCode.NotFound);
        }
        
        if (orchestrationAdjunct.RequiresAuth && !isSigned)
        {
            if (!await assetRequestProcessor.IsAuthenticated(orchestrationAdjunct, httpContext.Request))
            {
                logger.LogDebug("User not authenticated for {Method} {Path}", httpContext.Request.Method,
                    httpContext.Request.Path);
                return new StatusCodeResult(HttpStatusCode.Unauthorized);
            }
        }

        // By here it's either open, signed, or user is authenticated
        if (httpContext.Request.Method == "HEAD")
        {
            // quit with success as we've done all we need to
            return new StatusCodeResult(HttpStatusCode.OK);
        }

        if (orchestrationAdjunct.IIIFLink is IIIFLinkType.Annotations)
        {
            return GetIdRewriteResult(adjunctRequest, proxyTarget, orchestrationAdjunct);
        }

        var proxyPath = proxyPathGenerator.GetProxyPath(proxyTarget, !orchestrationAdjunct.OptimisedOrigin ?? true);
        var proxyActionResult = new ProxyActionResult(ProxyDestination.S3, orchestrationAdjunct.RequiresAuth, proxyPath);
        return AddResponseHeaders(proxyActionResult, orchestrationAdjunct);
    }

    private IdRewriteProxyActionResult GetIdRewriteResult(AdjunctDeliveryRequest adjunctRequest,
        ObjectInBucket proxyTarget, OrchestrationAdjunct orchestrationAdjunct)
    {
        var newId = assetPathGenerator.GetFullPathForRequest(new BasicPathElements
        {
            RoutePrefix = AdjunctRouteHandlers.RoutePrefix,
            CustomerPathValue = adjunctRequest.CustomerPathValue,
            Space = adjunctRequest.Space,
            AssetPath = $"{adjunctRequest.AssetId}/{adjunctRequest.AdjunctId}",
        }, includeQueryParams: false);

        var result = new IdRewriteProxyActionResult(proxyTarget, newId)
        {
            // set like this as future types of adjuncts could change this i.e.: restricted or not etc.
            MaxSizeBytes = orchestratorOptions.Value.MaxAdjunctSizeBytes
        };
        return AddResponseHeaders(result, orchestrationAdjunct);
    }

    private static T AddResponseHeaders<T>(T result, OrchestrationAdjunct orchestrationAdjunct)
        where T : IProxyActionResult
    {
        result.WithHeader("Content-Type", orchestrationAdjunct.MediaType!.Value);
        if (orchestrationAdjunct.RequiresAuth)
        {
            // Ensure authorised adjuncts aren't cached in any interim (e.g. CDN) cache layers
            result.WithHeader("Cache-Control", PrivateCacheControl);
        }
        return result;
    }

    private ObjectInBucket? GetRequestedAdjunctLocation(AdjunctDeliveryRequest adjunctRequest, OrchestrationAdjunct orchestrationAdjunct)
    {
        ObjectInBucket fileLocation;
        if (orchestrationAdjunct.OptimisedOrigin == true)
        {
            var parsedLocation = RegionalisedObjectInBucket.Parse(orchestrationAdjunct.Origin!);

            if (parsedLocation == null)
            {
                logger.LogWarning("Could not parse '{Origin}' to serve file for {Desc}", orchestrationAdjunct.Origin,
                    orchestrationAdjunct.Identifier());
                return null;
            }

            fileLocation = parsedLocation;
        }
        else
        {
            fileLocation = storageKeyGenerator.GetStoredAdjunctLocation(adjunctRequest.GetAssetId(), adjunctRequest.AdjunctId!);
        }
        
        return fileLocation;
    }
}
