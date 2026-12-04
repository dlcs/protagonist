using System.Data;
using System.IO;
using System.Text.Json;
using API.Infrastructure.Requests;
using DLCS.AWS.S3;
using DLCS.AWS.S3.Models;
using DLCS.Core;
using DLCS.Core.Types;
using DLCS.Model.Assets;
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
                "Wait for ingest to complete. If ingest was not submitted, update the adjunct to resubmit it",
                WriteResult.Conflict);
        }

        // Engine would fail ingest of invalid 'annotations' content, but checking here gives immediate feedback and
        // avoids storing content that can't be used
        if (dbAdjunct.IIIFLink == IIIFLinkType.Annotations && !IsValidJson(request.Content))
        {
            return ModifyEntityResult<Adjunct>.Failure(
                $"Content for {dbAdjunct.Identifier()} must be valid UTF-8 JSON, without a byte-order mark, as its 'iiifLink' is 'annotations'",
                WriteResult.BadRequest);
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
        var incoming = dbAdjunct.Clone();
        incoming.Origin = null;
        incoming.ExternalId = null;
        incoming.UploadedContent = originLocation.GetHttpUri().ToString();
        incoming.SetFieldsForIngestion();

        AdjunctDocument processed;
        await using var transaction =
            await dbContext.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        try
        {
            processed = await adjunctUpsertService.HandleAdjunct(incoming, dbAdjunct, cancellationToken);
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
            return ModifyEntityResult<Adjunct>.Failure(
                $"Content for {dbAdjunct.Identifier()} was stored but failed submission for ingestion. Update the adjunct to resubmit it",
                WriteResult.Error);
        }

        return ModifyEntityResult<Adjunct>.Success(processed.Processed,
            hadContent ? WriteResult.Updated : WriteResult.Created);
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
}
