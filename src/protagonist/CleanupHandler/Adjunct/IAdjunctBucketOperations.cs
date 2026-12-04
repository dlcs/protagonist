using CleanupHandler.Infrastructure;

namespace CleanupHandler.Adjunct;

public interface IAdjunctBucketOperations
{
    /// <summary>
    /// Deletes the copy of an adjunct that Engine stored in the storage bucket when ingesting it from a non-optimised
    /// origin
    /// </summary>
    /// <param name="adjunct">The adjunct to remove</param>
    /// <param name="settings">Settings for the handler. Nothing is deleted unless the storage bucket is configured</param>
    Task DeleteFromStorageBucket(DLCS.Model.Assets.Adjunct adjunct, CleanupHandlerSettings settings);

    /// <summary>
    /// Deletes content uploaded for an adjunct via the API ('/content') from its 'UploadedContent' location. Does
    /// nothing if the adjunct doesn't have uploaded content
    /// </summary>
    /// <param name="adjunct">The adjunct whose uploaded content should be removed</param>
    /// <param name="settings">Settings containing the location of the origin bucket</param>
    Task DeleteUploadedContent(DLCS.Model.Assets.Adjunct adjunct, CleanupHandlerSettings settings);
}
