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

            if (NoCleanupRequired(adjunctBefore, adjunctAfter))
            {
                logger.LogDebug("No cleanup required, aborting");
                return true;
            }
            
            await adjunctBucketOperations.DeleteFromOriginBucket(adjunctBefore, settings);

            return true;
        }
    }

    // We only cleanup when the adjunct has moved from stored by DLCS (ingested from an origin or with uploaded content)
    // to not stored. External adjuncts and those without any content have nothing stored, so there is nothing to clean
    // up. If still stored, the bytes are at the same location so have been, or will be, overwritten
    private static bool NoCleanupRequired(DLCS.Model.Assets.Adjunct adjunctBefore, DLCS.Model.Assets.Adjunct adjunctAfter) =>
        !adjunctBefore.IsStoredByDlcs() || adjunctAfter.IsStoredByDlcs();
}
