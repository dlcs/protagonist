using System;
using System.Threading;
using API.Features.Adjuncts.Requests;
using API.Settings;
using API.Tests.Integration.Infrastructure;
using DLCS.Core.Settings;
using DLCS.Repository;
using DLCS.Web.Auth;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Test.Helpers.Data;
using Test.Helpers.Integration;

namespace API.Tests.Features.Adjuncts.Requests;

[Trait("Category", "Database")]
[Collection(CollectionDefinitions.DatabaseCollection.CollectionName)]
public class GetAdjunctContentHandlerTests
{
    private readonly DlcsContext dbContext;

    public GetAdjunctContentHandlerTests(DlcsDatabaseFixture dbFixture)
    {
        dbContext = dbFixture.DbContext;
        dbFixture.CleanUp();
    }

    [Fact]
    public async Task Handle_ReturnsError_WhenSigningNotConfigured()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await dbContext.Images.AddTestAsset(assetId).WithTestAdjunct(adjunctId, origin: "https://example.org/adjunct");
        await dbContext.SaveChangesAsync();

        var sut = GetSut(new AdjunctContentSigningSettings { Enabled = true });

        // Act
        var result = await sut.Handle(new GetAdjunctContent(assetId, adjunctId), CancellationToken.None);

        // Assert
        result.Error.Should().BeTrue("content can't be served without a signature Orchestrator will accept");
    }

    [Fact]
    public async Task Handle_ReturnsSignedContentUrl()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await dbContext.Images.AddTestAsset(assetId).WithTestAdjunct(adjunctId, origin: "https://example.org/adjunct");
        await dbContext.SaveChangesAsync();

        var sut = GetSut(new AdjunctContentSigningSettings { Enabled = true, Secret = new string('s', 32) });

        // Act
        var result = await sut.Handle(new GetAdjunctContent(assetId, adjunctId), CancellationToken.None);

        // Assert
        result.Entity!.Url.Should().MatchRegex(
            $"^https://dlcs.example/adjuncts-content/{assetId}/{adjunctId}\\?expires=\\d+&signature=[0-9a-f]{{64}}$");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("ssssssssssssssssssssssssssssssss")]
    public async Task Handle_ReturnsPublicId_WhenSigningNotEnabled(string? secret)
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId(assetPostfix: secret == null ? "_nosecret" : "_secret");
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await dbContext.Images.AddTestAsset(assetId).WithTestAdjunct(adjunctId, origin: "https://example.org/adjunct");
        await dbContext.SaveChangesAsync();

        var sut = GetSut(new AdjunctContentSigningSettings { Enabled = false, Secret = secret });

        // Act
        var result = await sut.Handle(new GetAdjunctContent(assetId, adjunctId), CancellationToken.None);

        // Assert
        result.Entity!.Url.Should().Be($"https://dlcs.example/adjuncts/{assetId}/{adjunctId}",
            "the publicId is used, which is subject to access control, regardless of whether a secret is configured");
    }

    [Fact]
    public async Task Handle_ReturnsNotFound_WhenSigningNotEnabled_AndAdjunctExternal()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, externalId: "https://example.org/external.txt");
        await dbContext.SaveChangesAsync();

        var sut = GetSut(new AdjunctContentSigningSettings { Enabled = false });

        // Act
        var result = await sut.Handle(new GetAdjunctContent(assetId, adjunctId), CancellationToken.None);

        // Assert
        result.EntityNotFound.Should().BeTrue();
    }

    private GetAdjunctContentHandler GetSut(AdjunctContentSigningSettings signingSettings)
        => new(dbContext, new AdjunctContentSigner(signingSettings),
            Options.Create(new ApiSettings
            {
                DLCS = new DlcsSettings { ResourceRoot = new Uri("https://dlcs.example") },
                AdjunctContentSigning = signingSettings,
            }),
            NullLogger<GetAdjunctContentHandler>.Instance);
}
