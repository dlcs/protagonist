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
    public async Task PostContent_Returns201_UploadsAndQueuesIngest_WhenAdjunctHasNoContent()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, mediaType: "text/plain", withoutContentSource: true, size: 0);
        await dbContext.SaveChangesAsync();
        SetupSuccessfulIngestQueueing(assetId);
        var content = Encoding.UTF8.GetBytes("adjunct content");

        // Act
        var response = await PostContent(assetId, adjunctId, content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var adjunct = await response.ReadAsHydraResponseAsync<Adjunct>();
        adjunct.Origin.Should().BeNull("uploaded content has no 'origin'");
        adjunct.ExternalId.Should().BeNull();
        adjunct.Ingesting.Should().BeTrue();
        adjunct.PublicId.Should().EndWith($"adjuncts/{assetId}/{adjunctId}");
        adjunct.Content.Should().EndWith($"{assetId.ToApiResourcePath()}/adjuncts/{adjunctId}/content");
        adjunct.UploadedContent.Should().BeTrue("GET shows content was uploaded");

        await ShouldBeUploaded(assetId, adjunctId, content, "text/plain");

        var dbAdjunct = await GetDbAdjunct(assetId, adjunctId);
        dbAdjunct.Origin.Should().BeNull();
        dbAdjunct.UploadedContent.Should().EndWith(UploadKey(assetId, adjunctId));
        dbAdjunct.Ingesting.Should().BeTrue();
        dbAdjunct.Size.Should().BeNull("Engine records the size on ingest");

        await ShouldHaveStorage(assetId, 1, 0, "counted as for any adjunct stored by DLCS");

        A.CallTo(() => IngestNotificationSender.SendIngestAdjunctRequest(
            A<IReadOnlyList<DLCS.Model.Assets.Adjunct>>.That.Matches(a =>
                a.Count == 1 && a[0].AssetId == assetId && a[0].Id == adjunctId),
            A<CancellationToken>._)).MustHaveHappened();
        A.CallTo(() => DeliverableNotificationSender.SendDeliverableModifiedMessage(
            A<IReadOnlyCollection<NotificationRecord<DLCS.Model.Assets.Adjunct>>>.That.Matches(r =>
                r.Count == 1 && r.First().ChangeType == ChangeType.Update && r.First().After!.AssetId == assetId &&
                r.First().After!.Id == adjunctId),
            A<CancellationToken>._)).MustHaveHappened();
    }

    [Fact]
    public async Task PostContent_Returns200_AndClearsExternalId_WhenAdjunctExternal()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, externalId: "https://example.org/external.txt");
        await dbContext.SaveChangesAsync();
        SetupSuccessfulIngestQueueing(assetId);
        var content = Encoding.UTF8.GetBytes("adjunct content");

        // Act
        var response = await PostContent(assetId, adjunctId, content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var adjunct = await response.ReadAsHydraResponseAsync<Adjunct>();
        adjunct.ExternalId.Should().BeNull();
        adjunct.Origin.Should().BeNull();
        adjunct.Ingesting.Should().BeTrue();
        adjunct.Content.Should().NotBeNull("no longer external");

        await ShouldBeUploaded(assetId, adjunctId, content, "image/jpeg");
        (await GetDbAdjunct(assetId, adjunctId)).UploadedContent.Should().EndWith(UploadKey(assetId, adjunctId));
        await ShouldHaveStorage(assetId, 1, 0, "external adjunct now stored by DLCS");
    }

    [Fact]
    public async Task PostContent_Returns200_AndClearsOrigin_WhenAdjunctHosted()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId, numberOfAdjuncts: 1, sizeOfAdjuncts: 500);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, origin: "https://example.org/origin.jpg", size: 500);
        await dbContext.SaveChangesAsync();
        SetupSuccessfulIngestQueueing(assetId);
        var content = Encoding.UTF8.GetBytes("adjunct content");

        // Act
        var response = await PostContent(assetId, adjunctId, content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var adjunct = await response.ReadAsHydraResponseAsync<Adjunct>();
        adjunct.Origin.Should().BeNull();
        adjunct.Ingesting.Should().BeTrue();

        var dbAdjunct = await GetDbAdjunct(assetId, adjunctId);
        dbAdjunct.UploadedContent.Should().EndWith(UploadKey(assetId, adjunctId));
        dbAdjunct.Size.Should().Be(500, "retained so Engine can calculate the stored size change");

        await ShouldBeUploaded(assetId, adjunctId, content, "image/jpeg");
        await ShouldHaveStorage(assetId, 1, 500, "Engine adjusts storage on ingest");
    }

    [Fact]
    public async Task PostContent_Returns200_AndReplacesContent_WhenContentPreviouslyUploaded()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, mediaType: "text/plain", withoutContentSource: true, size: 0);
        await dbContext.SaveChangesAsync();
        SetupSuccessfulIngestQueueing(assetId);

        (await PostContent(assetId, adjunctId, Encoding.UTF8.GetBytes("first"))).StatusCode.Should()
            .Be(HttpStatusCode.Created);
        await dbContext.Adjuncts.Where(a => a.AssetId == assetId && a.Id == adjunctId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Ingesting, false));
        var content = Encoding.UTF8.GetBytes("second");

        // Act
        var response = await PostContent(assetId, adjunctId, content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var adjunct = await response.ReadAsHydraResponseAsync<Adjunct>();
        adjunct.Origin.Should().BeNull();
        await ShouldBeUploaded(assetId, adjunctId, content, "text/plain");
        await ShouldHaveStorage(assetId, 1, 0, "counted once");
    }

    [Fact]
    public async Task PostContent_UploadsAndQueuesIngest_WhenAdjunctIngesting()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, mediaType: "text/plain", origin: "https://example.org/origin.txt");
        await dbContext.SaveChangesAsync();
        await dbContext.Adjuncts.Where(a => a.AssetId == assetId && a.Id == adjunctId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Ingesting, true));
        SetupSuccessfulIngestQueueing(assetId);
        var content = Encoding.UTF8.GetBytes("mid-ingest");

        // Act
        var response = await PostContent(assetId, adjunctId, content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK, "uploading mid-ingest is allowed, as for PUT");
        await ShouldBeUploaded(assetId, adjunctId, content, "text/plain");

        var dbAdjunct = await GetDbAdjunct(assetId, adjunctId);
        dbAdjunct.Origin.Should().BeNull();
        dbAdjunct.UploadedContent.Should().EndWith(UploadKey(assetId, adjunctId));
        dbAdjunct.Ingesting.Should().BeTrue();

        A.CallTo(() => IngestNotificationSender.SendIngestAdjunctRequest(
            A<IReadOnlyList<DLCS.Model.Assets.Adjunct>>.That.Matches(a =>
                a.Count == 1 && a[0].AssetId == assetId && a[0].Id == adjunctId),
            A<CancellationToken>._)).MustHaveHappened();
    }

    [Fact]
    public async Task PostContent_Returns500_WhenIngestNotQueued()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, withoutContentSource: true, size: 0);
        await dbContext.SaveChangesAsync();
        A.CallTo(() => IngestNotificationSender.SendIngestAdjunctRequest(
                A<IReadOnlyList<DLCS.Model.Assets.Adjunct>>.That.Matches(a => a[0].AssetId == assetId),
                A<CancellationToken>._))
            .ReturnsLazily(_ => Task.FromResult(0));

        // Act
        var response = await PostContent(assetId, adjunctId, Encoding.UTF8.GetBytes("content"));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        var error = await response.ReadAsJsonAsync<Error>(ensureSuccess: false);
        error.Detail.Should().Contain("failed submission for ingestion");

        var dbAdjunct = await GetDbAdjunct(assetId, adjunctId);
        dbAdjunct.Ingesting.Should().BeFalse("it will never be ingested, so shouldn't appear to be ingesting");
        dbAdjunct.Error.Should().Contain("failed submission for ingestion");
        dbAdjunct.UploadedContent.Should().EndWith(UploadKey(assetId, adjunctId));

        // Uploading again resubmits it
        SetupSuccessfulIngestQueueing(assetId);
        var retry = await PostContent(assetId, adjunctId, Encoding.UTF8.GetBytes("content"));
        retry.StatusCode.Should().Be(HttpStatusCode.OK);
        var retried = await GetDbAdjunct(assetId, adjunctId);
        retried.Ingesting.Should().BeTrue();
        retried.Error.Should().BeEmpty();
        await ShouldHaveStorage(assetId, 1, 0, "the failed attempt already counted the adjunct");
    }

    [Fact]
    public async Task PostContent_Returns507_WhenStoragePolicyWouldBeExceeded()
    {
        // Arrange - 'small' policy allows 100 bytes, and 90 are used
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId, storagePolicy: "small", sizeOfStored: 90);
        await dbContext.Images.AddTestAsset(assetId).WithTestAdjunct(adjunctId, withoutContentSource: true, size: 0);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await PostContent(assetId, adjunctId, new byte[20]);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.InsufficientStorage);
        var error = await response.ReadAsJsonAsync<Error>(ensureSuccess: false);
        error.Detail.Should().Contain("storage policy size limit would be exceeded");

        (await GetDbAdjunct(assetId, adjunctId)).UploadedContent.Should().BeNull();
        await ShouldNotBeUploaded(assetId, adjunctId);
        await ShouldHaveStorage(assetId, 0, 0);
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
    public async Task PostContent_DoesNotValidateAnnotationsContent(string type, byte[] content)
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId(assetPostfix: type);
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, type: "AnnotationPage", mediaType: "application/json",
                iiifLinkType: DLCS.Model.Assets.IIIFLinkType.Annotations, withoutContentSource: true, size: 0);
        await dbContext.SaveChangesAsync();
        SetupSuccessfulIngestQueueing(assetId);

        // Act
        var response = await PostContent(assetId, adjunctId, content);

        // Assert - Engine validates 'annotations' content on ingest
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        await ShouldBeUploaded(assetId, adjunctId, content, "application/json");
    }

    [Fact]
    public async Task PostContent_Returns201_WhenAnnotationsContentIsJson()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, type: "AnnotationPage", mediaType: "application/json",
                iiifLinkType: DLCS.Model.Assets.IIIFLinkType.Annotations, withoutContentSource: true, size: 0);
        await dbContext.SaveChangesAsync();
        SetupSuccessfulIngestQueueing(assetId);
        var content = Encoding.UTF8.GetBytes("{\"id\": \"https://example.org/anno\", \"type\": \"AnnotationPage\"}");

        // Act
        var response = await PostContent(assetId, adjunctId, content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        await ShouldBeUploaded(assetId, adjunctId, content, "application/json");
    }

    [Fact]
    public async Task PostContent_Returns404_WhenAdjunctNotFound()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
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
        await ShouldNotBeUploaded(assetId, adjunctId);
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
        await ShouldNotBeUploaded(assetId, adjunctId);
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
    public async Task PutAdjunct_RetainsUploadedContent_WithoutReingest_WhenNoOriginOrExternalId()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        var finished = DateTime.UtcNow.AddDays(-1);
        await AddCustomerStorage(assetId, numberOfAdjuncts: 1, sizeOfAdjuncts: 1000);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, mediaType: "text/plain", uploadedContent: UploadedAt(assetId, adjunctId), size: 1000,
                optimised: true);
        await dbContext.SaveChangesAsync();
        await dbContext.Adjuncts.Where(a => a.AssetId == assetId && a.Id == adjunctId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Finished, finished));

        const string json = """
                            {
                              "@type": "Text",
                              "iiifLink": "seeAlso",
                              "mediaType": "text/plain",
                              "label": { "en": [ "new label" ] }
                            }
                            """;

        // Act
        var response = await PutAdjunct(assetId, adjunctId, json);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var adjunct = await response.ReadAsHydraResponseAsync<Adjunct>();
        adjunct.Label!["en"].Should().ContainSingle("new label");
        adjunct.PublicId.Should().EndWith($"adjuncts/{assetId}/{adjunctId}", "uploaded content is still served");
        adjunct.UploadedContent.Should().BeTrue("not required to be supplied when updating metadata");

        var dbAdjunct = await GetDbAdjunct(assetId, adjunctId);
        dbAdjunct.UploadedContent.Should().EndWith(UploadKey(assetId, adjunctId));
        dbAdjunct.Size.Should().Be(1000);
        dbAdjunct.Optimised.Should().BeTrue();
        dbAdjunct.Finished.Should().BeCloseTo(finished, TimeSpan.FromSeconds(1));
        await ShouldHaveStorage(assetId, 1, 1000, "storage unchanged");

        A.CallTo(() => IngestNotificationSender.SendIngestAdjunctRequest(
            A<IReadOnlyList<DLCS.Model.Assets.Adjunct>>.That.Matches(a => a.Any(adj => adj.AssetId == assetId)),
            A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Theory]
    [InlineData(DLCS.Model.Assets.IIIFLinkType.SeeAlso, true)]
    [InlineData(DLCS.Model.Assets.IIIFLinkType.Annotations, false)]
    public async Task PutAdjunct_ReingestsUploadedContent_OnlyWhenChangedToAnnotations(
        DLCS.Model.Assets.IIIFLinkType from,
        bool expectIngest)
    {
        // Arrange - uploaded content is only checked to be valid JSON when ingested as 'annotations'
        var assetId = AssetIdGenerator.GetAssetId(assetPostfix: from.ToString());
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId, numberOfAdjuncts: 1, sizeOfAdjuncts: 1000);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, mediaType: "application/json", iiifLinkType: from,
                uploadedContent: UploadedAt(assetId, adjunctId), size: 1000, optimised: true);
        await dbContext.SaveChangesAsync();
        SetupSuccessfulIngestQueueing(assetId);

        const string json = """
                            {
                              "@type": "AnnotationPage",
                              "iiifLink": "annotations",
                              "mediaType": "application/json"
                            }
                            """;

        // Act
        var response = await PutAdjunct(assetId, adjunctId, json);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var dbAdjunct = await GetDbAdjunct(assetId, adjunctId);
        dbAdjunct.IIIFLink.Should().Be(DLCS.Model.Assets.IIIFLinkType.Annotations);
        dbAdjunct.UploadedContent.Should().EndWith(UploadKey(assetId, adjunctId), "uploaded content is kept");
        (dbAdjunct.Ingesting == true).Should().Be(expectIngest);
        await ShouldHaveStorage(assetId, 1, 1000, "already counted, so storage unchanged");

        A.CallTo(() => IngestNotificationSender.SendIngestAdjunctRequest(
                A<IReadOnlyList<DLCS.Model.Assets.Adjunct>>.That.Matches(a => a.Any(adj => adj.AssetId == assetId)),
                A<CancellationToken>._))
            .MustHaveHappened(expectIngest ? 1 : 0, Times.Exactly);
    }

    [Fact]
    public async Task PutAdjunct_IgnoresSuppliedUploadedContent()
    {
        // Arrange - e.g. a client sending back the JSON from a GET, with 'uploadedContent' changed
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId, numberOfAdjuncts: 1, sizeOfAdjuncts: 1000);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, mediaType: "text/plain", uploadedContent: UploadedAt(assetId, adjunctId),
                size: 1000, optimised: true);
        await dbContext.SaveChangesAsync();

        const string json = """
                            {
                              "@type": "Text",
                              "iiifLink": "seeAlso",
                              "mediaType": "text/plain",
                              "uploadedContent": false
                            }
                            """;

        // Act
        var response = await PutAdjunct(assetId, adjunctId, json);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var adjunct = await response.ReadAsHydraResponseAsync<Adjunct>();
        adjunct.UploadedContent.Should().BeTrue();
        (await GetDbAdjunct(assetId, adjunctId)).UploadedContent.Should().Be(UploadedAt(assetId, adjunctId));
    }

    [Fact]
    public async Task PutAdjunct_ReleasesUploadedContent_WhenExternalIdSupplied()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId, numberOfAdjuncts: 1, sizeOfAdjuncts: 1000);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, mediaType: "text/plain", uploadedContent: UploadedAt(assetId, adjunctId), size: 1000,
                optimised: true);
        await dbContext.SaveChangesAsync();

        const string json = """
                            {
                              "@type": "Text",
                              "iiifLink": "seeAlso",
                              "mediaType": "text/plain",
                              "externalId": "https://example.org/external.txt"
                            }
                            """;

        // Act
        var response = await PutAdjunct(assetId, adjunctId, json);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var dbAdjunct = await GetDbAdjunct(assetId, adjunctId);
        dbAdjunct.UploadedContent.Should().BeNull();
        dbAdjunct.ExternalId.Should().Be(new Uri("https://example.org/external.txt"));
        await ShouldHaveStorage(assetId, 0, 0, "no longer stored by DLCS");

        A.CallTo(() => DeliverableNotificationSender.SendDeliverableModifiedMessage(
            A<IReadOnlyCollection<NotificationRecord<DLCS.Model.Assets.Adjunct>>>.That.Matches(r =>
                r.Count == 1 && r.First().Before!.UploadedContent != null && r.First().After!.UploadedContent == null &&
                r.First().After!.AssetId == assetId),
            A<CancellationToken>._)).MustHaveHappened();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PutAdjunct_SettlesUploadedContentStorage_WhenOriginSupplied(bool originOptimised)
    {
        // Arrange - Engine only counts the previous size of content at a non-optimised origin, so the API settles the
        // uploaded content's size and clears it
        var assetId = AssetIdGenerator.GetAssetId(assetPostfix: originOptimised.ToString());
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId, numberOfAdjuncts: 1, sizeOfAdjuncts: 1000);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, mediaType: "text/plain", uploadedContent: UploadedAt(assetId, adjunctId),
                size: 1000, optimised: true);
        await dbContext.SaveChangesAsync();
        SetupSuccessfulIngestQueueing(assetId);

        const string json = """
                            {
                              "@type": "Text",
                              "iiifLink": "seeAlso",
                              "mediaType": "text/plain",
                              "origin": "https://example.org/origin.txt"
                            }
                            """;

        // Act
        var response = await PutAdjunct(assetId, adjunctId, json);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var dbAdjunct = await GetDbAdjunct(assetId, adjunctId);
        dbAdjunct.UploadedContent.Should().BeNull();
        dbAdjunct.Origin.Should().Be("https://example.org/origin.txt");
        dbAdjunct.Size.Should().BeNull("Engine records the new content's size on ingest");
        await ShouldHaveStorage(assetId, 1, 0, "still stored by DLCS, uploaded content's size released");
    }

    [Fact]
    public async Task PostContent_ClearsSize_WhenReplacingContentAtOptimisedOrigin()
    {
        // Arrange - content at an optimised origin didn't count towards stored size, but uploaded content does, so the
        // size is cleared for Engine to count the upload in full
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId, numberOfAdjuncts: 1);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, origin: "https://example.org/origin.jpg", size: 500, optimised: true);
        await dbContext.SaveChangesAsync();
        SetupSuccessfulIngestQueueing(assetId);
        var content = Encoding.UTF8.GetBytes("adjunct content");

        // Act
        var response = await PostContent(assetId, adjunctId, content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var dbAdjunct = await GetDbAdjunct(assetId, adjunctId);
        dbAdjunct.UploadedContent.Should().EndWith(UploadKey(assetId, adjunctId));
        dbAdjunct.Size.Should().BeNull();
        await ShouldHaveStorage(assetId, 1, 0, "Engine adjusts storage on ingest");
    }

    [Fact]
    public async Task DeleteAdjunct_DecrementsStorage_WhenUploadedContent()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await AddCustomerStorage(assetId, numberOfAdjuncts: 1, sizeOfAdjuncts: 1000);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, uploadedContent: UploadedAt(assetId, adjunctId), size: 1000, optimised: true);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .DeleteAsync($"{assetId.ToApiResourcePath()}/adjuncts/{adjunctId}");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        await ShouldHaveStorage(assetId, 0, 0, "uploaded content counts towards stored size");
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

    [Fact]
    public async Task GetContent_Returns200_WithUploadedContent()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        var content = Encoding.UTF8.GetBytes("uploaded content");
        await PutInBucket(LocalStackFixture.OriginBucketName, UploadKey(assetId, adjunctId), content);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, mediaType: "text/plain", uploadedContent: UploadedAt(assetId, adjunctId));
        await dbContext.SaveChangesAsync();

        // Act
        var response = await GetContent(assetId, adjunctId);

        // Assert
        await ShouldHaveContent(response, content, "text/plain");
    }

    [Fact]
    public async Task GetContent_Returns200_WithIngestedContent_WhenOriginNotOptimised()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        var content = Encoding.UTF8.GetBytes("ingested content");
        await PutInBucket(LocalStackFixture.StorageBucketName, StoredKey(assetId, adjunctId), content);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, mediaType: "text/plain", origin: "https://example.org/adjunct.txt");
        await dbContext.SaveChangesAsync();

        // Act
        var response = await GetContent(assetId, adjunctId);

        // Assert
        await ShouldHaveContent(response, content, "text/plain");
    }

    [Fact]
    public async Task GetContent_Returns200_WithContentFromOrigin_WhenOriginOptimised()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        var content = Encoding.UTF8.GetBytes("optimised content");
        var key = $"optimised/{assetId}/{adjunctId}";
        await PutInBucket(LocalStackFixture.OriginBucketName, key, content);
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, mediaType: "text/plain", optimised: true,
                origin: $"https://{LocalStackFixture.OriginBucketName}.s3.eu-west-1.amazonaws.com/{key}");
        await dbContext.SaveChangesAsync();

        // Act
        var response = await GetContent(assetId, adjunctId);

        // Assert
        await ShouldHaveContent(response, content, "text/plain");
    }

    [Fact]
    public async Task GetContent_Returns200_IgnoringAccessControl()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        var content = Encoding.UTF8.GetBytes("restricted content");
        await PutInBucket(LocalStackFixture.OriginBucketName, UploadKey(assetId, adjunctId), content);
        await dbContext.Images.AddTestAsset(assetId, roles: "https://example.org/roles/restricted")
            .WithTestAdjunct(adjunctId, mediaType: "text/plain", uploadedContent: UploadedAt(assetId, adjunctId));
        await dbContext.SaveChangesAsync();

        // Act
        var response = await GetContent(assetId, adjunctId);

        // Assert
        await ShouldHaveContent(response, content, "text/plain");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetContent_ContentLinkOnAdjunct_ResolvesToContent(bool hasContent)
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        var content = Encoding.UTF8.GetBytes("linked content");
        if (hasContent)
        {
            await PutInBucket(LocalStackFixture.OriginBucketName, UploadKey(assetId, adjunctId), content);
        }

        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, mediaType: "text/plain", withoutContentSource: !hasContent,
                uploadedContent: hasContent ? UploadedAt(assetId, adjunctId) : null);
        await dbContext.SaveChangesAsync();

        var adjunctResponse = await httpClient.AsCustomer(assetId.Customer)
            .GetAsync($"{assetId.ToApiResourcePath()}/adjuncts/{adjunctId}");
        var adjunct = await adjunctResponse.ReadAsHydraResponseAsync<Adjunct>();
        adjunct.Content.Should().NotBeNull("the content link is output for any adjunct that isn't external");

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer).GetAsync(adjunct.Content);

        // Assert
        if (hasContent)
        {
            await ShouldHaveContent(response, content, "text/plain");
        }
        else
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound, "no content has been supplied yet");
        }
    }

    [Fact]
    public async Task GetContent_Returns404_WhenAdjunctExternal()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, externalId: "https://example.org/external.txt");
        await dbContext.SaveChangesAsync();

        // Act
        var response = await GetContent(assetId, adjunctId);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetContent_Returns404_WhenAdjunctHasNoContent()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, withoutContentSource: true);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await GetContent(assetId, adjunctId);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetContent_Returns404_WhenContentNotIngestedYet()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var adjunctId = AdjunctIdGenerator.GetAdjunctId();
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct(adjunctId, origin: "https://example.org/adjunct.txt");
        await dbContext.SaveChangesAsync();

        // Act
        var response = await GetContent(assetId, adjunctId);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetContent_Returns404_WhenAdjunctNotFound()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        await dbContext.Images.AddTestAsset(assetId);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await GetContent(assetId, "not-found");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private Task<HttpResponseMessage> GetContent(AssetId assetId, string adjunctId)
        => httpClient.AsCustomer(assetId.Customer)
            .GetAsync($"{assetId.ToApiResourcePath()}/adjuncts/{adjunctId}/content");

    private Task PutInBucket(string bucket, string key, byte[] content)
        => amazonS3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = key,
            InputStream = new MemoryStream(content),
        });

    private static async Task ShouldHaveContent(HttpResponseMessage response, byte[] expected, string contentType)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be(contentType, "adjunct mediaType is used");
        response.Content.Headers.ContentLength.Should().Be(expected.Length);
        (await response.Content.ReadAsByteArrayAsync()).Should().BeEquivalentTo(expected);
    }

    private static string StoredKey(AssetId assetId, string adjunctId) => $"{assetId}/adjuncts/{adjunctId}";

    private Task<HttpResponseMessage> PostContent(AssetId assetId, string adjunctId, byte[] content)
    {
        var byteContent = new ByteArrayContent(content);
        byteContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return httpClient.AsCustomer(assetId.Customer)
            .PostAsync($"{assetId.ToApiResourcePath()}/adjuncts/{adjunctId}/content", byteContent);
    }

    /// <summary>
    /// Stub the ingest notification sender to report every adjunct for the asset as queued. Unstubbed it returns 0,
    /// which the handler treats as a failure to queue (500)
    /// </summary>
    private static void SetupSuccessfulIngestQueueing(AssetId assetId)
        => A.CallTo(() => IngestNotificationSender.SendIngestAdjunctRequest(
                A<IReadOnlyList<DLCS.Model.Assets.Adjunct>>.That.Matches(a => a[0].AssetId == assetId),
                A<CancellationToken>._))
            .ReturnsLazily((IReadOnlyList<DLCS.Model.Assets.Adjunct> a, CancellationToken _) =>
                Task.FromResult(a.Count));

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

    private static string UploadKey(AssetId assetId, string adjunctId) => $"{assetId}/adjuncts/{adjunctId}";

    private static string UploadedAt(AssetId assetId, string adjunctId)
        => $"https://{LocalStackFixture.OriginBucketName}.s3.eu-west-1.amazonaws.com/{UploadKey(assetId, adjunctId)}";

    private async Task ShouldBeUploaded(AssetId assetId, string adjunctId, byte[] expected, string contentType)
    {
        using var item = await amazonS3.GetObjectAsync(LocalStackFixture.OriginBucketName,
            UploadKey(assetId, adjunctId));
        item.Headers.ContentType.Should().Be(contentType, "adjunct mediaType is used as content-type");
        using var memoryStream = new MemoryStream();
        await item.ResponseStream.CopyToAsync(memoryStream);
        memoryStream.ToArray().Should().BeEquivalentTo(expected);
    }

    private async Task ShouldNotBeUploaded(AssetId assetId, string adjunctId)
    {
        var stored = await amazonS3.ListObjectsV2Async(new ListObjectsV2Request
        {
            BucketName = LocalStackFixture.OriginBucketName,
            Prefix = UploadKey(assetId, adjunctId)
        });
        (stored.S3Objects ?? []).Should().BeEmpty("content is rejected before being stored");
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
