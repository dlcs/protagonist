using System;
using DLCS.Core.Types;
using DLCS.Web.Auth;
using FakeItEasy;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace DLCS.Web.Tests.Auth;

public class AdjunctContentSignerTests
{
    private const string Secret = "shared-secret-0123456789abcdefghij";
    private const string AdjunctId = "my-adjunct";
    private static readonly AssetId AssetId = new(1, 2, "my-asset");

    // 2026-01-01T00:00:00Z, unix 1767225600
    private static readonly DateTimeOffset FixedTime = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void GetQueryString_ReturnsNull_IfNoSecretConfigured()
    {
        var sut = GetSut(new AdjunctContentSigningSettings(), FixedTime);

        sut.IsEnabled.Should().BeFalse();
        sut.GetQueryString(AssetId, AdjunctId).Should().BeNull();
    }

    [Theory]
    [InlineData("short")]
    [InlineData("0123456789abcdef0123456789abcde")]
    public void Ctor_DisablesSigning_IfSecretShorterThan32Bytes(string secret)
    {
        var sut = GetSut(new AdjunctContentSigningSettings { Secret = secret }, FixedTime);

        sut.IsEnabled.Should().BeFalse();
        sut.ConfigurationError.Should().Contain("Secret must be at least 32 bytes");
        sut.GetQueryString(AssetId, AdjunctId).Should().BeNull();
    }

    [Fact]
    public void Ctor_Succeeds_IfSecret32Bytes()
    {
        var sut = GetSut(new AdjunctContentSigningSettings { Secret = "0123456789abcdef0123456789abcdef" }, FixedTime);

        sut.IsEnabled.Should().BeTrue();
        sut.ConfigurationError.Should().BeNull();
    }

    [Fact]
    public void Ctor_NoConfigurationError_IfNoSecretConfigured()
    {
        var sut = GetSut(new AdjunctContentSigningSettings { LifetimeSecs = 0 }, FixedTime);

        sut.IsEnabled.Should().BeFalse();
        sut.ConfigurationError.Should().BeNull("signing isn't configured, rather than misconfigured");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Ctor_DisablesSigning_IfLifetimeNotPositive(int lifetimeSecs)
    {
        var sut = GetSut(new AdjunctContentSigningSettings { Secret = Secret, LifetimeSecs = lifetimeSecs }, FixedTime);

        sut.IsEnabled.Should().BeFalse();
        sut.ConfigurationError.Should().Contain("LifetimeSecs must be greater than 0");
    }

    [Fact]
    public void GetQueryString_ReturnsExpiryAndSignature()
    {
        var sut = GetSut(new AdjunctContentSigningSettings { Secret = Secret }, FixedTime);

        var queryString = sut.GetQueryString(AssetId, AdjunctId);

        queryString.Should().MatchRegex("^expires=1767225605&signature=[0-9a-f]{64}$");
    }

    [Fact]
    public void GetSignedPath_ReturnsContentRoute_WithQueryString()
    {
        var sut = GetSut(Settings(), FixedTime);

        var path = sut.GetSignedPath(AssetId, AdjunctId);

        path.Should().MatchRegex("^adjuncts-content/1/2/my-asset/my-adjunct\\?expires=1767225605&signature=[0-9a-f]{64}$");
    }

    [Fact]
    public void GetSignedPath_ReturnsNull_IfNoSecretConfigured()
    {
        var sut = GetSut(new AdjunctContentSigningSettings(), FixedTime);

        sut.GetSignedPath(AssetId, AdjunctId).Should().BeNull();
    }

    [Fact]
    public void Validate_NotPresent_IfNoParams()
    {
        var sut = GetSut(Settings(), FixedTime);

        sut.Validate(new QueryCollection(), AssetId, AdjunctId).Should().Be(AdjunctContentSignature.NotPresent);
    }

    [Fact]
    public void Validate_Valid_ForSignedQueryString_WithinLifetime()
    {
        var queryString = GetSut(Settings(), FixedTime).GetQueryString(AssetId, AdjunctId);

        var result = GetSut(Settings(), FixedTime.AddSeconds(5)).Validate(Query(queryString), AssetId, AdjunctId);

        result.Should().Be(AdjunctContentSignature.Valid);
    }

    [Fact]
    public void Validate_Valid_WithinClockSkew_AfterExpiry()
    {
        var queryString = GetSut(Settings(), FixedTime).GetQueryString(AssetId, AdjunctId);

        var result = GetSut(Settings(), FixedTime.AddSeconds(6)).Validate(Query(queryString), AssetId, AdjunctId);

        result.Should().Be(AdjunctContentSignature.Valid);
    }

    [Fact]
    public void Validate_Invalid_IfExpired()
    {
        var queryString = GetSut(Settings(), FixedTime).GetQueryString(AssetId, AdjunctId);

        var result = GetSut(Settings(), FixedTime.AddSeconds(7)).Validate(Query(queryString), AssetId, AdjunctId);

        result.Should().Be(AdjunctContentSignature.Invalid);
    }

    [Fact]
    public void Validate_Valid_IfExpiryWithinLifetimeAndClockSkew()
    {
        // Signer's clock 1s ahead of validator's - expiry is lifetime + 1s away
        var queryString = GetSut(Settings(), FixedTime.AddSeconds(1)).GetQueryString(AssetId, AdjunctId);

        var result = GetSut(Settings(), FixedTime).Validate(Query(queryString), AssetId, AdjunctId);

        result.Should().Be(AdjunctContentSignature.Valid);
    }

    [Fact]
    public void Validate_Invalid_IfExpiryLaterThanLifetimeAllows()
    {
        // Validly signed, but with a lifetime longer than the validator allows
        var queryString = GetSut(new AdjunctContentSigningSettings { Secret = Secret, LifetimeSecs = 3600 }, FixedTime)
            .GetQueryString(AssetId, AdjunctId);

        var result = GetSut(Settings(), FixedTime).Validate(Query(queryString), AssetId, AdjunctId);

        result.Should().Be(AdjunctContentSignature.Invalid);
    }

    [Theory]
    [InlineData(1, 2, "my-asset", "other-adjunct")]
    [InlineData(1, 2, "other-asset", AdjunctId)]
    [InlineData(1, 3, "my-asset", AdjunctId)]
    [InlineData(4, 2, "my-asset", AdjunctId)]
    public void Validate_Invalid_ForDifferentAdjunct(int customer, int space, string asset, string adjunctId)
    {
        var queryString = GetSut(Settings(), FixedTime).GetQueryString(AssetId, AdjunctId);

        var result = GetSut(Settings(), FixedTime)
            .Validate(Query(queryString), new AssetId(customer, space, asset), adjunctId);

        result.Should().Be(AdjunctContentSignature.Invalid);
    }

    [Fact]
    public void Validate_Invalid_IfSignedWithDifferentSecret()
    {
        var queryString = GetSut(new AdjunctContentSigningSettings { Secret = "other-secret-0123456789abcdefghijk" }, FixedTime)
            .GetQueryString(AssetId, AdjunctId);

        var result = GetSut(Settings(), FixedTime).Validate(Query(queryString), AssetId, AdjunctId);

        result.Should().Be(AdjunctContentSignature.Invalid);
    }

    [Fact]
    public void Validate_Invalid_IfExpiryChanged()
    {
        var queryString = GetSut(Settings(), FixedTime).GetQueryString(AssetId, AdjunctId)!
            .Replace("expires=1767225605", "expires=1767229999");

        var result = GetSut(Settings(), FixedTime).Validate(Query(queryString), AssetId, AdjunctId);

        result.Should().Be(AdjunctContentSignature.Invalid);
    }

    [Theory]
    [InlineData("expires=1767225610")]
    [InlineData("signature=abc")]
    [InlineData("expires=notanumber&signature=abc")]
    [InlineData("expires=1767225610&signature=")]
    public void Validate_Invalid_IfParamsMissingOrMalformed(string queryString)
    {
        var result = GetSut(Settings(), FixedTime).Validate(Query(queryString), AssetId, AdjunctId);

        result.Should().Be(AdjunctContentSignature.Invalid);
    }

    [Fact]
    public void Validate_Invalid_IfSigned_ButNoSecretConfigured()
    {
        var queryString = GetSut(Settings(), FixedTime).GetQueryString(AssetId, AdjunctId);

        var result = GetSut(new AdjunctContentSigningSettings(), FixedTime)
            .Validate(Query(queryString), AssetId, AdjunctId);

        result.Should().Be(AdjunctContentSignature.Invalid);
    }

    private static AdjunctContentSigningSettings Settings()
        => new() { Secret = Secret }; // default LifetimeSecs (5) and ClockSkewSecs (1)

    private static QueryCollection Query(string? queryString)
        => new(QueryHelpers.ParseQuery(queryString));

    private static AdjunctContentSigner GetSut(AdjunctContentSigningSettings settings, DateTimeOffset now)
    {
        var timeProvider = A.Fake<TimeProvider>();
        A.CallTo(() => timeProvider.GetUtcNow()).Returns(now);
        return new AdjunctContentSigner(settings, timeProvider);
    }
}
