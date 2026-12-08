using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using API.Infrastructure;
using API.Infrastructure.Messaging.General;
using DLCS.Model.Assets;
using DLCS.Model.Messaging;
using DLCS.Repository;
using DLCS.Model.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace API.Features.Adjuncts;

/// <summary>
/// Handles the core create-vs-update logic for a single adjunct, shared between
/// the single-adjunct and batch-adjunct handlers.
/// </summary>
public class AdjunctUpsertService(
    DlcsContext dbContext,
    IStorageRepository storageRepository,
    IIngestNotificationSender notificationSender,
    IDeliverableNotificationSender deliverableNotificationSender,
    ILogger<AdjunctUpsertService> logger)
{
    /// <summary>
    /// Prepares an adjunct for persistence: either adds it as new to the EF context or
    /// updates the tracked <paramref name="dbAdjunct"/> with values from <paramref name="adjunct"/>.
    /// Does not call SaveChanges — the caller is responsible for that.
    /// </summary>
    /// <remarks>
    /// Storage accounting is split between API and Engine. When the content source changes, this settles the old
    /// content's contribution to the customer's storage (adjunct count, and stored size where
    /// <see cref="AdjunctX.CountsTowardStoredSize"/>), or sets <see cref="Adjunct.Size"/> to null so Engine treats it
    /// as contributing nothing. Engine then records the new content's size and stored-size change on ingest, from the
    /// <see cref="Adjunct.Size"/> and <see cref="Adjunct.Optimised"/> left here.
    /// </remarks>
    /// <param name="adjunct">Incoming adjunct with requested values.</param>
    /// <param name="dbAdjunct">Existing tracked entity, or null if this is a create.</param>
    /// <param name="cancellationToken">Current cancellation token</param>
    /// <returns>An <see cref="AdjunctDocument"/> capturing the processed entity and whether it is new/updated.</returns>
    public async Task<AdjunctDocument> HandleAdjunct(Adjunct adjunct, Adjunct? dbAdjunct,
        CancellationToken cancellationToken)
    {
        logger.LogDebug("Processing adjunct {AdjunctIdentifier}", adjunct.Identifier());
        // Content from an 'origin', or uploaded content, is ingested by Engine
        var requiresIngest = adjunct.HasOrigin() || adjunct.HasUploadedContent();
        Adjunct? existingAdjunct = null;

        if (dbAdjunct != null)
        {
            existingAdjunct = dbAdjunct.Clone();
            var wasStored = dbAdjunct.IsHosted();

            // Uploaded content is retained unless replaced by an 'origin', 'externalId' or newly uploaded content, so
            // that updating other fields doesn't lose it
            var keepUploadedContent = dbAdjunct.HasUploadedContent() && !adjunct.HasContent();

            // Uploaded content is only checked to be valid JSON (which Orchestrator requires for 'annotations') when
            // ingested as 'annotations'. Re-ingest kept content when it becomes 'annotations', so Engine validates it
            if (keepUploadedContent && adjunct.IIIFLink == IIIFLinkType.Annotations &&
                dbAdjunct.IIIFLink != IIIFLinkType.Annotations)
            {
                requiresIngest = true;
                dbAdjunct.SetFieldsForIngestion();
            }

            if (requiresIngest)
            {
                if (!wasStored)
                {
                    // Was external or without content, now stored — reset size so Engine calculates from scratch
                    dbAdjunct.Size = null;
                    await IncrementAdjunctCount(adjunct.AssetId.Customer, adjunct.AssetId.Space, cancellationToken);
                }

                else if (!keepUploadedContent && dbAdjunct.HasUploadedContent() && !adjunct.HasUploadedContent())
                {
                    // Uploaded content replaced by an 'origin'. Engine only counts the previous size of non-optimised
                    // origins, so settle the upload's contribution here (it stays counted as a stored adjunct)
                    await storageRepository.DecrementAdjunctStorage(adjunct.AssetId, dbAdjunct.Size ?? 0, 0,
                        cancellationToken);
                    dbAdjunct.Size = null;
                }
                else if (dbAdjunct.HasOrigin() && dbAdjunct.Optimised && adjunct.HasUploadedContent())
                {
                    // Optimised origin replaced by uploaded content. The optimised origin's size never counted, but
                    // Engine counts the previous size of uploaded content, so clear it
                    dbAdjunct.Size = null;
                }

                // Otherwise already stored and counted in the same way. Size is retained as Engine calculates the
                // stored size change from it
            }
            else if (!keepUploadedContent)
            {
                if (wasStored)
                {
                    // Was stored, now external — decrement count and reduce stored size. Optimised adjuncts were
                    // never counted towards size (their bytes stayed in the origin), so only reduce size for others.
                    var storedSize = dbAdjunct.CountsTowardStoredSize() ? dbAdjunct.Size ?? 0 : 0;
                    await storageRepository.DecrementAdjunctStorage(adjunct.AssetId, storedSize, cancellationToken);
                }

                // External adjunct — size is irrelevant for storage limits, copy submitted value. An adjunct without
                // content has no bytes, so disregard any submitted value
                dbAdjunct.Size = adjunct.HasOriginOrExternalId() ? adjunct.Size : 0;

                // No origin, so it can't be at an optimised origin
                dbAdjunct.Optimised = false;
            }

            if (!keepUploadedContent)
            {
                // Ingest state relates to the content, so is only updated when the content is
                dbAdjunct.Error = adjunct.Error;
                dbAdjunct.Ingesting = adjunct.Ingesting;
            }

            dbAdjunct.UploadedContent = keepUploadedContent ? dbAdjunct.UploadedContent : adjunct.UploadedContent;

            dbAdjunct.MediaType = adjunct.MediaType;
            dbAdjunct.IIIFLink = adjunct.IIIFLink;
            dbAdjunct.Profile = adjunct.Profile;
            dbAdjunct.Label = adjunct.Label;
            dbAdjunct.Language = adjunct.Language;
            dbAdjunct.ExternalId = adjunct.ExternalId;
            dbAdjunct.Origin = adjunct.Origin;
            dbAdjunct.Type = adjunct.Type;
            dbAdjunct.Provides = adjunct.Provides;
            dbAdjunct.Motivation = adjunct.Motivation;
        }
        else
        {
            dbAdjunct = adjunct;
            dbAdjunct.Created = DateTime.UtcNow;

            if (requiresIngest)
            {
                // Engine will set the real size; disregard any submitted value
                dbAdjunct.Size = null;
                await IncrementAdjunctCount(adjunct.AssetId.Customer, adjunct.AssetId.Space, cancellationToken);
            }
            else if (!adjunct.HasOriginOrExternalId())
            {
                // No content yet, so no bytes; disregard any submitted value
                dbAdjunct.Size = 0;
            }

            await dbContext.Adjuncts.AddAsync(dbAdjunct, cancellationToken);
        }

        if (!requiresIngest && adjunct.HasOriginOrExternalId())
        {
            // External adjunct — no Engine involvement, so finalise now. Additionally, an adjunct without 'origin' or
            // 'externalId' has content to come in a later step, so isn't finished
            dbAdjunct.Finished = DateTime.UtcNow;
        }

        return new AdjunctDocument(dbAdjunct, existingAdjunct, requiresIngest);
    }

    /// <summary>
    /// Updates an existing adjunct via <see cref="HandleAdjunct"/>, with the incoming values being a copy of
    /// <paramref name="dbAdjunct"/> with <paramref name="modify"/> applied.
    /// </summary>
    /// <remarks>
    /// <see cref="HandleAdjunct"/> compares the incoming adjunct with the tracked entity, so they must be different
    /// objects: modifying <paramref name="dbAdjunct"/> directly would lose what changed.
    /// </remarks>
    public Task<AdjunctDocument> UpdateAdjunct(Adjunct dbAdjunct, Action<Adjunct> modify,
        CancellationToken cancellationToken)
    {
        var incoming = dbAdjunct.Clone();
        modify(incoming);
        return HandleAdjunct(incoming, dbAdjunct, cancellationToken);
    }

    /// <summary>
    /// Verify that no update would remove the content source ('origin' or 'externalId') of an existing adjunct. This is
    /// a safety check to prevent accidental removal of content.
    /// </summary>
    /// <param name="adjuncts">Incoming adjuncts paired with existing adjunct, or null if this is a create</param>
    /// <returns>Error message if any update would remove content source, else null</returns>
    public static string? ValidateContentSourceNotRemoved(IEnumerable<(Adjunct Incoming, Adjunct? Existing)> adjuncts)
    {
        var removingContent = adjuncts
            .Where(a => a.Existing?.HasOriginOrExternalId() == true && !a.Incoming.HasOriginOrExternalId())
            .Select(a => a.Incoming.Identifier())
            .ToList();

        return removingContent.Count == 0
            ? null
            : "Either 'origin' or 'externalId' must be supplied when updating an adjunct that already has one. " +
              $"Invalid: {string.Join(", ", removingContent)}";
    }

    private Task IncrementAdjunctCount(int customerId, int space, CancellationToken cancellationToken) =>
        dbContext.CustomerStorages
            .Where(cs => cs.Customer == customerId && (cs.Space == null || cs.Space == space))
            .UpdateFromQueryAsync(cs => new CustomerStorage
            {
                NumberOfStoredAdjuncts = cs.NumberOfStoredAdjuncts + 1
            }, cancellationToken);

    /// <summary>
    /// Sends engine ingest and deliverable-modified notifications for a processed set of adjuncts.
    /// </summary>
    /// <returns>True if all notifications were sent successfully.</returns>   
    public async Task<bool> SendNotifications(ICollection<AdjunctDocument> adjuncts, CancellationToken cancellationToken)
    {
        var toIngest = adjuncts
            .Where(a => a.RequiresIngest)
            .Select(a => a.Processed)
            .ToList();

        bool allSent = true;
        if (toIngest.Count > 0)
        {
            var sent = await notificationSender.SendIngestAdjunctRequest(toIngest, cancellationToken);
            allSent = sent == toIngest.Count;
        }

        var notifications = adjuncts
            .Select(a => a.IsUpdate
                ? NotificationRecord<Adjunct>.Update(a.Original, a.Processed, a.RequiresIngest)
                : NotificationRecord<Adjunct>.Create(a.Processed))
            .ToList();

        await deliverableNotificationSender.SendDeliverableModifiedMessage(notifications, cancellationToken);
        return allSent;
    }
}

/// <summary>
/// Wraps a processed adjunct entity together with its pre-update snapshot and ingest intent.
/// </summary>
public class AdjunctDocument(Adjunct adjunct, Adjunct? existingAdjunct, bool requiresIngest)
{
    /// <summary>
    /// Whether the adjunct is to be ingested by Engine (it has an 'origin', or content was uploaded)
    /// </summary>
    public bool RequiresIngest { get; } = requiresIngest;
    
    [MemberNotNullWhen(true, nameof(Original))]
    public bool IsUpdate => Original != null;
    
    public Adjunct? Original { get; } = existingAdjunct;
    
    public Adjunct Processed { get; set; } = adjunct;
}
