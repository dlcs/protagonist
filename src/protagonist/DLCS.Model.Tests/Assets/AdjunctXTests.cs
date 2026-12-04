using DLCS.Core.Types;
using DLCS.Model.Assets;

namespace DLCS.Model.Tests.Assets;

public class AdjunctXTests
{
    private const string Uploaded = "https://origin.s3.eu-west-1.amazonaws.com/1/1/test-asset/adjuncts/test-adjunct";

    [Theory]
    [InlineData(null, "https://example.org/origin", "https://example.org/origin")]
    [InlineData(Uploaded, null, Uploaded)]
    [InlineData(null, null, null)]
    public void GetIngestOrigin_PrefersUploadedContent(string? uploadedContent, string? origin, string? expected)
        => BuildAdjunct(origin!, uploadedContent: uploadedContent).GetIngestOrigin().Should().Be(expected);

    private static Adjunct BuildAdjunct(string origin, bool optimised = false, string? uploadedContent = null,
        string? externalId = null) => new()
    {
        Id = "test-adjunct",
        AssetId = new AssetId(1, 1, "test-asset"),
        MediaType = "image/jpeg",
        IIIFLink = IIIFLinkType.SeeAlso,
        Type = "Image",
        Origin = origin,
        Optimised = optimised,
        UploadedContent = uploadedContent,
        ExternalId = externalId == null ? null : new System.Uri(externalId),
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

    [Fact]
    public void UploadedContent_IsStoredByDlcs_ButNotHosted()
    {
        var adjunct = BuildAdjunct(null, uploadedContent: Uploaded);

        adjunct.IsHosted().Should().BeFalse("there is no 'origin' to ingest from");
        adjunct.IsStoredByDlcs().Should().BeTrue();
        adjunct.HasContent().Should().BeTrue();
        adjunct.HasOriginOrExternalId().Should().BeFalse();
        adjunct.HasUploadedContent().Should().BeTrue();
        adjunct.GetIngestOrigin().Should().Be(Uploaded);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void CountsTowardStoredSize_UploadedContent_OnlyUntilOptimised(bool optimised, bool expected)
    {
        BuildAdjunct(null, optimised, uploadedContent: Uploaded).CountsTowardStoredSize().Should().Be(expected);
    }

    [Theory]
    [InlineData("https://example.com/file.jpg", null, true, true)]
    [InlineData(null, "https://example.com/external.jpg", false, true)]
    [InlineData(null, null, false, false)]
    public void IsStoredByDlcs_And_HasContent(string? origin, string? externalId, bool stored, bool hasContent)
    {
        var adjunct = BuildAdjunct(origin, externalId: externalId);

        adjunct.IsStoredByDlcs().Should().Be(stored);
        adjunct.HasContent().Should().Be(hasContent);
    }
}
