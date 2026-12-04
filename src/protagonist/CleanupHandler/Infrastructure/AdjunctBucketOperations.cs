using CleanupHandler.Adjunct;
using DLCS.AWS.S3;
using DLCS.AWS.S3.Models;
using DLCS.Model.Assets;
using Microsoft.Extensions.Logging;

namespace CleanupHandler.Infrastructure;

public class AdjunctBucketOperations(ILogger<AdjunctBucketOperations> logger, IStorageKeyGenerator storageKeyGenerator, IBucketWriter bucketWriter) : IAdjunctBucketOperations
{
    /// <inheritdoc />
    public async Task DeleteFromStorageBucket(DLCS.Model.Assets.Adjunct adjunct, CleanupHandlerSettings settings)
    {
        if (string.IsNullOrEmpty(settings.AWS.S3.StorageBucket))
        {
            logger.LogDebug("No StorageBucket configured - stored adjunct will not be deleted. {Id}", adjunct.Id);
            return;
        }

        var storageKey = storageKeyGenerator.GetStoredAdjunctLocation(adjunct.AssetId, adjunct);
        logger.LogInformation("Deleting stored adjunct from {StorageKey}", storageKey);
        await bucketWriter.DeleteFromBucket(storageKey);
    }

    /// <inheritdoc />
    public async Task DeleteUploadedContent(DLCS.Model.Assets.Adjunct adjunct, CleanupHandlerSettings settings)
    {
        if (!adjunct.HasUploadedContent()) return;

        if (string.IsNullOrEmpty(settings.AWS.S3.OriginBucket))
        {
            logger.LogDebug("No OriginBucket configured - uploaded adjunct content will not be deleted. {Id}",
                adjunct.Id);
            return;
        }
        
        var uploadLocation = RegionalisedObjectInBucket.Parse(adjunct.UploadedContent!, true)!;

        logger.LogInformation("Deleting uploaded adjunct content from {UploadLocation}", uploadLocation);
        await bucketWriter.DeleteFromBucket(uploadLocation);
    }
}
