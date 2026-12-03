using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using Amazon.S3;
using Amazon.S3.Model;
using API.Client;
using API.Infrastructure;
using API.Infrastructure.Messaging.General;
using API.Tests.Integration.Infrastructure;
using DLCS.Core.Types;
using DLCS.Model.Messaging;
using DLCS.Repository;
using DLCS.Web.Response;
using FakeItEasy;
using Hydra.Model;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Test.Helpers.Data;
using Test.Helpers.Integration;
using Test.Helpers.Integration.Infrastructure;
using Adjunct = DLCS.HydraModel.Adjunct;

namespace API.Tests.Integration;

/// <summary>
/// Tests for supplying binary content to adjuncts via '/content' and how that content is treated by other operations
/// </summary>
[Trait("Category", "Integration")]
[Collection(StorageCollection.CollectionName)]
public class AdjunctContentTests : IClassFixture<ProtagonistAppFactory<Startup>>
{
    private readonly HttpClient httpClient;
    private readonly DlcsContext dbContext;
    private readonly IAmazonS3 amazonS3;
    private static readonly IDeliverableNotificationSender DeliverableNotificationSender = A.Fake<IDeliverableNotificationSender>();
    private static readonly IIngestNotificationSender IngestNotificationSender = A.Fake<IIngestNotificationSender>();

    public AdjunctContentTests(StorageFixture storageFixture, ProtagonistAppFactory<Startup> factory)
    {
        httpClient = factory.ConfigureBasicAuthedIntegrationTestHttpClient
        (
            storageFixture.DbFixture, "API-Test",
            f => f.WithLocalStack(storageFixture.LocalStackFixture
            ).WithTestServices(services =>
            {
                services.AddAuthentication("API-Test")
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(
                        "API-Test", o => { o.TimeProvider = TimeProvider.System; });
                services.AddSingleton(_ => DeliverableNotificationSender);
                services.AddScoped(_ => IngestNotificationSender);
            }));
        dbContext = storageFixture.DbFixture.DbContext;
        amazonS3 = storageFixture.LocalStackFixture.AWSS3ClientFactory();
        storageFixture.DbFixture.CleanUp();
    }

    [Fact]
    public async Task PostContent_Returns201_AndStoresContent_WhenAdjunctHasNoContent()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, mediaType: "text/plain", withoutContentSource: true, size: 0);
        await dbContext.SaveChangesAsync();
        var content = Encoding.UTF8.GetBytes("adjunct content");

        // Act
        var response = await PostContent(assetId, adjunctId, content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var adjunct = await response.ReadAsHydraResponseAsync<Adjunct>();
        adjunct.Size.Should().Be(content.Length);
        adjunct.Origin.Should().BeNull();
        adjunct.ExternalId.Should().BeNull();
        adjunct.Finished.Should().NotBeNull();
        adjunct.PublicId.Should().EndWith($"adjuncts/{assetId}/{adjunctId}", "uploaded content is served by DLCS");
        adjunct.Content.Should().EndWith($"{assetId.ToApiResourcePath()}/adjuncts/{adjunctId}/content");

        await ShouldBeStored(assetId, adjunctId, content, "text/plain");

        var dbAdjunct = await GetDbAdjunct(assetId, adjunctId);
        dbAdjunct.HasUploadedContent.Should().BeTrue();
        dbAdjunct.Size.Should().Be(content.Length);

        await ShouldHaveStorage(assetId, 1, content.Length);

        A.CallTo(() => DeliverableNotificationSender.SendDeliverableModifiedMessage(
            A<NotificationRecord<DLCS.Model.Assets.Adjunct>>.That.Matches(r =>
                r.ChangeType == ChangeType.Update && r.After!.Id == adjunctId && r.After.HasUploadedContent),
            A<CancellationToken>._)).MustHaveHappened();
        A.CallTo(() => IngestNotificationSender.SendIngestAdjunctRequest(
            A<IReadOnlyList<DLCS.Model.Assets.Adjunct>>.That.Matches(a => a.Any(adj => adj.Id == adjunctId)),
            A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task PostContent_Returns200_AndClearsExternalId_WhenAdjunctExternal()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, externalId: "https://example.org/external", size: 999);
        await dbContext.SaveChangesAsync();
        var content = Encoding.UTF8.GetBytes("external now uploaded");

        // Act
        var response = await PostContent(assetId, adjunctId, content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var adjunct = await response.ReadAsHydraResponseAsync<Adjunct>();
        adjunct.ExternalId.Should().BeNull();
        adjunct.PublicId.Should().EndWith($"adjuncts/{assetId}/{adjunctId}");
        adjunct.Content.Should().NotBeNull("adjunct content is now hosted by the platform");
        adjunct.Size.Should().Be(content.Length);

        await ShouldBeStored(assetId, adjunctId, content, "image/jpeg");
        await ShouldHaveStorage(assetId, 1, content.Length, "external adjunct was not previously counted");
    }

    [Fact]
    public async Task PostContent_Returns200_AndClearsOrigin_WhenAdjunctHosted()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId, numberOfAdjuncts: 1, sizeOfAdjuncts: 1000);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, origin: "https://example.org/origin.jpg", size: 1000);
        await dbContext.SaveChangesAsync();
        var content = Encoding.UTF8.GetBytes("replaces ingested");

        // Act
        var response = await PostContent(assetId, adjunctId, content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var adjunct = await response.ReadAsHydraResponseAsync<Adjunct>();
        adjunct.Origin.Should().BeNull();

        var dbAdjunct = await GetDbAdjunct(assetId, adjunctId);
        dbAdjunct.Origin.Should().BeNull();
        dbAdjunct.HasUploadedContent.Should().BeTrue();

        await ShouldBeStored(assetId, adjunctId, content, "image/jpeg");
        await ShouldHaveStorage(assetId, 1, content.Length,
            "hosted adjunct was already counted, size is replaced by uploaded content");
    }

    [Fact]
    public async Task PostContent_Returns200_AndCountsSize_WhenAdjunctOptimised()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId, numberOfAdjuncts: 1, sizeOfAdjuncts: 0);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, origin: "s3://eu-west-1/customer-bucket/key.jpg", size: 3000, optimised: true);
        await dbContext.SaveChangesAsync();
        var content = Encoding.UTF8.GetBytes("now stored by dlcs");

        // Act
        var response = await PostContent(assetId, adjunctId, content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var dbAdjunct = await GetDbAdjunct(assetId, adjunctId);
        dbAdjunct.Optimised.Should().BeFalse("content is now stored by DLCS, not at an optimised origin");

        await ShouldHaveStorage(assetId, 1, content.Length, "optimised size was never counted, uploaded size is");
    }

    [Fact]
    public async Task PostContent_Returns200_AndReplacesContent_WhenAdjunctHasUploadedContent()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId, numberOfAdjuncts: 1, sizeOfAdjuncts: 1000);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, hasUploadedContent: true, size: 1000);
        await dbContext.SaveChangesAsync();
        var content = Encoding.UTF8.GetBytes("replacement content");

        // Act
        var response = await PostContent(assetId, adjunctId, content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await ShouldBeStored(assetId, adjunctId, content, "image/jpeg");
        await ShouldHaveStorage(assetId, 1, content.Length);
    }

    [Fact]
    public async Task PostContent_Returns409_WhenAdjunctIngesting()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId, numberOfAdjuncts: 1);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, origin: "https://example.org/origin.jpg");
        await dbContext.SaveChangesAsync();
        await dbContext.Adjuncts.Where(a => a.AssetId == assetId && a.Id == adjunctId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Ingesting, true));

        // Act
        var response = await PostContent(assetId, adjunctId, Encoding.UTF8.GetBytes("mid-ingest"));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var error = await response.ReadAsJsonAsync<Error>(ensureSuccess: false);
        error.Detail.Should().Contain("currently being ingested");

        var dbAdjunct = await GetDbAdjunct(assetId, adjunctId);
        dbAdjunct.Origin.Should().Be("https://example.org/origin.jpg", "adjunct was not updated");
        dbAdjunct.HasUploadedContent.Should().BeFalse();

        var stored = await amazonS3.ListObjectsV2Async(new ListObjectsV2Request
        {
            BucketName = LocalStackFixture.StorageBucketName,
            Prefix = $"{assetId}/adjuncts/{adjunctId}"
        });
        (stored.S3Objects ?? []).Should().BeEmpty("content is rejected before being stored");

        await ShouldHaveStorage(assetId, 1, 0, "storage unchanged");
    }

    [Fact]
    public async Task PostContent_Returns507_WhenStoragePolicyExceeded()
    {
        // Arrange - 'small' policy allows 100 bytes, which is already exceeded
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId, storagePolicy: "small", sizeOfStored: 101);
        await dbContext.Images.AddTestAsset(assetId).WithTestAdjunct(adjunctId, withoutContentSource: true);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await PostContent(assetId, adjunctId, Encoding.UTF8.GetBytes("over the limit"));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.InsufficientStorage);
        var error = await response.ReadAsJsonAsync<Error>(ensureSuccess: false);
        error.Detail.Should().Contain("storage policy size limit has been exceeded");

        var dbAdjunct = await GetDbAdjunct(assetId, adjunctId);
        dbAdjunct.HasUploadedContent.Should().BeFalse();
        await ShouldHaveStorage(assetId, 0, 0);
    }

    [Fact]
    public async Task PostContent_ReturnsSuccess_WhenNotificationFails()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, mediaType: "text/plain", withoutContentSource: true, size: 0);
        await dbContext.SaveChangesAsync();
        var content = Encoding.UTF8.GetBytes("notification fails");

        A.CallTo(() => DeliverableNotificationSender.SendDeliverableModifiedMessage(
                A<NotificationRecord<DLCS.Model.Assets.Adjunct>>.That.Matches(r => r.After!.Id == adjunctId),
                A<CancellationToken>._))
            .Throws(new InvalidOperationException("notification failed"));

        // Act
        var response = await PostContent(assetId, adjunctId, content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created, "content is stored even if notification fails");
        await ShouldBeStored(assetId, adjunctId, content, "text/plain");
        var dbAdjunct = await GetDbAdjunct(assetId, adjunctId);
        dbAdjunct.HasUploadedContent.Should().BeTrue();
        await ShouldHaveStorage(assetId, 1, content.Length);
    }

    public static TheoryData<string, byte[]> InvalidAnnotationsContent => new()
    {
        { "jpeg", [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46] },
        { "utf16", Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("{\"id\": \"a\"}")).ToArray() },
        { "malformed", Encoding.UTF8.GetBytes("{\"id\": ") },
        { "whitespace", Encoding.UTF8.GetBytes("   ") },
        // Orchestrator's annotation id rewriting can't parse a UTF-8 BOM
        { "utf8bom", Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("{\"id\": \"a\"}")).ToArray() },
    };

    [Theory]
    [MemberData(nameof(InvalidAnnotationsContent))]
    public async Task PostContent_Returns400_WhenAnnotationsContentNotJson(string type, byte[] content)
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId(assetPostfix: type);
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, type: "AnnotationPage", mediaType: "application/json",
                iiifLinkType: DLCS.Model.Assets.IIIFLinkType.Annotations, withoutContentSource: true, size: 0);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await PostContent(assetId, adjunctId, content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = await response.ReadAsJsonAsync<Error>(ensureSuccess: false);
        error.Detail.Should().Contain("must be valid UTF-8 JSON, without a byte-order mark, as its 'iiifLink' is 'annotations'");

        var dbAdjunct = await GetDbAdjunct(assetId, adjunctId);
        dbAdjunct.HasUploadedContent.Should().BeFalse();
        var stored = await amazonS3.ListObjectsV2Async(new ListObjectsV2Request
        {
            BucketName = LocalStackFixture.StorageBucketName,
            Prefix = $"{assetId}/adjuncts/{adjunctId}"
        });
        (stored.S3Objects ?? []).Should().BeEmpty("content is rejected before being stored");
        await ShouldHaveStorage(assetId, 0, 0);
    }

    [Fact]
    public async Task PostContent_Returns201_WhenAnnotationsContentIsJson()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, type: "AnnotationPage", mediaType: "application/json",
                iiifLinkType: DLCS.Model.Assets.IIIFLinkType.Annotations, withoutContentSource: true, size: 0);
        await dbContext.SaveChangesAsync();
        var content = Encoding.UTF8.GetBytes("{\"id\": \"https://example.org/anno\", \"type\": \"AnnotationPage\"}");

        // Act
        var response = await PostContent(assetId, adjunctId, content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        await ShouldBeStored(assetId, adjunctId, content, "application/json");
    }

    [Fact]
    public async Task PostContent_Returns404_WhenAdjunctNotFound()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        await AddCustomerStorage(assetId);
        await dbContext.Images.AddTestAsset(assetId);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await PostContent(assetId, "not-found", Encoding.UTF8.GetBytes("content"));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task PostContent_Returns400_WhenNoContent()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await dbContext.Images.AddTestAsset(assetId).WithTestAdjunct(adjunctId, withoutContentSource: true);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await PostContent(assetId, adjunctId, []);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var dbAdjunct = await GetDbAdjunct(assetId, adjunctId);
        dbAdjunct.HasUploadedContent.Should().BeFalse();
    }

    [Fact]
    public async Task PostContent_Returns413_WhenContentTooLarge()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await dbContext.Images.AddTestAsset(assetId).WithTestAdjunct(adjunctId, withoutContentSource: true);
        await dbContext.SaveChangesAsync();

        // Default limit is 5MB
        var content = new byte[5 * 1024 * 1024 + 1];

        // Act
        var response = await PostContent(assetId, adjunctId, content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        var dbAdjunct = await GetDbAdjunct(assetId, adjunctId);
        dbAdjunct.HasUploadedContent.Should().BeFalse();
    }

    [Fact]
    public async Task PostContent_Returns413_WhenChunkedContentTooLarge()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await dbContext.Images.AddTestAsset(assetId).WithTestAdjunct(adjunctId, withoutContentSource: true);
        await dbContext.SaveChangesAsync();

        // StreamContent with non-seekable stream has no Content-Length, so limit is enforced when reading
        var streamContent = new StreamContent(new NonSeekableStream(new byte[5 * 1024 * 1024 + 1]));
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .PostAsync($"{assetId.ToApiResourcePath()}/adjuncts/{adjunctId}/content", streamContent);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task PutAdjunct_RetainsUploadedContent_WhenNoOriginOrExternalId()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        var finished = DateTime.UtcNow.AddDays(-1);
        await AddCustomerStorage(assetId, numberOfAdjuncts: 1, sizeOfAdjuncts: 1000);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, hasUploadedContent: true, size: 1000);
        await dbContext.SaveChangesAsync();
        await dbContext.Adjuncts.Where(a => a.AssetId == assetId && a.Id == adjunctId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Finished, finished));

        const string json = """
                            {
                              "@type": "Image",
                              "iiifLink": "rendering",
                              "mediaType": "image/jpeg",
                              "motivation": "updated"
                            }
                            """;

        // Act
        var response = await PutAdjunct(assetId, adjunctId, json);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var adjunct = await response.ReadAsHydraResponseAsync<Adjunct>();
        adjunct.Motivation.Should().Be("updated");
        adjunct.IIIFLink.Should().Be("rendering");
        adjunct.Size.Should().Be(1000, "uploaded content retained");
        adjunct.PublicId.Should().NotBeNull("uploaded content retained");

        var dbAdjunct = await GetDbAdjunct(assetId, adjunctId);
        dbAdjunct.HasUploadedContent.Should().BeTrue();
        dbAdjunct.Finished.Should().BeCloseTo(finished, TimeSpan.FromSeconds(1));

        await ShouldHaveStorage(assetId, 1, 1000, "metadata-only update doesn't change storage");
    }

    [Fact]
    public async Task PutAdjunct_DecrementsStorage_WhenUploadedContentReplacedByExternalId()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId, numberOfAdjuncts: 1, sizeOfAdjuncts: 1000);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, hasUploadedContent: true, size: 1000);
        await dbContext.SaveChangesAsync();

        const string json = """
                            {
                              "@type": "Image",
                              "iiifLink": "seeAlso",
                              "mediaType": "image/jpeg",
                              "externalId": "https://example.org/external"
                            }
                            """;

        // Act
        var response = await PutAdjunct(assetId, adjunctId, json);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var dbAdjunct = await GetDbAdjunct(assetId, adjunctId);
        dbAdjunct.HasUploadedContent.Should().BeFalse();
        dbAdjunct.ExternalId.Should().Be(new Uri("https://example.org/external"));

        await ShouldHaveStorage(assetId, 0, 0, "uploaded content no longer stored");

        A.CallTo(() => DeliverableNotificationSender.SendDeliverableModifiedMessage(
            A<IReadOnlyCollection<NotificationRecord<DLCS.Model.Assets.Adjunct>>>.That.Matches(r =>
                r.Single().ChangeType == ChangeType.Update && r.Single().Before!.HasUploadedContent &&
                !r.Single().After!.HasUploadedContent),
            A<CancellationToken>._)).MustHaveHappened();
    }

    [Fact]
    public async Task PutAdjunct_RetainsStorage_WhenUploadedContentReplacedByOrigin()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId, numberOfAdjuncts: 1, sizeOfAdjuncts: 1000);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, hasUploadedContent: true, size: 1000);
        await dbContext.SaveChangesAsync();

        A.CallTo(() => IngestNotificationSender.SendIngestAdjunctRequest(
                A<IReadOnlyList<DLCS.Model.Assets.Adjunct>>.That.Matches(a => a.Single().AssetId == assetId),
                A<CancellationToken>._))
            .ReturnsLazily(_ => Task.FromResult(1));

        const string json = """
                            {
                              "@type": "Image",
                              "iiifLink": "seeAlso",
                              "mediaType": "image/jpeg",
                              "origin": "https://example.org/origin.jpg"
                            }
                            """;

        // Act
        var response = await PutAdjunct(assetId, adjunctId, json);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var dbAdjunct = await GetDbAdjunct(assetId, adjunctId);
        dbAdjunct.HasUploadedContent.Should().BeFalse();
        dbAdjunct.Origin.Should().Be("https://example.org/origin.jpg");
        dbAdjunct.Size.Should().Be(1000, "size retained so Engine can calculate stored size delta");

        await ShouldHaveStorage(assetId, 1, 1000, "still stored by DLCS, Engine will adjust size on ingest");
    }

    [Fact]
    public async Task DeleteAdjunct_ReducesStorage_WhenUploadedContent()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId, numberOfAdjuncts: 1, sizeOfAdjuncts: 1000);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, hasUploadedContent: true, size: 1000);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .DeleteAsync($"{assetId.ToApiResourcePath()}/adjuncts/{adjunctId}");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        await ShouldHaveStorage(assetId, 0, 0);
    }

    [Fact]
    public async Task PostAdjunct_Returns400_WhenIdIsContent()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        await dbContext.Images.AddTestAsset(assetId);
        await dbContext.SaveChangesAsync();

        const string json = """
                            {
                              "id": "content",
                              "@type": "Image",
                              "iiifLink": "seeAlso",
                              "mediaType": "image/jpeg"
                            }
                            """;

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .PostAsync($"{assetId.ToApiResourcePath()}/adjuncts",
                new StringContent(json, Encoding.UTF8, "application/json"));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = await response.ReadAsJsonAsync<Error>(ensureSuccess: false);
        error.Detail.Should().Contain("Adjunct id 'content' is reserved");
    }

    private Task<HttpResponseMessage> PostContent(AssetId assetId, string adjunctId, byte[] content)
    {
        var byteContent = new ByteArrayContent(content);
        byteContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return httpClient.AsCustomer(assetId.Customer)
            .PostAsync($"{assetId.ToApiResourcePath()}/adjuncts/{adjunctId}/content", byteContent);
    }

    private Task<HttpResponseMessage> PutAdjunct(AssetId assetId, string adjunctId, string json)
        => httpClient.AsCustomer(assetId.Customer)
            .PutAsync($"{assetId.ToApiResourcePath()}/adjuncts/{adjunctId}",
                new StringContent(json, Encoding.UTF8, "application/json"));

    private Task<DLCS.Model.Assets.Adjunct> GetDbAdjunct(AssetId assetId, string adjunctId)
        => dbContext.Adjuncts.AsNoTracking().SingleAsync(a => a.AssetId == assetId && a.Id == adjunctId);

    private async Task AddCustomerStorage(AssetId assetId, int numberOfAdjuncts = 0, long sizeOfAdjuncts = 0,
        string storagePolicy = "default", long sizeOfStored = 0)
    {
        await dbContext.CustomerStorages.AddTestCustomerStorage(customer: assetId.Customer,
            numberOfAdjuncts: numberOfAdjuncts, sizeOfAdjuncts: sizeOfAdjuncts, storagePolicy: storagePolicy,
            sizeOfStored: sizeOfStored);
        await dbContext.CustomerStorages.AddTestCustomerStorage(customer: assetId.Customer, space: assetId.Space,
            numberOfAdjuncts: numberOfAdjuncts, sizeOfAdjuncts: sizeOfAdjuncts);
    }

    private async Task ShouldHaveStorage(AssetId assetId, long count, long size, string because = "")
    {
        var storageRows = await dbContext.CustomerStorages.AsNoTracking()
            .Where(cs => cs.Customer == assetId.Customer && (cs.Space == null || cs.Space == assetId.Space))
            .ToListAsync();
        storageRows.Should().HaveCount(2);
        foreach (var row in storageRows)
        {
            row.NumberOfStoredAdjuncts.Should().Be(count, because);
            row.TotalSizeOfStoredAdjuncts.Should().Be(size, because);
        }
    }

    private async Task ShouldBeStored(AssetId assetId, string adjunctId, byte[] expected, string contentType)
    {
        using var item = await amazonS3.GetObjectAsync(LocalStackFixture.StorageBucketName,
            $"{assetId}/adjuncts/{adjunctId}");
        item.Headers.ContentType.Should().Be(contentType, "adjunct mediaType is used as content-type");
        using var memoryStream = new MemoryStream();
        await item.ResponseStream.CopyToAsync(memoryStream);
        memoryStream.ToArray().Should().BeEquivalentTo(expected);
    }

    /// <summary>
    /// Stream wrapper that hides length so that HttpClient sends with chunked transfer-encoding
    /// </summary>
    private class NonSeekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
    }
}
