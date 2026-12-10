using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CleanupHandler.Adjunct;
using CleanupHandler.Infrastructure;
using DLCS.AWS.S3;
using DLCS.AWS.S3.Models;
using DLCS.AWS.Settings;
using DLCS.AWS.SQS;
using DLCS.Core.Types;
using DLCS.Model.Assets;
using DLCS.Model.Messaging;
using DLCS.Repository;
using FakeItEasy;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Test.Helpers.Data;
using Test.Helpers.Integration;

namespace DeleteHandlerTests.Adjuncts;

[Trait("Category", "Database")]
[Collection(DatabaseCollection.CollectionName)]
public class AdjunctUpdatedHandlerTests
{
    private readonly CleanupHandlerSettings handlerSettings;
    private readonly DlcsContext dbContext;
    private readonly IAdjunctBucketOperations adjunctBucketOperations;
    private readonly IBucketWriter bucketWriter;
    private readonly S3StorageKeyGenerator storageKeyGenerator;
    private readonly JsonSerializerOptions settings = new(JsonSerializerDefaults.Web)
    {
        ReferenceHandler = ReferenceHandler.IgnoreCycles
    };

    public AdjunctUpdatedHandlerTests(DlcsDatabaseFixture dbFixture)
    {
        dbContext = dbFixture.DbContext;
        handlerSettings = new CleanupHandlerSettings
        {
            AWS = new AWSSettings
            {
                S3 = new S3Settings
                {
                    StorageBucket = LocalStackFixture.StorageBucketName,
                    ThumbsBucket = LocalStackFixture.ThumbsBucketName,
                    OriginBucket = LocalStackFixture.OriginBucketName
                }
            },
            ImageFolderTemplate = "/nas/{customer}/{space}/{image-dir}/{image}.jp2"
        };
        
        bucketWriter = A.Fake<IBucketWriter>();
        storageKeyGenerator = new S3StorageKeyGenerator(Options.Create(handlerSettings.AWS));
        
        adjunctBucketOperations = new AdjunctBucketOperations(new NullLogger<AdjunctBucketOperations>(), storageKeyGenerator, bucketWriter);
    }
    
    private AdjunctUpdatedHandler GetSut()
        => new(Options.Create(handlerSettings), adjunctBucketOperations, dbContext,
            new NullLogger<AdjunctUpdatedHandler>());
    
    [Fact]
    public async Task Handle_ReturnsFalse_IfInvalidRequest()
    {
        // Arrange
        var queueMessage = new QueueMessage
        {
            Body = new JsonObject { ["id"] = "foo" }
        };

        // Act
        var sut = GetSut();
        var response = await sut.HandleMessage(queueMessage);
        
        // Assert
        response.Should().BeFalse();
        A.CallTo(() => bucketWriter.DeleteFromBucket(A<ObjectInBucket[]>._)).MustNotHaveHappened();
    }
    
    [Fact]
    public async Task Handle_ReturnsFalse_IfNoDeliverableBeforeUpdate_InMessage()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        
        var cleanupRequest = new DeliverableUpdatedNotification<Adjunct>
        {
            DeliverableAfterUpdate = new Adjunct
            {
                Id = "notMatching",
                MediaType = "a-mediaType",
                IIIFLink = IIIFLinkType.Annotations,
                Type = "a-type",
                AssetId = assetId,
                ExternalId = new Uri("https://some.external.id")
            }
        };
        
        var serialized = JsonSerializer.Serialize(cleanupRequest, settings);
        
        var queueMessage = new QueueMessage
        {
            Body = JsonNode.Parse(serialized)!.AsObject()
        };

        // Act
        var sut = GetSut();
        var response = await sut.HandleMessage(queueMessage);
        
        // Assert
        response.Should().BeFalse();
        A.CallTo(() => bucketWriter.DeleteFromBucket(A<ObjectInBucket[]>._)).MustNotHaveHappened();
    }
    
    [Fact]
    public async Task Handle_ReturnsTrue_IfAdjunctNotFoundInDatabase()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = "someAdjunct";
        await dbContext.Images.AddTestAsset(assetId);
        await dbContext.SaveChangesAsync();
        
        var adjunct = new Adjunct
        {
            Id = adjunctId,
            MediaType = "a-mediaType",
            IIIFLink = IIIFLinkType.Annotations,
            Type = "a-type",
            AssetId = assetId,
            Origin = "https://some.origin"
        };
        var cleanupRequest = new DeliverableUpdatedNotification<Adjunct>
        {
            DeliverableBeforeUpdate = adjunct,
            DeliverableAfterUpdate = adjunct
        };
        
        var serialized = JsonSerializer.Serialize(cleanupRequest, settings);
        
        var queueMessage = new QueueMessage
        {
            Body = JsonNode.Parse(serialized)!.AsObject()
        };

        // Act
        var sut = GetSut();
        var response = await sut.HandleMessage(queueMessage);
        
        // Assert
        response.Should().BeTrue();
        A.CallTo(() => bucketWriter.DeleteFromBucket(A<ObjectInBucket[]>._)).MustNotHaveHappened();
    }
    
    [Fact]
    public async Task Handle_ReturnsTrue_IfValidAdjunct()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = "someAdjunct";
        var asset = await dbContext.Images.AddTestAsset(assetId).WithTestAdjunct(adjunctId, externalId: "https://some.external.id");
        await dbContext.SaveChangesAsync();
        
        var afterAdjunct = asset.Entity.Adjuncts!.First();
        
        var cleanupRequest = new DeliverableUpdatedNotification<Adjunct>
        {
            DeliverableBeforeUpdate = new Adjunct
            {
                Id = adjunctId,
                MediaType = "a-mediaType",
                IIIFLink = IIIFLinkType.Annotations,
                Type = "a-type",
                AssetId = assetId,
                Origin = "https://some.origin"
            },
            DeliverableAfterUpdate = afterAdjunct
        };
        
        var serialized = JsonSerializer.Serialize(cleanupRequest, settings);
        
        var queueMessage = new QueueMessage
        {
            Body = JsonNode.Parse(serialized)!.AsObject()
        };

        // Act
        var sut = GetSut();
        var response = await sut.HandleMessage(queueMessage);
        
        // Assert
        response.Should().BeTrue();
        A.CallTo(() => bucketWriter.DeleteFromBucket(A<ObjectInBucket[]>._)).MustHaveHappened();
    }
    
    [Fact]
    public async Task Handle_ReturnsTrueNoCleanup_IfValidAdjunctExternalToHosted()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = "someAdjunct";
        var asset = await dbContext.Images.AddTestAsset(assetId).WithTestAdjunct(adjunctId, origin: "https://some.origin");
        await dbContext.SaveChangesAsync();
        
        var afterAdjunct = asset.Entity.Adjuncts!.First();
        
        var cleanupRequest = new DeliverableUpdatedNotification<Adjunct>
        {
            DeliverableBeforeUpdate = new Adjunct
            {
                Id = adjunctId,
                MediaType = "a-mediaType",
                IIIFLink = IIIFLinkType.Annotations,
                Type = "a-type",
                AssetId = assetId,
                ExternalId = new Uri("https://some.origin")
            },
            DeliverableAfterUpdate  = afterAdjunct
        };
        
        var serialized = JsonSerializer.Serialize(cleanupRequest, settings);
        
        var queueMessage = new QueueMessage
        {
            Body = JsonNode.Parse(serialized)!.AsObject()
        };

        // Act
        var sut = GetSut();
        var response = await sut.HandleMessage(queueMessage);
        
        // Assert
        response.Should().BeTrue();
        A.CallTo(() => bucketWriter.DeleteFromBucket(A<ObjectInBucket[]>._)).MustNotHaveHappened();
    }
    
    [Fact]
    public async Task Handle_ReturnsTrueNoCleanup_IfValidAdjunctExternalToExternal()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = "someAdjunct";
        var asset = await dbContext.Images.AddTestAsset(assetId).WithTestAdjunct(adjunctId, externalId: "https://some.external.id");
        await dbContext.SaveChangesAsync();
        
        var afterAdjunct = asset.Entity.Adjuncts!.First();
        
        var cleanupRequest = new DeliverableUpdatedNotification<Adjunct>
        {
            DeliverableBeforeUpdate = new Adjunct
            {
                Id = adjunctId,
                MediaType = "a-mediaType",
                IIIFLink = IIIFLinkType.Annotations,
                Type = "a-type",
                AssetId = assetId,
                ExternalId = new Uri("https://some.external.id")
            },
            DeliverableAfterUpdate = afterAdjunct
        };
        
        var serialized = JsonSerializer.Serialize(cleanupRequest, settings);
        
        var queueMessage = new QueueMessage
        {
            Body = JsonNode.Parse(serialized)!.AsObject()
        };

        // Act
        var sut = GetSut();
        var response = await sut.HandleMessage(queueMessage);
        
        // Assert
        response.Should().BeTrue();
        A.CallTo(() => bucketWriter.DeleteFromBucket(A<ObjectInBucket[]>._)).MustNotHaveHappened();
    }
    
    [Fact]
    public async Task Handle_ReturnsTrueNoCleanup_IfValidAdjunctHostedToHosted()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = "someAdjunct";
        var asset = await dbContext.Images.AddTestAsset(assetId).WithTestAdjunct(adjunctId, origin: "https://some.hosted.id");
        await dbContext.SaveChangesAsync();
        
        var afterAdjunct = asset.Entity.Adjuncts!.First();
        
        var cleanupRequest = new DeliverableUpdatedNotification<Adjunct>
        {
            DeliverableBeforeUpdate = new Adjunct
            {
                Id = adjunctId,
                MediaType = "a-mediaType",
                IIIFLink = IIIFLinkType.Annotations,
                Type = "a-type",
                AssetId = assetId,
                Origin = "https://some.hosted.id"
            },
            DeliverableAfterUpdate = afterAdjunct
        };
        
        var serialized = JsonSerializer.Serialize(cleanupRequest, settings);
        
        var queueMessage = new QueueMessage
        {
            Body = JsonNode.Parse(serialized)!.AsObject()
        };

        // Act
        var sut = GetSut();
        var response = await sut.HandleMessage(queueMessage);
        
        // Assert
        response.Should().BeTrue();
        A.CallTo(() => bucketWriter.DeleteFromBucket(A<ObjectInBucket[]>._)).MustNotHaveHappened();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://some.external.id")]
    public async Task Handle_ReturnsTrueNoCleanup_IfValidAdjunctWithoutContentSourceBefore(string? afterExternalId)
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId(assetPostfix: afterExternalId == null ? "_empty" : "_external");
        var adjunctId = "someAdjunct";
        var asset = await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, externalId: afterExternalId, withoutContentSource: afterExternalId == null);
        await dbContext.SaveChangesAsync();
        
        var afterAdjunct = asset.Entity.Adjuncts!.First();
        
        var cleanupRequest = new DeliverableUpdatedNotification<Adjunct>
        {
            DeliverableBeforeUpdate = new Adjunct
            {
                Id = adjunctId,
                MediaType = "a-mediaType",
                IIIFLink = IIIFLinkType.Annotations,
                Type = "a-type",
                AssetId = assetId,
            },
            DeliverableAfterUpdate = afterAdjunct
        };
        
        var serialized = JsonSerializer.Serialize(cleanupRequest, settings);
        
        var queueMessage = new QueueMessage
        {
            Body = JsonNode.Parse(serialized)!.AsObject()
        };

        // Act
        var sut = GetSut();
        var response = await sut.HandleMessage(queueMessage);
        
        // Assert
        response.Should().BeTrue();
        A.CallTo(() => bucketWriter.DeleteFromBucket(A<ObjectInBucket[]>._)).MustNotHaveHappened();
    }

    [Theory]
    [InlineData("external")]
    [InlineData("origin")]
    public async Task Handle_DeletesUploadedContent_IfReplacedByOriginOrExternalId(string after)
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId(assetPostfix: $"_uploaded_to_{after}");
        var adjunctId = "someAdjunct";
        var asset = await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId,
                externalId: after == "external" ? "https://some.external.id" : null,
                origin: after == "origin" ? "https://some.origin" : null);
        await dbContext.SaveChangesAsync();

        var cleanupRequest = new DeliverableUpdatedNotification<Adjunct>
        {
            DeliverableBeforeUpdate = new Adjunct
            {
                Id = adjunctId,
                MediaType = "a-mediaType",
                IIIFLink = IIIFLinkType.SeeAlso,
                Type = "a-type",
                AssetId = assetId,
                UploadedContent = UploadedAt(assetId, adjunctId),
                Optimised = true,
            },
            DeliverableAfterUpdate = asset.Entity.Adjuncts!.First()
        };

        var queueMessage = new QueueMessage
        {
            Body = JsonNode.Parse(JsonSerializer.Serialize(cleanupRequest, settings))!.AsObject()
        };

        // Act
        var response = await GetSut().HandleMessage(queueMessage);

        // Assert
        response.Should().BeTrue();
        A.CallTo(() => bucketWriter.DeleteFromBucket(A<ObjectInBucket[]>.That.Matches(o =>
                o.Length == 1 && o[0].Bucket == LocalStackFixture.OriginBucketName &&
                o[0].Key == $"{assetId}/adjuncts/{adjunctId}")))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Handle_DoesNotDeleteUploadedContent_IfStillUploaded()
    {
        // Arrange - e.g. content uploaded again, or other fields updated
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = "someAdjunct";
        var asset = await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, uploadedContent: UploadedAt(assetId, adjunctId));
        await dbContext.SaveChangesAsync();

        var cleanupRequest = new DeliverableUpdatedNotification<Adjunct>
        {
            DeliverableBeforeUpdate = new Adjunct
            {
                Id = adjunctId,
                MediaType = "a-mediaType",
                IIIFLink = IIIFLinkType.SeeAlso,
                Type = "a-type",
                AssetId = assetId,
                UploadedContent = UploadedAt(assetId, adjunctId),
                Optimised = true,
            },
            DeliverableAfterUpdate = asset.Entity.Adjuncts!.First()
        };

        var queueMessage = new QueueMessage
        {
            Body = JsonNode.Parse(JsonSerializer.Serialize(cleanupRequest, settings))!.AsObject()
        };

        // Act
        var response = await GetSut().HandleMessage(queueMessage);

        // Assert
        response.Should().BeTrue();
        A.CallTo(() => bucketWriter.DeleteFromBucket(A<ObjectInBucket[]>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task Handle_DeletesStoredCopyOnly_IfOriginReplacedByUploadedContent()
    {
        // Arrange - uploaded content is served from the origin bucket, so the stored copy of the old origin isn't used
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = "someAdjunct";
        var asset = await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, uploadedContent: UploadedAt(assetId, adjunctId));
        await dbContext.SaveChangesAsync();

        var cleanupRequest = new DeliverableUpdatedNotification<Adjunct>
        {
            DeliverableBeforeUpdate = new Adjunct
            {
                Id = adjunctId,
                MediaType = "a-mediaType",
                IIIFLink = IIIFLinkType.SeeAlso,
                Type = "a-type",
                AssetId = assetId,
                Origin = "https://some.origin",
            },
            DeliverableAfterUpdate = asset.Entity.Adjuncts!.First()
        };

        var queueMessage = new QueueMessage
        {
            Body = JsonNode.Parse(JsonSerializer.Serialize(cleanupRequest, settings))!.AsObject()
        };

        // Act
        var response = await GetSut().HandleMessage(queueMessage);

        // Assert
        response.Should().BeTrue();
        A.CallTo(() => bucketWriter.DeleteFromBucket(A<ObjectInBucket[]>.That.Matches(o =>
                o.Length == 1 && o[0].Bucket == LocalStackFixture.StorageBucketName &&
                o[0].Key == $"{assetId}/adjuncts/{adjunctId}")))
            .MustHaveHappenedOnceExactly();
        A.CallTo(() => bucketWriter.DeleteFromBucket(A<ObjectInBucket[]>.That.Matches(o =>
                o.Any(i => i.Bucket == LocalStackFixture.OriginBucketName))))
            .MustNotHaveHappened();
    }

    private static string UploadedAt(AssetId assetId, string adjunctId)
        => $"https://{LocalStackFixture.OriginBucketName}.s3.eu-west-1.amazonaws.com/{assetId}/adjuncts/{adjunctId}";
}
