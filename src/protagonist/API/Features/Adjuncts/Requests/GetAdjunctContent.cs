using System.IO;
using API.Infrastructure.Requests;
using DLCS.AWS.S3;
using DLCS.AWS.S3.Models;
using DLCS.Core.Streams;
using DLCS.Core.Types;
using DLCS.Model.Assets;
using DLCS.Repository;
using DLCS.Repository.Adjuncts;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace API.Features.Adjuncts.Requests;

/// <summary>
/// Get the binary content the platform hosts for an adjunct. This is the same content as the adjunct's 'publicId' but
/// is not subject to any access control, as it is only available with API credentials.
/// </summary>
public class GetAdjunctContent(AssetId assetId, string adjunctId) : IRequest<FetchEntityResult<AdjunctContent>>
{
    public AssetId AssetId { get; } = assetId;

    public string AdjunctId { get; } = adjunctId;
}

/// <summary>
/// Hosted content for an adjunct
/// </summary>
/// <param name="Content">Stream of content, to be streamed to the response rather than buffered</param>
/// <param name="MediaType">The adjunct's mediaType</param>
/// <param name="ContentLength">Length of content in bytes, if known</param>
public record AdjunctContent(Stream Content, string MediaType, long? ContentLength);

public class GetAdjunctContentHandler(
    DlcsContext dbContext,
    IBucketReader bucketReader,
    IStorageKeyGenerator storageKeyGenerator,
    ILogger<GetAdjunctContentHandler> logger)
    : IRequestHandler<GetAdjunctContent, FetchEntityResult<AdjunctContent>>
{
    public async Task<FetchEntityResult<AdjunctContent>> Handle(GetAdjunctContent request,
        CancellationToken cancellationToken)
    {
        var adjunct = await dbContext.Adjuncts.AsNoTracking()
            .FindAdjunct(request.AdjunctId, request.AssetId)
            .SingleOrDefaultAsync(cancellationToken);

        if (adjunct == null)
        {
            return FetchEntityResult<AdjunctContent>.NotFound(
                $"Couldn't find an adjunct with the id {request.AdjunctId} for asset {request.AssetId}");
        }

        // External adjuncts' content is at their 'externalId', and those created without content have none yet
        if (!adjunct.IsHosted())
        {
            return FetchEntityResult<AdjunctContent>.NotFound($"{adjunct.Identifier()} has no hosted content");
        }

        var location = GetContentLocation(adjunct);
        if (location == null)
        {
            return FetchEntityResult<AdjunctContent>.Failure($"Unable to find content location for {adjunct.Identifier()}");
        }

        ObjectFromBucket objectFromBucket;
        try
        {
            objectFromBucket = await bucketReader.GetObjectFromBucket(location, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error reading content for {AdjunctIdentifier} from {Location}",
                adjunct.Identifier(), location);
            return FetchEntityResult<AdjunctContent>.Failure($"Error reading content for {adjunct.Identifier()}");
        }

        if (objectFromBucket.Stream.IsNull())
        {
            // e.g. content from a non-optimised origin that Engine hasn't ingested yet
            logger.LogDebug("Content for {AdjunctIdentifier} not found at {Location}", adjunct.Identifier(),
                location);
            return FetchEntityResult<AdjunctContent>.NotFound($"Content for {adjunct.Identifier()} not found");
        }

        return FetchEntityResult<AdjunctContent>.Success(new AdjunctContent(objectFromBucket.Stream,
            adjunct.MediaType, objectFromBucket.Headers.ContentLength));
    }

    /// <summary>
    /// Get where the adjunct's content is served from - this matches the Orchestrator, which serves 'publicId'.
    /// Uploaded content and content at an optimised origin are served from where they are, anything else from where
    /// Engine copied it to on ingest.
    /// </summary>
    /// <remarks>
    /// Uses <see cref="Adjunct.Optimised"/>, set by Engine on ingest, rather than looking up the origin strategy (as
    /// the Orchestrator does). Content at an optimised origin that hasn't been ingested yet is therefore not found
    /// </remarks>
    private ObjectInBucket? GetContentLocation(Adjunct adjunct)
    {
        if (adjunct.HasUploadedContent()) return Parse(adjunct.UploadedContent!);
        if (adjunct.Optimised) return Parse(adjunct.Origin!);

        return storageKeyGenerator.GetStoredAdjunctLocation(adjunct.AssetId, adjunct);

        ObjectInBucket? Parse(string location)
        {
            var parsed = RegionalisedObjectInBucket.Parse(location);
            if (parsed == null)
            {
                logger.LogWarning("Could not parse '{Location}' to serve content for {AdjunctIdentifier}", location,
                    adjunct.Identifier());
            }

            return parsed;
        }
    }
}
