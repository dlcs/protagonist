using API.Converters;
using API.Infrastructure.Requests;
using API.Settings;
using DLCS.Core.Types;
using DLCS.Model.Assets;
using DLCS.Repository;
using DLCS.Repository.Adjuncts;
using DLCS.Web.Auth;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace API.Features.Adjuncts.Requests;

/// <summary>
/// Get where the binary content the platform hosts for an adjunct can be fetched from.
/// </summary>
/// <remarks>
/// If AdjunctContentSigning:Enabled, this is a signed Orchestrator URL that serves the same content as the adjunct's
/// 'publicId', without applying any access control, as the caller has API credentials. Otherwise it is the adjunct's
/// 'publicId', subject to any access control implied by the asset's roles.
/// </remarks>
public class GetAdjunctContent(AssetId assetId, string adjunctId) : IRequest<FetchEntityResult<AdjunctContentLocation>>
{
    public AssetId AssetId { get; } = assetId;

    public string AdjunctId { get; } = adjunctId;
}

/// <summary>
/// Location of hosted content for an adjunct
/// </summary>
/// <param name="Url">URL that Orchestrator serves the content at</param>
public record AdjunctContentLocation(string Url);

public class GetAdjunctContentHandler(
    DlcsContext dbContext,
    AdjunctContentSigner contentSigner,
    IOptions<ApiSettings> apiSettings,
    ILogger<GetAdjunctContentHandler> logger)
    : IRequestHandler<GetAdjunctContent, FetchEntityResult<AdjunctContentLocation>>
{
    public async Task<FetchEntityResult<AdjunctContentLocation>> Handle(GetAdjunctContent request,
        CancellationToken cancellationToken)
    {
        var adjunct = await dbContext.Adjuncts.AsNoTracking()
            .FindAdjunct(request.AdjunctId, request.AssetId)
            .SingleOrDefaultAsync(cancellationToken);

        if (adjunct == null)
        {
            return FetchEntityResult<AdjunctContentLocation>.NotFound(
                $"Couldn't find an adjunct with the id {request.AdjunctId} for asset {request.AssetId}");
        }

        // External adjuncts' content is at their 'externalId', and those created without content have none yet
        if (!adjunct.IsHosted())
        {
            return FetchEntityResult<AdjunctContentLocation>.NotFound($"{adjunct.Identifier()} has no hosted content");
        }

        var resourceRoot = apiSettings.Value.DLCS.ResourceRoot.ToString();
        if (!apiSettings.Value.AdjunctContentSigning.Enabled)
        {
            logger.LogDebug("Adjunct content signing not enabled, redirecting to publicId for {AdjunctIdentifier}",
                adjunct.Identifier());
            return FetchEntityResult<AdjunctContentLocation>.Success(
                new AdjunctContentLocation(adjunct.GetHostedPublicId(resourceRoot)));
        }

        var signedPath = contentSigner.GetSignedPath(adjunct.AssetId, adjunct.Id);
        if (signedPath == null)
        {
            logger.LogError(
                "Adjunct content signing enabled but unable to sign: {SigningError}. Can't serve content for {AdjunctIdentifier}",
                contentSigner.ConfigurationError ?? "AdjunctContentSigning:Secret not configured",
                adjunct.Identifier());
            return FetchEntityResult<AdjunctContentLocation>.Failure(
                $"Unable to get content location for {adjunct.Identifier()}");
        }

        var url = $"{resourceRoot}{signedPath}";
        return FetchEntityResult<AdjunctContentLocation>.Success(new AdjunctContentLocation(url));
    }
}
