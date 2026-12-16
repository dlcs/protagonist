using System.IO;
using API.Converters;
using API.Features.Adjuncts.Requests;
using API.Features.Adjuncts.Validation;
using API.Infrastructure;
using API.Settings;
using DLCS.Core.Types;
using DLCS.HydraModel;
using DLCS.Web.Requests;
using Hydra;
using Hydra.Collections;
using Hydra.Model;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace API.Features.Adjuncts;

/// <summary>
/// Controller for handling requests for adjunct resources
/// </summary>
[Route("/customers/{customerId}/spaces/{spaceId}/images/{imageId}/adjuncts")]
[ApiController]
public class AdjunctsController(
    IOptions<ApiSettings> options,
    IMediator mediator)
    : HydraController(options.Value, mediator)
{
    /// <summary>
    /// Get details of all adjuncts for an asset.
    /// </summary>
    /// <returns>A Hydra JSON-LD collection of Adjunct objects, representing the adjuncts.</returns>
    [HttpGet]
    [ProducesResponseType(200, Type = typeof(HydraCollection<Adjunct>))]
    [ProducesResponseType(404, Type = typeof(Error))]
    public async Task<IActionResult> GetAllAdjuncts(int customerId, int spaceId, string imageId, CancellationToken cancellationToken)
    {
        var getAdjuncts = new GetAllAdjuncts(new AssetId(customerId, spaceId, imageId));

        return await HandleListFetch<DLCS.Model.Assets.Adjunct, GetAllAdjuncts, Adjunct>(
            getAdjuncts,
            policy => policy.ToHydra(GetUrlRoots()),
            errorTitle: "Get adjuncts failed",
            cancellationToken: cancellationToken
        );
    }
    
    /// <summary>
    /// Get details of an adjunct.
    /// </summary>
    /// <returns>A Hydra JSON-LD Adjunct object representing the adjunct.</returns>
    [HttpGet("{adjunctId}")]
    [ProducesResponseType(200, Type = typeof(Adjunct))]
    [ProducesResponseType(404, Type = typeof(Error))]
    public async Task<IActionResult> GetAdjunct(int customerId, int spaceId, string imageId, string adjunctId, CancellationToken cancellationToken)
    {
        var getAdjunct = new GetAdjunct(adjunctId, new AssetId(customerId, spaceId, imageId));

        return await HandleFetch(
            getAdjunct,
            adjunct => adjunct.ToHydra(GetUrlRoots()),
            errorTitle: "Get adjunct failed",
            cancellationToken: cancellationToken
        );
    }
    
    /// <summary>
    /// Create an adjunct, or adjuncts, for an asset.
    /// </summary>
    /// <returns>A HydraCollection of the created/updated adjunct(s) - always a collection, even when a single adjunct was submitted</returns>
    [HttpPost]
    [ProducesResponseType(200, Type = typeof(HydraCollection<Adjunct>))]
    [ProducesResponseType(201, Type = typeof(HydraCollection<Adjunct>))]
    [ProducesResponseType(404, Type = typeof(Error))]
    public async Task<IActionResult> PostAdjunct(int customerId, int spaceId, string imageId, 
        [FromBody] FlexCollection<Adjunct> adjuncts, 
        [FromServices] HydraAdjunctValidator validator, CancellationToken cancellationToken = default)
    {
        if (adjuncts.Items is not { Length: > 0 } hydraAdjuncts)
        {
            return this.HydraProblem($"One or more adjuncts were expected in request body but found none", null, 400);
        }
        
        return await CreateOrUpdateAdjunct(customerId, spaceId, imageId, hydraAdjuncts, validator, true, cancellationToken);
    }

    /// <summary>
    /// Create or update an adjunct for an asset.
    /// </summary>
    /// <returns>A Hydra JSON-LD Adjunct object representing the adjuncts.</returns>
    [HttpPut("{adjunctId}")]
    [ProducesResponseType(200, Type = typeof(Adjunct))]
    [ProducesResponseType(201, Type = typeof(Adjunct))]
    [ProducesResponseType(404, Type = typeof(Error))]
    public async Task<IActionResult> PutAdjunct(int customerId, int spaceId, string imageId, string adjunctId, [FromBody] Adjunct hydraAdjunct, 
        [FromServices] HydraAdjunctValidator validator, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrEmpty(hydraAdjunct.ModelId) && adjunctId != hydraAdjunct.ModelId)
        {
            return this.HydraProblem($"The adjunct id from the request URI ({adjunctId}) does not match the 'id' from the request body ({hydraAdjunct.ModelId})",
                null, 400);
        }
        
        hydraAdjunct.ModelId = adjunctId;

        return await CreateOrUpdateAdjunct(customerId, spaceId, imageId, [hydraAdjunct], validator, false,
            cancellationToken);
    }

    /// <summary>
    /// Get the binary content hosted by the platform for an adjunct. If AdjunctContentSigning:Enabled this redirects
    /// to a short-lived, signed Orchestrator URL that serves the same content as the adjunct's 'publicId', without
    /// applying the access control that otherwise applies, as API credentials have been supplied. Otherwise this
    /// redirects to the adjunct's 'publicId', which is subject to access control.
    /// </summary>
    /// <remarks>
    /// Sample request:
    ///
    ///     GET: /customers/1/spaces/1/images/my-image/adjuncts/my-adjunct/content
    /// </remarks>
    /// <returns>
    /// 302 to the adjunct's content. 404 if the adjunct has no hosted content - it is external or has had no content
    /// supplied. Content that has not been ingested yet is 404 from the redirect location.
    /// </returns>
    [HttpGet("{adjunctId}/content")]
    [ProducesResponseType(302)]
    [ProducesResponseType(404, Type = typeof(Error))]
    public async Task<IActionResult> GetAdjunctContent(int customerId, int spaceId, string imageId, string adjunctId,
        CancellationToken cancellationToken = default)
    {
        var assetId = new AssetId(customerId, spaceId, imageId);
        var getAdjunctContent = new GetAdjunctContent(assetId, adjunctId);

        return await HandleFetch(
            getAdjunctContent,
            RedirectToContent,
            assetId.ToString(),
            errorTitle: "Get adjunct content failed",
            cancellationToken: cancellationToken
        );

        // The location may be signed and only valid briefly, so the redirect mustn't be cached
        IActionResult RedirectToContent(AdjunctContentLocation location)
        {
            Response.Headers.CacheControl = "no-store";
            return Redirect(location.Url);
        }
    }

    /// <summary>
    /// Supply binary content for an existing adjunct.
    /// </summary>
    /// <remarks>
    /// Sample request:
    ///
    ///     POST: /customers/1/spaces/1/images/my-image/adjuncts/my-adjunct/content
    ///     Content-Type: application/octet-stream
    ///     (binary content)
    /// </remarks>
    /// <returns>
    /// A Hydra JSON-LD Adjunct object representing the adjunct. 201 if the adjunct previously had no content, else 200.
    /// </returns>
    [HttpPost("{adjunctId}/content")]
    [ProducesResponseType(200, Type = typeof(Adjunct))]
    [ProducesResponseType(201, Type = typeof(Adjunct))]
    [ProducesResponseType(400, Type = typeof(Error))]
    [ProducesResponseType(404, Type = typeof(Error))]
    [ProducesResponseType(413, Type = typeof(Error))]
    [ProducesResponseType(507, Type = typeof(Error))]
    public async Task<IActionResult> PostAdjunctContent(int customerId, int spaceId, string imageId, string adjunctId,
        CancellationToken cancellationToken = default)
    {
        const string errorTitle = "Upload adjunct content failed";
        var assetId = new AssetId(customerId, spaceId, imageId);
        var instance = assetId.ToString();
        var maxSize = Settings.MaxAdjunctContentSizeBytes;
        var tooLargeMessage = $"Adjunct content cannot exceed {maxSize} bytes";

        if (Request.ContentLength > maxSize)
        {
            return this.HydraProblem(tooLargeMessage, instance, 413, errorTitle);
        }

        // Content-Length may be absent (e.g. chunked) so enforce the limit when reading too
        var content = await ReadBodyWithLimit(Request.Body, maxSize, cancellationToken);
        if (content == null)
        {
            return this.HydraProblem(tooLargeMessage, instance, 413, errorTitle);
        }

        if (content.Length == 0)
        {
            return this.HydraProblem("Adjunct content was expected in request body but found none", instance, 400,
                errorTitle);
        }

        var uploadRequest = new UploadAdjunctContent(assetId, adjunctId, content);

        return await HandleUpsert(
            uploadRequest,
            adjunct => adjunct.ToHydra(GetUrlRoots()),
            instance,
            errorTitle,
            cancellationToken);
    }

    /// <summary>
    /// Delete an adjunct for an asset.
    /// </summary>
    /// <returns>A delete result.</returns>
    [HttpDelete("{adjunctId}")]
    [ProducesResponseType(204)]
    [ProducesResponseType(404, Type = typeof(Error))]
    public async Task<IActionResult> DeleteAdjunct(int customerId, int spaceId, string imageId, string adjunctId, [FromQuery] string? deleteFrom)
    {
        var additionalDeletion = ImageCacheTypeConverter.ConvertToImageCacheType(deleteFrom, ',');
        var deleteRequest = new DeleteAdjunct(adjunctId, new AssetId(customerId, spaceId, imageId),  additionalDeletion);

        return await HandleDelete(deleteRequest);
    }

    /// <summary>
    /// Read the request body, returning null if it exceeds <paramref name="maxSize"/> bytes
    /// </summary>
    private static async Task<byte[]?> ReadBodyWithLimit(Stream body, long maxSize, CancellationToken cancellationToken)
    {
        // Read manually rather than via IHttpMaxRequestBodySizeFeature, as that requires catching Kestrel's
        // BadHttpRequestException and isn't supported by TestServer, so couldn't be tested.
        // Kestrel's global MaxRequestBodySize (100 MB, set in Startup) still applies first, so maxSize only has an
        // effect below that.
        // 81920 matches the Stream.CopyTo default buffer size - the largest multiple of 4096 below the 85000 byte Large
        // Object Heap threshold. Buffer size doesn't affect the limit, which is checked on every read
        using var memoryStream = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (memoryStream.Length + read > maxSize) return null;
            memoryStream.Write(buffer, 0, read);
        }

        return memoryStream.ToArray();
    }

    private async Task<IActionResult> CreateOrUpdateAdjunct(int customerId, int spaceId, string imageId,
        Adjunct[] hydraAdjuncts, HydraAdjunctValidator validator, bool isPost, CancellationToken cancellationToken)
    {
        foreach (var hydraAdjunct in hydraAdjuncts)
        {
            var validationResult = await validator.ValidateAsync(hydraAdjunct, cancellationToken);
            if (!validationResult.IsValid)
            {
                return this.ValidationFailed(validationResult);
            }
        }

        var dlcsAdjuncts = hydraAdjuncts
            .Select(a => a.ToDlcsModel(customerId, spaceId, imageId))
            .ToArray();
        
        var createOrUpdateRequest = new CreateOrUpdateAdjunct(dlcsAdjuncts, isPost);

        return await HandleUpsert(
            createOrUpdateRequest,
            BuildHydraResponse,
            new AssetId(customerId, spaceId, imageId).ToString(),
            "Create or update adjunct failed",
            cancellationToken);

        // If this is a PUT operation (ie !isPost) then we always want to return a single adjunct, not a collection. 
        // else we want to return a collection always
        JsonLdBase BuildHydraResponse(DLCS.Model.Assets.Adjunct[] adjuncts)
            => isPost
                ? new HydraCollection<Adjunct>
                {
                    WithContext = true,
                    Members = adjuncts.Select(a => a.ToHydra(GetUrlRoots())).ToArray(),
                    TotalItems = adjuncts.Length,
                    PageSize = adjuncts.Length,
                    Id = Request.GetJsonLdId()
                }
                : adjuncts.Single().ToHydra(GetUrlRoots());
    }
}
