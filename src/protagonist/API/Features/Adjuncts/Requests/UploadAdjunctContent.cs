using System.Data;
using System.IO;
using System.Text.Json;
using API.Infrastructure;
using API.Infrastructure.Messaging.General;
using API.Infrastructure.Requests;
using DLCS.AWS.S3;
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
/// Store binary content for an existing adjunct. Content is written directly to storage, without Engine involvement,
/// and any 'origin' or 'externalId' is cleared.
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
    IDeliverableNotificationSender deliverableNotificationSender,
    ILogger<UploadAdjunctContentHandler> logger)
    : IRequestHandler<UploadAdjunctContent, ModifyEntityResult<Adjunct>>
{
    public async Task<ModifyEntityResult<Adjunct>> Handle(UploadAdjunctContent request,
        CancellationToken cancellationToken)
    {
        var adjunct = await dbContext.Adjuncts
            .FindAdjunct(request.AdjunctId, request.AssetId)
            .SingleOrDefaultAsync(cancellationToken);

        if (adjunct == null)
        {
            return ModifyEntityResult<Adjunct>.Failure(
                $"Couldn't find an adjunct with the id {request.AdjunctId} for asset {request.AssetId}",
                WriteResult.NotFound);
        }

        // Engine reads the adjunct when it processes the ingest request, and writes to the same storage location, so
        // uploading content mid-ingest would leave the stored bytes and database out of sync
        if (adjunct.Ingesting == true)
        {
            return ModifyEntityResult<Adjunct>.Failure(
                $"Cannot upload content for {adjunct.Identifier()} as it is currently being ingested from its 'origin'. " +
                "Wait for ingest to complete. If ingest was not submitted, update the adjunct to resubmit it",
                WriteResult.Conflict);
        }

        // Orchestrator parses 'annotations' adjuncts as JSON to rewrite their id, so reject content it can't parse
        if (adjunct.IIIFLink == IIIFLinkType.Annotations && !IsValidJson(request.Content))
        {
            return ModifyEntityResult<Adjunct>.Failure(
                $"Content for {adjunct.Identifier()} must be valid UTF-8 JSON, without a byte-order mark, as its 'iiifLink' is 'annotations'",
                WriteResult.BadRequest);
        }

        // Content isn't ingested by Engine, so carry out the same storage policy check here
        var storageMetrics = await storageRepository.GetStorageMetrics(request.AssetId.Customer, cancellationToken);
        if (!storageMetrics.CanStoreAssetSize(0, 0))
        {
            return ModifyEntityResult<Adjunct>.Failure(
                $"Unable to store content for {adjunct.Identifier()} as the storage policy size limit has been exceeded: maximum is {storageMetrics.MaximumTotalSizeOfStoredImages} bytes",
                WriteResult.StorageLimitExceeded);
        }

        var original = adjunct.Clone();
        var hadContent = original.HasContent();
        var wasStored = original.IsStoredByDlcs();
        var previousStoredSize = original.CountsTowardStoredSize() ? original.Size ?? 0 : 0;
        var newSize = request.Content.LongLength;

        // Write to the same location that Engine writes ingested adjuncts to, so it is served in the same way
        var storageLocation = storageKeyGenerator.GetStoredAdjunctLocation(request.AssetId, adjunct);
        using (var stream = new MemoryStream(request.Content))
        {
            if (!await bucketWriter.WriteToBucket(storageLocation, stream, adjunct.MediaType))
            {
                logger.LogError("Failed to upload content for {AdjunctIdentifier} to {StorageLocation}",
                    adjunct.Identifier(), storageLocation);
                return ModifyEntityResult<Adjunct>.Failure(
                    $"Failed to store content for {adjunct.Identifier()}", WriteResult.Error);
            }
        }

        adjunct.Origin = null;
        adjunct.ExternalId = null;
        adjunct.Optimised = false;
        adjunct.HasUploadedContent = true;
        adjunct.Size = newSize;
        adjunct.Error = null;
        adjunct.Ingesting = false;
        adjunct.Finished = DateTime.UtcNow;

        await using var transaction =
            await dbContext.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        try
        {
            if (!wasStored)
            {
                await storageRepository.IncrementAdjunctCount(request.AssetId, cancellationToken);
            }

            await storageRepository.AdjustAdjunctStoredSize(request.AssetId, newSize - previousStoredSize,
                cancellationToken);

            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            logger.LogError(ex, "Error saving uploaded content for {AdjunctIdentifier}", adjunct.Identifier());
            return ModifyEntityResult<Adjunct>.Failure($"Unknown error saving content for {adjunct.Identifier()}");
        }

        await RaiseNotification(original, adjunct, cancellationToken);

        return ModifyEntityResult<Adjunct>.Success(adjunct, hadContent ? WriteResult.Updated : WriteResult.Created);
    }

    /// <summary>
    /// Check whether content is valid JSON that Orchestrator can parse when rewriting annotation ids.
    /// </summary>
    /// <remarks>
    /// Deliberately uses the byte overload of <see cref="JsonDocument.Parse(ReadOnlyMemory{byte}, JsonDocumentOptions)"/>
    /// as it rejects a UTF-8 byte-order mark, as Orchestrator does. The <see cref="Stream"/> overload strips a BOM so
    /// would accept content that Orchestrator fails to parse.
    /// </remarks>
    private static bool IsValidJson(byte[] content)
    {
        try
        {
            using var _ = JsonDocument.Parse(content);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task RaiseNotification(Adjunct original, Adjunct updated, CancellationToken cancellationToken)
    {
        try
        {
            await deliverableNotificationSender.SendDeliverableModifiedMessage(
                NotificationRecord<Adjunct>.Update(original, updated, false), cancellationToken);
        }
        catch (Exception ex)
        {
            // Content is stored and saved by this point, so don't return an error because notification failed
            logger.LogWarning(ex, "Error raising update notification for uploaded content of {AdjunctIdentifier}",
                updated.Identifier());
        }
    }
}
