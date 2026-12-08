namespace DLCS.Model.Assets;

public static class AdjunctX
{
    /// <summary>
    /// Returns true if the adjunct has an 'origin' to ingest its content from.
    /// </summary>
    /// <remarks>
    /// External adjuncts have no origin and are not ingested. Adjuncts with uploaded content are also hosted by DLCS
    /// but have no 'origin' - see <see cref="IsHosted"/>.
    /// </remarks>
    public static bool HasOrigin(this Adjunct adjunct) => !string.IsNullOrWhiteSpace(adjunct.Origin);

    /// <summary>
    /// Returns true if the adjunct is or will be hosted by DLCS: it has an 'origin' to ingest from, or uploaded content.
    /// External adjuncts, and adjuncts without content, are not hosted.
    /// </summary>
    public static bool IsHosted(this Adjunct adjunct) => adjunct.HasOrigin() || adjunct.HasUploadedContent();

    /// <summary>
    /// Returns true if the adjunct's content was supplied directly to the API, rather than from an 'origin'.
    /// </summary>
    public static bool HasUploadedContent(this Adjunct adjunct) => !string.IsNullOrWhiteSpace(adjunct.UploadedContent);

    /// <summary>
    /// Get the location to ingest the adjunct's content from: its uploaded content, or else its 'origin'.
    /// </summary>
    /// <returns>Location of content, or null if the adjunct has none (e.g. external adjuncts)</returns>
    public static string? GetIngestOrigin(this Adjunct adjunct)
        => adjunct.HasUploadedContent() ? adjunct.UploadedContent : adjunct.Origin;

    /// <summary>
    /// Returns true if the adjunct has content: an 'origin', an 'externalId' or uploaded content.
    /// </summary>
    public static bool HasContent(this Adjunct adjunct) => adjunct.HasOriginOrExternalId() || adjunct.HasUploadedContent();

    /// <summary>
    /// Returns true if the adjunct has an 'origin' (hosted) or an 'externalId' (external).
    /// </summary>
    /// <remarks>
    /// Adjuncts can be created without either, with binary content supplied in a later step. This only checks for
    /// 'origin' / 'externalId' - it does not indicate whether the adjunct has content, as content supplied directly
    /// (rather than ingested from an origin) leaves both empty - see <see cref="HasContent"/>.
    /// </remarks>
    public static bool HasOriginOrExternalId(this Adjunct adjunct) => adjunct.HasOrigin() || adjunct.ExternalId != null;

    /// <summary>
    /// Returns true if the adjunct's bytes count towards a customer's stored-adjunct <em>size</em>.
    /// </summary>
    /// <remarks>
    /// An adjunct at a customer's optimised origin keeps its bytes in that origin, so Protagonist isn't storing them -
    /// its size must not count towards storage totals. Uploaded content is also optimised, as it is served from where
    /// it was uploaded, but that is the DLCS origin bucket so it does count. External adjuncts aren't hosted at all.
    /// </remarks>
    public static bool CountsTowardStoredSize(this Adjunct adjunct)
        => adjunct.HasUploadedContent() || (adjunct.HasOrigin() && !adjunct.Optimised);
}
