using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DLCS.Core.Strings;
using DLCS.Core.Types;
using Microsoft.AspNetCore.Http;

namespace DLCS.Web.Auth;

/// <summary>
/// Settings for signing the short-lived URLs that the API redirects requests for an adjunct's content to
/// </summary>
public class AdjunctContentSigningSettings
{
    /// <summary>
    /// API only. Whether requests for an adjunct's content are redirected to a signed URL that bypasses access control.
    /// If false they are redirected to the adjunct's 'publicId' instead, which is subject to any access control
    /// implied by the asset's roles. Defaults to false
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Secret shared by API (which signs) and Orchestrator (which validates). If not set, signing is disabled.
    /// Must be at least <see cref="AdjunctContentSigner.MinSecretBytes"/> bytes and randomly generated
    /// (e.g. "openssl rand -hex 32"), as anyone with a signed URL can try to guess it offline
    /// </summary>
    public string? Secret { get; set; }

    /// <summary>
    /// How long, in seconds, a signed URL is valid for. Defaults to 5 seconds, which covers a client following the
    /// redirect, including a new TLS connection on a slow network, with margin.
    /// </summary>
    public int LifetimeSecs { get; set; } = 5;

    /// <summary>
    /// Allowance, in seconds, for differences between the API's and Orchestrator's clocks. Defaults to 1 second, as
    /// hosts using a time sync service (e.g. Amazon Time Sync) are typically within a millisecond of each other
    /// </summary>
    public int ClockSkewSecs { get; set; } = 1;
}

/// <summary>
/// Result of validating the signature on a request for an adjunct's content
/// </summary>
public enum AdjunctContentSignature
{
    /// <summary>
    /// The request isn't signed
    /// </summary>
    NotPresent,

    /// <summary>
    /// The request is signed, for this adjunct, and hasn't expired
    /// </summary>
    Valid,

    /// <summary>
    /// The request is signed but the signature is wrong, for another adjunct, expired or can't be validated
    /// </summary>
    Invalid,
}

/// <summary>
/// Signs and validates the short-lived URLs that let API hand off a request for an adjunct's content to Orchestrator.
/// A valid signature bypasses access control, as the caller has already been authorised by API credentials.
/// </summary>
/// <remarks>
/// Signed requests are served by Orchestrator on a route of their own, <see cref="RoutePrefix"/>, rather than the
/// adjunct's 'publicId'. This allows them to be handled separately (e.g. never cached) by anything in front of
/// Orchestrator, regardless of response headers.
///
/// The signed value is "adjc|v1|{expires}|{customer}/{space}/{asset}/{adjunctId}", where {expires} is a unix
/// timestamp. Both are added to the query string, as <see cref="ExpiresParam"/> and <see cref="SignatureParam"/>.
/// </remarks>
public class AdjunctContentSigner
{
    /// <summary>
    /// Route Orchestrator serves signed requests for an adjunct's content on
    /// </summary>
    public const string RoutePrefix = "adjuncts-content";

    /// <summary>
    /// Minimum length of secret, in bytes
    /// </summary>
    public const int MinSecretBytes = 32;

    public const string ExpiresParam = "expires";
    public const string SignatureParam = "signature";

    private const string SignaturePrefix = "adjc|v1";

    private readonly byte[] secret;
    private readonly int lifetimeSecs;
    private readonly int clockSkewSecs;
    private readonly TimeProvider timeProvider;

    /// <summary>
    /// Whether signing is configured. If false no URLs are signed and every signature is invalid
    /// </summary>
    public bool IsEnabled { get; }

    /// <summary>
    /// Why signing is disabled, if a secret is set but the settings are invalid. Null if signing is enabled or no
    /// secret is set
    /// </summary>
    /// <remarks>
    /// Invalid settings disable signing rather than throwing, so they don't prevent anything else being served
    /// </remarks>
    public string? ConfigurationError { get; }

    public AdjunctContentSigner(AdjunctContentSigningSettings settings, TimeProvider? timeProvider = null)
    {
        this.timeProvider = timeProvider ?? TimeProvider.System;
        lifetimeSecs = settings.LifetimeSecs;
        clockSkewSecs = Math.Max(settings.ClockSkewSecs, 0);

        if (!settings.Secret.HasText())
        {
            secret = [];
            return;
        }

        secret = Encoding.UTF8.GetBytes(settings.Secret);
        ConfigurationError = GetConfigurationError(secret, lifetimeSecs);
        IsEnabled = ConfigurationError == null;
    }

    private static string? GetConfigurationError(byte[] secret, int lifetimeSecs)
    {
        // The signed value is public, so a short or guessable secret could be found offline from any signed URL
        if (secret.Length < MinSecretBytes)
        {
            return $"AdjunctContentSigning:Secret must be at least {MinSecretBytes} bytes but is {secret.Length}";
        }

        return lifetimeSecs <= 0
            ? $"AdjunctContentSigning:LifetimeSecs must be greater than 0 but is {lifetimeSecs}"
            : null;
    }

    /// <summary>
    /// Get the query string that authorises a request for the specified adjunct's content
    /// </summary>
    /// <returns>Query string, without leading '?', or null if signing isn't configured</returns>
    public string? GetQueryString(AssetId assetId, string adjunctId)
    {
        if (!IsEnabled) return null;

        var expires = timeProvider.GetUtcNow().ToUnixTimeSeconds() + lifetimeSecs;
        return $"{ExpiresParam}={expires}&{SignatureParam}={GetSignature(expires, assetId, adjunctId)}";
    }

    /// <summary>
    /// Get the signed path, relative to Orchestrator's root, that serves the specified adjunct's content
    /// </summary>
    /// <returns>Path, without leading '/', or null if signing isn't configured</returns>
    public string? GetSignedPath(AssetId assetId, string adjunctId)
    {
        var queryString = GetQueryString(assetId, adjunctId);
        return queryString == null ? null : $"{RoutePrefix}/{assetId}/{adjunctId}?{queryString}";
    }

    /// <summary>
    /// Validate the signature, if any, on a request for the specified adjunct's content
    /// </summary>
    public AdjunctContentSignature Validate(IQueryCollection query, AssetId assetId, string adjunctId)
    {
        var hasExpires = query.TryGetValue(ExpiresParam, out var expiresValue);
        var hasSignature = query.TryGetValue(SignatureParam, out var signatureValue);
        if (!hasExpires && !hasSignature) return AdjunctContentSignature.NotPresent;

        if (!IsEnabled ||
            !long.TryParse(expiresValue, NumberStyles.None, CultureInfo.InvariantCulture, out var expires) ||
            !signatureValue.ToString().HasText())
        {
            return AdjunctContentSignature.Invalid;
        }

        // Reject expired signatures, and those that expire later than a signature generated now would, so a signed
        // URL can never be valid for longer than the configured lifetime
        var now = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        if (now - clockSkewSecs > expires || expires > now + lifetimeSecs + clockSkewSecs)
        {
            return AdjunctContentSignature.Invalid;
        }

        var expected = Encoding.ASCII.GetBytes(GetSignature(expires, assetId, adjunctId));
        var actual = Encoding.ASCII.GetBytes(signatureValue.ToString().ToLowerInvariant());
        return CryptographicOperations.FixedTimeEquals(expected, actual)
            ? AdjunctContentSignature.Valid
            : AdjunctContentSignature.Invalid;
    }

    private string GetSignature(long expires, AssetId assetId, string adjunctId)
    {
        var signedValue = $"{SignaturePrefix}|{expires}|{assetId}/{adjunctId}";
        var hash = HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(signedValue));
        return Convert.ToHexStringLower(hash);
    }
}
