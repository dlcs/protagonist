namespace DLCS.Model.Assets;

public static class AdjunctX
{
    /// <summary>
    /// Returns true if the adjunct is or will be hosted by DLCS by ingesting from an origin.
    /// </summary>
    /// <remarks>
    /// External adjuncts have no origin and are not ingested. Adjuncts with uploaded content are stored by DLCS but
    /// have no origin, so are not ingested either - see <see cref="IsStoredByDlcs"/>.
    /// </remarks>
    public static bool IsHosted(this Adjunct adjunct) => !string.IsNullOrWhiteSpace(adjunct.Origin);

    /// <summary>
    /// Returns true if the adjunct's content is, or will be, stored by DLCS. This is either because it is ingested
    /// from an 'origin' or because content was uploaded directly.
    /// </summary>
    /// <remarks>Used for storage accounting and cleanup of stored bytes.</remarks>
    public static bool IsStoredByDlcs(this Adjunct adjunct) => adjunct.IsHosted() || adjunct.HasUploadedContent;

    /// <summary>
    /// Returns true if the adjunct has an 'origin' (hosted) or an 'externalId' (external).
    /// </summary>
    /// <remarks>
    /// Adjuncts can be created without either, with binary content supplied in a later step. This only checks for
    /// 'origin' / 'externalId' - it does not indicate whether the adjunct has content, as content supplied directly
    /// (rather than ingested from an origin) leaves both empty. See <see cref="HasContent"/>.
    /// </remarks>
    public static bool HasOriginOrExternalId(this Adjunct adjunct) => adjunct.IsHosted() || adjunct.ExternalId != null;

    /// <summary>
    /// Returns true if the adjunct has content, or a source of content: an 'origin', an 'externalId' or content
    /// uploaded directly.
    /// </summary>
    public static bool HasContent(this Adjunct adjunct) =>
        adjunct.HasOriginOrExternalId() || adjunct.HasUploadedContent;

    /// <summary>
    /// Returns true if the adjunct's bytes count towards a customer's stored-adjunct <em>size</em>.
    /// </summary>
    /// <remarks>
    /// A hosted adjunct at an optimised origin keeps its bytes in the customer's origin, so Protagonist isn't storing
    /// them - its size must not count towards storage totals. External adjuncts aren't stored at all.
    /// </remarks>
    public static bool CountsTowardStoredSize(this Adjunct adjunct) => adjunct.IsStoredByDlcs() && !adjunct.Optimised;
}
