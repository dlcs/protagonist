using System.Data;
using System.IO;
using API.Infrastructure.Requests;
using DLCS.AWS.S3;
using DLCS.AWS.S3.Models;
using DLCS.Core;
using DLCS.Core.Types;
using DLCS.Model.Assets;
using DLCS.Model.Storage;
using DLCS.Repository;
using DLCS.Repository.Adjuncts;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace API.Features.Adjuncts.Requests;

/// <summary>
/// Supply binary content for an existing adjunct. The content is saved to the DLCS origin bucket, the adjunct's
/// 'UploadedContent' is set to that location ('origin' and 'externalId' are cleared) and it is queued for ingestion
/// by Engine.
/// </summary>
public class UploadAdjunctContent(AssetId assetId, string adjunctId, byte[] content)
    : IRequest<ModifyEntityResult<Adjunct>>
{
    public AssetId AssetId { get; } = assetId;

    public string AdjunctId { get; } = adjunctId;

    public byte[] Content { get; } = content;
}

public class UploadAdjunctContentHandler(
    DlcsContext dbContext,
    IBucketWriter bucketWriter,
    IStorageKeyGenerator storageKeyGenerator,
    IStorageRepository storageRepository,
    AdjunctUpsertService adjunctUpsertService,
    ILogger<UploadAdjunctContentHandler> logger)
    : IRequestHandler<UploadAdjunctContent, ModifyEntityResult<Adjunct>>
{
    public async Task<ModifyEntityResult<Adjunct>> Handle(UploadAdjunctContent request,
        CancellationToken cancellationToken)
    {
        var dbAdjunct = await dbContext.Adjuncts
            .FindAdjunct(request.AdjunctId, request.AssetId)
            .SingleOrDefaultAsync(cancellationToken);

        if (dbAdjunct == null)
        {
            return ModifyEntityResult<Adjunct>.Failure(
                $"Couldn't find an adjunct with the id {request.AdjunctId} for asset {request.AssetId}",
                WriteResult.NotFound);
        }

        // Engine reads the adjunct, and its origin, when it processes the ingest request. Uploading content mid-ingest
        // could replace the bytes Engine is reading, leaving the recorded size out of sync
        if (dbAdjunct.Ingesting == true)
        {
            return ModifyEntityResult<Adjunct>.Failure(
                $"Cannot upload content for {dbAdjunct.Identifier()} as it is currently being ingested. " +
                "Wait for ingest to complete before uploading again",
                WriteResult.Conflict);
        }

        // Uploaded content is held by the DLCS so counts towards the customer's storage. Check it fits before storing
        // it, as once stored it can be served. Content it replaces that already counts is excluded
        var replacedSize = dbAdjunct.CountsTowardStoredSize() ? dbAdjunct.Size ?? 0 : 0;
        var storageMetrics = await storageRepository.GetStorageMetrics(request.AssetId.Customer, cancellationToken);
        if (!storageMetrics.CanStoreAssetSize(request.Content.Length, replacedSize))
        {
            return ModifyEntityResult<Adjunct>.Failure(
                $"Unable to store content for {dbAdjunct.Identifier()} as the storage policy size limit would be exceeded: maximum is {storageMetrics.MaximumTotalSizeOfStoredImages} bytes",
                WriteResult.StorageLimitExceeded);
        }

        var hadContent = dbAdjunct.HasContent();

        var originLocation = storageKeyGenerator.GetAdjunctAtOriginLocation(request.AssetId, dbAdjunct.Id);
        using (var stream = new MemoryStream(request.Content))
        {
            if (!await bucketWriter.WriteToBucket(originLocation, stream, dbAdjunct.MediaType))
            {
                logger.LogError("Failed to upload content for {AdjunctIdentifier} to {OriginLocation}",
                    dbAdjunct.Identifier(), originLocation);
                return ModifyEntityResult<Adjunct>.Failure(
                    $"Failed to store content for {dbAdjunct.Identifier()}", WriteResult.Error);
            }
        }

        // Update via the same path as a PUT, so storage counts, ingestion and notifications are handled the same way.
        // Engine ingests from 'UploadedContent' in the same way as from an 'origin'
        var uploadedContent = originLocation.GetHttpUri().ToString();

        AdjunctDocument processed;
        await using var transaction =
            await dbContext.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        try
        {
            processed = await adjunctUpsertService.UpdateAdjunct(dbAdjunct, incoming =>
            {
                incoming.Origin = null;
                incoming.ExternalId = null;
                incoming.UploadedContent = uploadedContent;
                incoming.SetFieldsForIngestion();
            }, cancellationToken);
            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            logger.LogError(ex, "Error saving uploaded content for {AdjunctIdentifier}", dbAdjunct.Identifier());
            return ModifyEntityResult<Adjunct>.Failure($"Unknown error saving content for {dbAdjunct.Identifier()}");
        }

        if (!await adjunctUpsertService.SendNotifications([processed], cancellationToken))
        {
            // The adjunct was saved as ingesting, so would be stuck: uploading again would be rejected as mid-ingest,
            // and a PUT without a content source keeps uploaded content without re-ingesting it. Clear it so the
            // content can be POSTed again
            const string notQueuedError = "Content was stored but failed submission for ingestion";
            await MarkAsNotIngesting(processed.Processed, notQueuedError);
            return ModifyEntityResult<Adjunct>.Failure(
                $"{notQueuedError} for {dbAdjunct.Identifier()}. POST the content again to resubmit it",
                WriteResult.Error);
        }

        return ModifyEntityResult<Adjunct>.Success(processed.Processed,
            hadContent ? WriteResult.Updated : WriteResult.Created);
    }

    private async Task MarkAsNotIngesting(Adjunct adjunct, string error)
    {
        try
        {
            adjunct.Ingesting = false;
            adjunct.Error = error;
            await dbContext.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error clearing ingesting for {AdjunctIdentifier} after failing to queue ingest",
                adjunct.Identifier());
        }
    }
}
