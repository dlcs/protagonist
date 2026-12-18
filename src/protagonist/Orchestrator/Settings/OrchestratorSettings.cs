using System;
using System.Collections.Generic;
using System.Linq;
using DLCS.Core.Caching;
using DLCS.Core.Settings;
using DLCS.Web.Auth;
using DLCS.Web.Response;

namespace Orchestrator.Settings;

public class OrchestratorSettings
{
    /// <summary>
    /// PathBase to host app on.
    /// </summary>
    public string PathBase { get; set; }

    /// <summary>
    /// Regex for S3-origin, for objects uploaded directly to DLCS.
    /// </summary>
    public string S3OriginRegex { get; set; }
    
    /// <summary>
    /// The system maximum width value. Images will not be generated that exceed this.
    /// </summary>
    public int MaxWidth { get; set; } = SystemDefaults.MaxWidth;
    
    /// <summary>
    /// Whether to enforce strict image request validation, rejecting requests that are not in the expected format for
    /// IIIF ImageApi version.
    /// </summary>
    /// <summary>See ADR 0011 for more details</summary>
    public bool StrictImageRequestParsing { get; set; } = true;

    /// <summary>
    /// Whether an image request may be served larger than the region it asks for. Default true, the behaviour before
    /// this setting (v2 explicit sizes and v3 '^' sizes enlarge up to maxWidth). Set false to stop upscaling - e.g. via
    /// SSM /protagonist_new/AllowUpscaling, as Wellcome's deployment does. False:
    /// IIIF v2 - a size larger than the region is forwarded to the image server at the region's own size (v2 upscaling
    /// is ill-defined, so this is not an error);
    /// IIIF v3 - a '^' size larger than the region is a 400, and info.json does not list the 'sizeUpscaling' feature
    /// ('^max' too, unless maxWidth permits no more than the region);
    /// both - info.json advertises maxWidth only when it is smaller than the image.
    /// True: v2 explicit sizes and v3 '^' sizes enlarge up to maxWidth, info.json always advertises maxWidth, and v3
    /// info.json lists 'sizeUpscaling'.
    /// An upscale renders a canvas many times the image for no extra detail. See ADR 0011.
    /// </summary>
    public bool AllowUpscaling { get; set; } = true;

    /// <summary>
    /// Which image-server is handling downstream tile requests
    /// </summary>
    /// <remarks>
    /// Ideally the Orchestrator should be agnostic to this but, for now at least, the downstream image server will
    /// be useful to know for toggling some functionality
    /// </remarks>
    public ImageServer ImageServer { get; set; } = ImageServer.Cantaloupe;

    /// <summary>
    /// If true info.json status codes can be non-200. This would only happen if the image for requires auth and the
    /// user doesn't have appropriate access.
    /// </summary>
    /// <remarks>
    /// Pre-IIIF Auth flow 2, info.json could returns a non-2xx to reflect the status of the asset being requested.
    /// This is disabled by default but can be enabled, for legacy reasons, via this flag. The plan is to remove auth1
    /// support shortly, this is a safety switch to re-enable should we run into issues.
    /// </remarks>
    public bool InfoJsonCanBeNon200 { get; set; }

    /// <summary>
    /// Configuration for specifying paths to images stored on fast disk.
    /// </summary>
    public Dictionary<ImageServer, ImageServerConfig> ImageServerPathConfig { get; set; } = new();

    /// <summary>
    /// The current <see cref="ImageServerConfig"/> object
    /// </summary>
    public ImageServerConfig ImageServerConfig => ImageServerPathConfig[ImageServer];

    /// <summary>
    /// Folder template for downloading resources to.
    /// </summary>
    public string ImageFolderTemplateOrchestrator { get; set; }

    /// <summary>
    /// If true, requests for info.json will cause image to be orchestrated.
    /// </summary>
    public bool OrchestrateOnInfoJson { get; set; } = true;

    /// <summary>
    /// If true, asset paths on single-item and NamedQuery manifests are rewritten in accordance with
    /// <see cref="PathTemplateOptions"/>.
    /// If false, native paths are always used.
    /// </summary>
    public bool RewriteAssetPathsOnManifests { get; set; }
    
    /// <summary>
    /// Optional date, any info.json files generated prior to this date will be considered stale and regenerated.
    /// </summary>
    public DateTime? OldestAllowedInfoJson { get; set; }
    
    /// <summary>
    /// Optional date, the point the asset metadata table was introduced, and all assets saved after this point
    /// should retrieve thumb sizes from this table
    /// </summary>
    public DateTime? ThumbsMetadataDate { get; set; }

    /// <summary>
    /// If <see cref="OrchestrateOnInfoJson"/> is true, this is the max number of requests that will be honoured
    /// </summary>
    public int OrchestrateOnInfoJsonMaxCapacity { get; set; } = 50;

    /// <summary>
    /// String used for salting requests to API
    /// </summary>
    public string ApiSalt { get; set; }

    /// <summary>
    /// Default Presentation API Version to conform to when returning presentation resources  
    /// </summary>
    public IIIF.Presentation.Version DefaultIIIFPresentationVersion { get; set; } = IIIF.Presentation.Version.V3;
    
    /// <summary>
    /// Default Image API Version to conform to when returning image description resources
    /// </summary>
    public IIIF.ImageApi.Version DefaultIIIFImageVersion { get; set; } = IIIF.ImageApi.Version.V3;
    
    /// <summary>
    /// Root URL for dlcs api
    /// </summary>
    public Uri ApiRoot { get; set; }

    /// <summary>
    /// The thumbnail that is the default target size for rendering manifests such as NQs. We won't necessarily
    /// render a thumbnail of this size but will aim to get as close as possible.
    /// </summary>
    public int TargetThumbnailSize { get; set; } = 200;

    public ReingestOnOrchestrationSettings ReingestOnOrchestration { get; set; } = new();

    public ProxySettings Proxy { get; set; } = new();

    public CacheSettings Caching { get; set; } = new();

    public AuthSettings Auth { get; set; } = new();

    public NamedQuerySettings NamedQuery { get; set; } = new();

    public ImageIngestSettings ImageIngest { get; set; } = new();

    public GatewayTokenSettings GatewayToken { get; set; } = new();

    /// <summary>
    /// Settings for validating signed requests for an adjunct's content, which API redirects '/content' requests to.
    /// A valid signature bypasses access control. Must be configured with the same secret as API
    /// </summary>
    public AdjunctContentSigningSettings AdjunctContentSigning { get; set; } = new();

    /// <summary>
    /// Maximum permitted size in bytes for annotation adjuncts that are loaded into memory for id-rewriting.
    /// Defaults to 5 MB.
    /// </summary>
    public long MaxAdjunctSizeBytes { get; set; } = 5 * 1024 * 1024;
}

/// <summary>
/// Settings controlling the HMAC signature that is sent to the downstream image-server to prove that a request
/// originated from Orchestrator.
/// </summary>
public class GatewayTokenSettings
{
    /// <summary>
    /// Secret shared with the image-server, used to sign outgoing image-server requests.
    /// If not set no signature is generated and no header is sent.
    /// </summary>
    public string? Secret { get; set; }

    /// <summary>
    /// Size, in seconds, of the sliding time-bucket that a signature is generated for. This must match the value used
    /// by the image-server. Defaults to 30 minutes.
    /// </summary>
    public int WindowSecs { get; set; } = 1800;
}

public class ProxySettings
{
    /// <summary>
    /// Get the root path that thumb handler is listening on
    /// </summary>
    public string ThumbsPath { get; set; } = "thumbs";

    /// <summary>
    /// Whether resizing thumbs is supported
    /// </summary>
    public bool CanResizeThumbs { get; set; }

    /// <summary>
    /// Get the root path that thumb handler is listening on
    /// </summary>
    public string ThumbResizePath { get; set; } = "thumbs";

    /// <summary>
    /// A collection of resize config for serving resized thumbs rather than handling requests via image-server
    /// </summary>
    public Dictionary<string, ThumbUpscaleConfig> ThumbUpscaleConfig { get; set; } = new();

    /// <summary>
    /// If true details of proxied location are added as x-proxy-* headers. Intended for debug use only.
    /// </summary>
    public bool AddProxyDebugHeaders { get; set; } = false;
    
    /// <summary>
    /// If true, Yarp will proxy to S3 optimised origins using presigned URLs.
    /// Else, Yarp will proxy to the S3 https URL directly. 
    /// </summary>
    /// <remarks>
    /// Direct URL access requires the object to be publicly available, or for a bucket policy to be configured to allow
    /// access, e.g. with aws:sourceVpce or aws:sourceVpc access allowed.
    /// </remarks>
    public bool UsePresignedUrlsForOptimised { get; set; } = true;
    
    /// <summary>
    /// If true, Yarp will proxy to S3 optimised origins using presigned URLs.
    /// Else, Yarp will proxy to the S3 https URL directly. 
    /// </summary>
    /// <remarks>
    /// Direct URL access requires the object to be publicly available, or for a bucket policy to be configured to allow
    /// access, e.g. with aws:sourceVpce or aws:sourceVpc access allowed.
    /// </remarks>
    public bool UsePresignedUrlsForDlcs { get; set; } = false;

    /// <summary>
    /// Number of seconds for which PresignedUrls are valid. Only used if UsePresignedUrlsForProxy = true
    /// </summary>
    public int PresignedUrlExpirySecs { get; set; } = 600;
}

/// <summary>
/// Represents resize logic for a set of assets
/// </summary>
public class ThumbUpscaleConfig
{
    /// <summary>
    /// Regex to validate image Id against, the entire asset Id will be used (e.g. 2/2/my-image-name)
    /// </summary>
    public string AssetIdRegex { get; set; }

    /// <summary>
    /// The maximum % size difference for upscaling.
    /// </summary>
    public int UpscaleThreshold { get; set; }
}

public class ImageIngestSettings
{
    /// <summary>
    /// A list of thumbnails that will be added to every asset regardless of the thumbnail policy
    /// </summary>
    /// <remarks>
    /// This is an Engine concern and ideally shouldn't be in Orchestrator but Orchestrator needs to be aware when
    /// calculating sizes of images for when AssetApplicationMetadata doesn't exist
    /// </remarks>
    public List<string> DefaultThumbs { get; set; } = new();
}

public class AuthSettings
{
    /// <summary>
    /// Format of authToken, used to generate token id.
    /// {0} is replaced with customer id
    /// </summary>
    public string CookieNameFormat { get; set; } = "dlcs-token-{0}";

    /// <summary>
    /// Format of authToken for IIIF Auth v2. {0} is replaced with customer id
    /// </summary>
    public string Auth2CookieNameFormat { get; set; } = "dlcs-auth2-{0}";

    /// <summary>
    /// A list of domains to set on auth cookie.
    /// </summary>
    public List<string> CookieDomains { get; set; } = new();

    /// <summary>
    /// If true the current domain is automatically added to auth token domains.
    /// </summary>
    public bool UseCurrentDomainForCookie { get; set; } = true;

    /// <summary>
    /// A list of supported auth profiles for Access Cookie Services that are non-standard.
    /// </summary>
    public List<string> SupportedAccessCookieProfiles { get; set; } =
        new() { "http://iiif.io/api/auth/0/login/clickthrough" };

    /// <summary>
    /// A boolean controlling whether to throw an exception if an unsupported auth Profile is encountered, either from
    /// IIIF spec or <see cref="SupportedAccessCookieProfiles"/>. If false then null returned
    /// </summary>
    public bool ThrowIfUnsupportedProfile { get; set; } = false;
    
    /// <summary>
    /// URI template configuration for auth paths 
    /// </summary>
    public PathTemplateOptions AuthPathRules { get; set; }
    
    /// <summary>
    /// URI template configurations for IIIF Auth 2.0 paths
    /// </summary>
    public TypedPathTemplateOptions Auth2PathRules { get; set; }
    
    /// <summary>
    /// URL root for service handling IIIF Authorization 2.0 flow requests
    /// </summary>
    public Uri Auth2ServiceRoot { get; set; }

    /// <summary>
    /// Timeout, in seconds, for Http requests to auth service
    /// </summary>
    public int AuthTimeoutSecs { get; set; } = 5;

    /// <summary>
    /// Maximum number of concurrent requests to auth service when fetching auth services for multiple assets and
    /// adjuncts (e.g. when building a manifest)
    /// </summary>
    public int AuthServicesConcurrency { get; set; } = 30;

    /// <summary>
    /// Settings for identifying requests that came via a CDN, used to determine the client IP
    /// </summary>
    public CdnOriginVerifySettings CdnOriginVerify { get; set; } = new();

    /// <summary>
    /// Number of proxies between load balancer and Orchestrator that append to x-forwarded-for (e.g. Varnish
    /// sidecar), used to determine the client IP. All requests must go through these proxies.
    /// </summary>
    public int InternalProxyHops { get; set; } = 1;
}

/// <summary>
/// Settings for identifying requests that came via a CDN (e.g. CloudFront, Cloudflare) in front of the load balancer,
/// using a secret custom header added by the CDN. Used to determine client IP from x-forwarded-for when Orchestrator is
/// accessible both via the CDN and directly via load balancer.
/// </summary>
public class CdnOriginVerifySettings
{
    /// <summary>
    /// Name of custom header added by the CDN
    /// </summary>
    public string HeaderName { get; set; } = "X-Origin-Verify";

    /// <summary>
    /// Accepted secret values for <see cref="HeaderName"/>. Multiple values are supported to allow rotation. If empty,
    /// requests are never treated as coming via the CDN.
    /// </summary>
    public List<string> Secrets { get; set; } = new();

    /// <summary>
    /// Whether any secrets are configured
    /// </summary>
    public bool IsEnabled => Secrets.Any(s => !string.IsNullOrEmpty(s));
}

/// <summary>
/// Settings related to NamedQuery generation and serving
/// </summary>
public class NamedQuerySettings
{
    /// <summary>
    /// Number of seconds after which an "InProcess" control file is considered stale for.
    /// After this time has elapsed it will be recreated.
    /// </summary>
    public int ControlStaleSecs { get; set; } = 600;

    /// <summary>
    /// URL root of fireball service for PDF generation
    /// </summary>
    public Uri? FireballRoot { get; set; }
    
    /// <summary>
    /// Timeout, in ms, to wait for calls to fireball
    /// </summary>
    public int FireballTimeoutMs { get; set; } = 60000;

    /// <summary>
    /// Folder template for creating local Zip file
    /// </summary>
    public string ZipFolderTemplate { get; set; } = null!;
    
    /// <summary>
    /// Customer-specific overrides; keyed by customer Id
    /// </summary>
    public Dictionary<string, CustomerOverride> CustomerOverrides { get; set; } = new();

    /// <summary>
    /// For NQ projection the thumbnail closest to this size will be selected
    /// </summary>
    public int ProjectionThumbsize { get; set; } = 1000;
}

public class CustomerOverride
{
    /// <summary>
    /// List of roles that are whitelisted for PDF inclusion.
    /// When generating a PDF, images with roles are redacted, unless the role is on whitelist.
    /// When serving, if a PDF contains an image that has a role on the whitelist - authentication will be required.
    /// </summary>
    public List<string> PdfRolesWhitelist { get; set; } = new();
}

/// <summary>
/// Represents redirect configuration for redirecting ImageServer requests
/// </summary>
public class ImageServerConfig
{
    /// <summary>
    /// Directory separator character to use when specifying path to image.
    /// Used when constructing {image-dir} template replacement.
    /// </summary>
    public string Separator { get; set; }

    /// <summary>
    /// Path template for sending requests to image server.
    /// Supports {customer}, {space}, {image-dir} and {image} replacements.
    /// </summary>
    /// <remarks>
    /// This is the template used to construct requests to image servers. 
    /// </remarks>
    public string PathTemplate { get; set; }

    /// <summary>
    /// The prefix for forwarding requests to this image-server by supported Image Api version. The final URL sent
    /// to the image-server is {image-server-root}{url-prefix}{path-template}{image-request}
    /// </summary>
    public Dictionary<IIIF.ImageApi.Version, string> VersionPathTemplates { get; set; }

    private string? defaultVersionPathTemplate;

    /// <summary>
    /// The default version path template to use for non-versioned requests.
    /// This is the VersionPathTemplates list with highest version.
    /// </summary>
    public string DefaultVersionPathTemplate
    {
        get
        {
            if (string.IsNullOrEmpty(defaultVersionPathTemplate))
            {
                // On first request find the value with highest Version
                defaultVersionPathTemplate = VersionPathTemplates.MaxBy(t => t.Key switch
                {
                    IIIF.ImageApi.Version.Unknown => 1,
                    IIIF.ImageApi.Version.V2 => 2,
                    IIIF.ImageApi.Version.V3 => 3,
                    _ => throw new ArgumentOutOfRangeException(nameof(VersionPathTemplates),
                        "Unknown IIIFImageVersion")
                }).Value;
            }

            return defaultVersionPathTemplate;
        }
    }
}

/// <summary>
/// Settings related to reingesting on orchestration
/// </summary>
public class ReingestOnOrchestrationSettings
{
    /// <summary>
    /// This date controls how images without ImageLocation.S3 are handled.
    /// For Images created after this date, return a 404
    /// For Images created before this date, reingest  
    /// </summary>
    /// <remarks>See https://github.com/dlcs/protagonist/issues/505</remarks>
    public DateTime? EmptyImageLocationCreatedDate { get; set; }
}
