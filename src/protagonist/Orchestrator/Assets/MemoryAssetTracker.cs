using System;
using System.Linq;
using System.Threading.Tasks;
using DLCS.Core.Caching;
using DLCS.Core.Guard;
using DLCS.Core.Strings;
using DLCS.Core.Types;
using DLCS.Model.Assets;
using DLCS.Model.Auth;
using DLCS.Model.Customers;
using IIIF;
using LazyCache;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Orchestrator.Infrastructure.DataAccess;
using Orchestrator.Settings;

namespace Orchestrator.Assets;

/// <summary>
/// <see cref="IAssetTracker"/> implementation using in-memory tracking
/// </summary>
public class MemoryAssetTracker(
    IOrchestratorAssetRepository assetRepository,
    IOrchestratorAdjunctRepository adjunctRepository,
    IAppCache appCache,
    IThumbRepository thumbRepository,
    ICustomerOriginStrategyRepository customerOriginStrategyRepository,
    IOptions<OrchestratorSettings> orchestratorOptions,
    ILogger<MemoryAssetTracker> logger)
    : IAssetTracker, IAdjunctTracker
{
    private readonly CacheSettings cacheSettings = orchestratorOptions.Value.Caching;
    private readonly ReingestOnOrchestrationSettings reingestSettings = orchestratorOptions.Value.ReingestOnOrchestration;
    private readonly int systemMaxWidth = orchestratorOptions.Value.MaxWidth;

    // Null objects to store in cache for short duration
    private static readonly OrchestrationAsset NullOrchestrationAsset =
        new() { AssetId = new AssetId(-1, -1, "__notfound__") };

    private static readonly OrchestrationAdjunct NullOrchestrationAdjunct =
        new() { Id = "__missingadjunct__", AssetId = new AssetId(-1, -1, "__notfound__") };

    public async Task<OrchestrationAsset?> GetOrchestrationAsset(AssetId assetId)
    {
        var trackedAsset = await GetOrchestrationAssetInternal(assetId);
        return IsNullItem(trackedAsset) ? null : trackedAsset;
    }

    public async Task<T?> GetOrchestrationAsset<T>(AssetId assetId) where T : OrchestrationAsset
    {
        var trackedAsset = await GetOrchestrationAssetInternal(assetId);
        if (IsNullItem(trackedAsset)) return null;

        if (trackedAsset is T typedAsset) return typedAsset;
        
        logger.LogWarning("Request for asset {AssetId} is of wrong type. Expected '{Expected}' but found '{Actual}",
            assetId, typeof(T), trackedAsset.GetType());
        return null;
    }
    
    public async Task<T?> RefreshCachedAsset<T>(AssetId assetId)
        where T : OrchestrationAsset
    {
        var cacheKey = GetCacheKey(assetId);

        var newOrchestrationAsset = await GetOrchestrationAssetFromSource(assetId, true);
        appCache.Add(cacheKey, newOrchestrationAsset,
            cacheSettings.GetMemoryCacheOptions(named: CacheOverrideKeys.OrchestrationAsset));

        return newOrchestrationAsset as T;
    }
    
    public async Task<OrchestrationAdjunct?> RefreshCachedAdjunct(string adjunctId, AssetId assetId)
    {
        var cacheKey = GetCacheKey(assetId, adjunctId);

        var newOrchestrationAdjunct = await GetOrchestrationAdjunctFromSource(adjunctId, assetId, true);
        var cacheOptions = cacheSettings.GetMemoryCacheOptions(named: CacheOverrideKeys.OrchestrationAdjunct);
        if (newOrchestrationAdjunct?.Origin == null)
        {
            // Not found, or no content yet - cache briefly, as when loaded via GetOrchestrationAdjunct
            cacheOptions.AbsoluteExpirationRelativeToNow =
                TimeSpan.FromSeconds(cacheSettings.GetTtl(CacheDuration.Short));
        }

        appCache.Add(cacheKey, newOrchestrationAdjunct ?? NullOrchestrationAdjunct, cacheOptions);
        return newOrchestrationAdjunct;
    }
    
    public async Task<OrchestrationAdjunct?> GetOrchestrationAdjunct(string adjunctId, AssetId assetId)
    {
        var trackedAdjunct = await GetOrchestrationAdjunctInternal(adjunctId, assetId);
        return IsNullItem(trackedAdjunct) ? null : trackedAdjunct;
    }

    private async Task<OrchestrationAdjunct> GetOrchestrationAdjunctInternal(string adjunctId, AssetId assetId)
    {
        var key = GetCacheKey(assetId, adjunctId);
        return await appCache.GetOrAddAsync(key, async entry =>
        {
            logger.LogTrace("Refreshing cache for {AssetId}", assetId);
            var orchestrationAdjunct = await GetOrchestrationAdjunctFromSource(adjunctId, assetId);

            if (orchestrationAdjunct != null)
            {
                if (orchestrationAdjunct.Origin == null)
                {
                    // No content yet (or external) - cache briefly, so content uploaded later is served promptly
                    entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(cacheSettings.GetTtl(CacheDuration.Short));
                }

                return orchestrationAdjunct;
            }

            logger.LogDebug("Adjunct {Id} for asset {AssetId} not found, caching null object", adjunctId, assetId);
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(cacheSettings.GetTtl(CacheDuration.Short));
            return NullOrchestrationAdjunct;

        }, cacheSettings.GetMemoryCacheOptions(named: CacheOverrideKeys.OrchestrationAdjunct));
    }
    
    private async Task<OrchestrationAsset> GetOrchestrationAssetInternal(AssetId assetId)
    {
        var key = GetCacheKey(assetId);
        return await appCache.GetOrAddAsync(key, async entry =>
        {
            logger.LogTrace("Refreshing cache for {AssetId}", assetId);
            var orchestrationAsset = await GetOrchestrationAssetFromSource(assetId);

            if (orchestrationAsset == null)
            {
                logger.LogDebug("Asset {AssetId} not found, caching null object", assetId);
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(cacheSettings.GetTtl(CacheDuration.Short));
                return NullOrchestrationAsset;
            }

            if (orchestrationAsset is OrchestrationImage orchestrationImage && orchestrationImage.IsNotFound())
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(cacheSettings.GetTtl(CacheDuration.Short));
            }

            return orchestrationAsset;

        }, cacheSettings.GetMemoryCacheOptions(named: CacheOverrideKeys.OrchestrationAsset));
    }

    private async Task<OrchestrationAdjunct?> GetOrchestrationAdjunctFromSource(string adjunctId, AssetId assetId, bool noCache = false)
    {
        var asset = await adjunctRepository.GetAdjunct(adjunctId, assetId, noCache);
        return asset == null
            ? null
            : await ConvertAdjunctToTrackedAdjunct(assetId, asset);
    }
    
    private async Task<OrchestrationAsset?> GetOrchestrationAssetFromSource(AssetId assetId, bool noCache = false)
    {
        var asset = await assetRepository.GetAsset(assetId, noCache);
        return asset == null || asset.NotForDelivery
            ? null
            : await ConvertAssetToTrackedAsset(assetId, asset);
    }

    private static string GetCacheKey(AssetId assetId, string? adjunctId = null)
        => $"Track:{assetId}" + (adjunctId is { Length: > 0 }
            ? $"_adj_{adjunctId}"
            : string.Empty);

    private static bool IsNullItem<T>(T orchestrationItem)
        => orchestrationItem switch
        {
            OrchestrationAsset orchestrationAsset => orchestrationAsset.AssetId == NullOrchestrationAsset.AssetId,
            OrchestrationAdjunct orchestrationAdjunct => orchestrationAdjunct.AssetId ==
                NullOrchestrationAdjunct.AssetId && orchestrationAdjunct.Id == NullOrchestrationAdjunct.Id,
            _ => true // unsupported, definitely don't allow
        };

    private async Task<OrchestrationAdjunct> ConvertAdjunctToTrackedAdjunct(AssetId assetId, Adjunct adjunct)
    {
        // Uploaded content has no 'origin', it is served from where it was uploaded in the DLCS origin bucket (as for
        // assets uploaded to DLCS). Adjuncts without content (or external ones) have no origin at all
        var origin = adjunct.GetIngestOrigin();
        if (string.IsNullOrEmpty(origin)) origin = null;
        var optimisedOrigin = await IsAtOptimisedOrigin(assetId, adjunct, origin);
        var orchestrationAdjunct = new OrchestrationAdjunct
        {
            Id = adjunct.Id,
            AssetId = adjunct.AssetId,
            Origin = origin,
            IIIFLink = adjunct.IIIFLink,
            MediaType = new StringValues(adjunct.MediaType),
            OptimisedOrigin = optimisedOrigin,
            Roles = adjunct.GetDeliverableRoles(),
            Metadata = GetMetadataIfRequired(adjunct.Asset!),
        };
        
        return  orchestrationAdjunct;
    }
    
    /// <summary>
    /// Whether the adjunct's content can be served directly from <paramref name="origin"/>.
    /// </summary>
    /// <remarks>
    /// Looked up from the origin strategy rather than <see cref="Adjunct.Optimised"/>, as that is only set once Engine
    /// has ingested the adjunct, so may be out of date
    /// </remarks>
    private async Task<bool> IsAtOptimisedOrigin(AssetId assetId, Adjunct adjunct, string? origin)
    {
        // Uploaded content is in the DLCS origin bucket, which is always optimised
        if (adjunct.HasUploadedContent()) return true;
        if (origin == null) return false;

        var customerOriginStrategy =
            await customerOriginStrategyRepository.GetCustomerOriginStrategy(assetId, origin);
        return customerOriginStrategy.Optimised;
    }

    private async Task<OrchestrationAsset> ConvertAssetToTrackedAsset(AssetId assetId, Asset asset)
    {
        OrchestrationAsset orchestrationAsset;
        
        if (asset.HasDeliveryChannel(AssetDeliveryChannels.Image))
        {
            var getImageLocation = assetRepository.GetImageLocation(assetId);
            var getOpenThumbs = thumbRepository.GetOpenSizes(assetId);

            await Task.WhenAll(getImageLocation, getOpenThumbs);

            var imageLocation = getImageLocation.Result;
            
            orchestrationAsset = new OrchestrationImage
            {
                S3Location = imageLocation?.S3,
                Size = new Size(asset.Width ?? 0, asset.Height ?? 0),
                MaxWidth = asset.GetEffectiveMaxWidth(systemMaxWidth),
                OpenFullMax = asset.HasRoles ? asset.OpenFullMax : null,
                OpenThumbs = getOpenThumbs.Result ?? [],
                Reingest = GetReingestFlag(asset, imageLocation),
            };
        }
        else
        {
            orchestrationAsset = new OrchestrationAsset();
        }

        if (asset.HasDeliveryChannel(AssetDeliveryChannels.File))
        {
            var origin = asset.Origin.ThrowIfNullOrEmpty(nameof(asset.Origin));
            var cos = await customerOriginStrategyRepository.GetCustomerOriginStrategy(assetId, origin);
            orchestrationAsset.Origin = origin;
            orchestrationAsset.OptimisedOrigin = cos.Optimised;
            orchestrationAsset.MediaType = new StringValues(asset.MediaType ?? "application/octet-stream");
        }
        
        return SetDefaults();

        OrchestrationAsset SetDefaults()
        {
            if (asset.HasDeliveryChannel(AssetDeliveryChannels.File))
                orchestrationAsset.Channels |= AvailableDeliveryChannel.File;
            if (asset.HasDeliveryChannel(AssetDeliveryChannels.Image))
                orchestrationAsset.Channels |= AvailableDeliveryChannel.Image;
            if (asset.HasDeliveryChannel(AssetDeliveryChannels.Timebased))
                orchestrationAsset.Channels |= AvailableDeliveryChannel.Timebased;
            
            orchestrationAsset.AssetId = assetId;
            orchestrationAsset.Roles = asset.Roles ?? [];
            orchestrationAsset.RequiresAuth = asset.HasRoles;
            orchestrationAsset.Metadata = GetMetadataIfRequired(asset);
            return orchestrationAsset;
        }
    }
    
    /// <summary>
    /// Metadata is only needed to evaluate appointment roles, so not held for other items as they're cached
    /// </summary>
    private static AssetMetadata? GetMetadataIfRequired(Asset asset)
        => asset.Roles.ContainsAppointmentRole() ? AssetMetadata.From(asset) : null;

    private bool GetReingestFlag(Asset asset, ImageLocation? imageLocation)
    {
        // Reingest on the fly if no S3Location and image was created prior to EmptyImageLocationCreatedDate
        if (!string.IsNullOrEmpty(imageLocation?.S3)) return false;
        if (!reingestSettings.EmptyImageLocationCreatedDate.HasValue) return false;

        return (asset.Created ?? DateTime.UtcNow).Date <= reingestSettings.EmptyImageLocationCreatedDate.Value.Date;
    }
}
