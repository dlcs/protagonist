using CleanupHandler.Infrastructure;
using DLCS.AWS.SQS;
using DLCS.Core.Collections;
using DLCS.Model.Assets;
using DLCS.Repository;
using DLCS.Repository.Adjuncts;
using DLCS.Web.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CleanupHandler.Adjunct;

public class AdjunctUpdatedHandler(
    IOptions<CleanupHandlerSettings> handlerSettings,
    IAdjunctBucketOperations adjunctBucketOperations,
    DlcsContext dlcsContext,
    ILogger<AdjunctUpdatedHandler> logger) : IMessageHandler
{
    private readonly CleanupHandlerSettings settings = handlerSettings.Value;
    
    public async Task<bool> HandleMessage(QueueMessage message, CancellationToken cancellationToken = default)
    {
        var request = MessageParser.TryParseUpdatedMessage<DLCS.Model.Assets.Adjunct>(message, logger);
        if (request == null) return false;
        
        using (LogContextHelpers.SetCorrelationId(message.MessageId))
        {
            var adjunctBefore = request.DeliverableBeforeUpdate!;

            var adjunctAfter = dlcsContext.Adjuncts.FindAdjunct(request.DeliverableAfterUpdate!.Id,
                request.DeliverableAfterUpdate.AssetId).SingleOrDefault();

            if (adjunctAfter == null)
            {
                logger.LogInformation("Adjunct {Asset}/{Id} not in database, aborting",
                    adjunctBefore.AssetId, adjunctBefore.Id);
                return true;
            }
            
            logger.LogDebug("Processing update adjunct notification for {Asset}/{Id}", adjunctBefore.AssetId, adjunctBefore.Id);

            // Delete uploaded content once the adjunct no longer points at it, e.g. replaced by an 'origin' or
            // 'externalId'. This compares locations, not content: uploading again overwrites the same location, so
            // isn't deleted. 'after' is the current DB state, so a later re-upload to this location isn't deleted
            if (adjunctBefore.HasUploadedContent() && adjunctBefore.UploadedContent != adjunctAfter.UploadedContent)
            {
                await adjunctBucketOperations.DeleteUploadedContent(adjunctBefore, settings);
            }

            if (NoCleanupRequired(adjunctBefore, adjunctAfter))
            {
                logger.LogDebug("No cleanup required, aborting");
                return true;
            }
            
            await adjunctBucketOperations.DeleteFromStorageBucket(adjunctBefore, settings);

            return true;
        }
    }

    // We only cleanup the stored copy when the adjunct has moved from an 'origin' to having none (external, or uploaded
    // content - which is served from the origin bucket, so Engine doesn't store a copy). External adjuncts and those
    // without content have nothing stored, so there is nothing to clean up
    private static bool NoCleanupRequired(DLCS.Model.Assets.Adjunct adjunctBefore, DLCS.Model.Assets.Adjunct adjunctAfter) =>
        !adjunctBefore.HasOrigin() || !adjunctAfter.Origin.IsNullOrEmpty();
}
