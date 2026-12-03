using System;
using DLCS.Core.Types;
using DLCS.Model.Assets;

namespace DLCS.Model.Tests.Assets;

public class AdjunctXTests
{
    private static Adjunct BuildAdjunct(string origin, bool optimised = false, bool hasUploadedContent = false,
        string? externalId = null) => new()
    {
        Id = "test-adjunct",
        AssetId = new AssetId(1, 1, "test-asset"),
        MediaType = "image/jpeg",
        IIIFLink = IIIFLinkType.SeeAlso,
        Type = "Image",
        Origin = origin,
        Optimised = optimised,
        HasUploadedContent = hasUploadedContent,
        ExternalId = externalId == null ? null : new Uri(externalId),
    };

    [Fact]
    public void IsHosted_ReturnsTrue_WhenOriginSet()
    {
        BuildAdjunct("https://example.com/file.jpg").IsHosted().Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void IsHosted_ReturnsFalse_WhenOriginNullOrEmpty(string origin)
    {
        BuildAdjunct(origin).IsHosted().Should().BeFalse();
    }
    
    [Fact]
    public void CountsTowardStoredSize_ReturnsTrue_WhenOriginSet_AndNotOptimised()
    {
        BuildAdjunct("https://example.com/file.jpg").CountsTowardStoredSize().Should().BeTrue();
    }
    
    [Fact]
    public void CountsTowardStoredSize_ReturnsFalse_WhenOriginSet_AndOptimised()
    {
        BuildAdjunct("https://example.com/file.jpg", true).CountsTowardStoredSize().Should().BeFalse();
    }
    
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void CountsTowardStoredSize_ReturnsFalse_WhenOriginNullOrEmpty_AndOptimised(string origin)
    {
        // This isn't a possible real-world scenario
        BuildAdjunct(origin, true).CountsTowardStoredSize().Should().BeFalse();
    }

    [Theory]
    [InlineData("https://example.com/file.jpg", false, true)]
    [InlineData(null, true, true)]
    [InlineData(null, false, false)]
    public void IsStoredByDlcs_TrueWhenHostedOrUploaded(string? origin, bool hasUploadedContent, bool expected)
    {
        BuildAdjunct(origin, hasUploadedContent: hasUploadedContent).IsStoredByDlcs().Should().Be(expected);
    }

    [Fact]
    public void IsHosted_ReturnsFalse_WhenUploadedContent()
    {
        BuildAdjunct(null, hasUploadedContent: true).IsHosted().Should().BeFalse("uploaded content isn't ingested");
    }

    [Fact]
    public void CountsTowardStoredSize_ReturnsTrue_WhenUploadedContent()
    {
        BuildAdjunct(null, hasUploadedContent: true).CountsTowardStoredSize().Should().BeTrue();
    }

    [Theory]
    [InlineData("https://example.com/file.jpg", null, false, true)]
    [InlineData(null, "https://example.com/external", false, true)]
    [InlineData(null, null, true, true)]
    [InlineData(null, null, false, false)]
    public void HasContent_Correct(string? origin, string? externalId, bool hasUploadedContent, bool expected)
    {
        BuildAdjunct(origin, hasUploadedContent: hasUploadedContent, externalId: externalId).HasContent()
            .Should().Be(expected);
    }
}
