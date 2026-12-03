using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using API.Client;
using API.Infrastructure;
using API.Tests.Integration.Infrastructure;
using DLCS.AWS.SNS.Messaging;
using DLCS.Model.Assets;
using DLCS.Model.Messaging;
using DLCS.Model.Processing;
using DLCS.Repository;
using DLCS.Web.Response;
using FakeItEasy;
using Hydra.Collections;
using Hydra.Model;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Test.Helpers.Data;
using Test.Helpers.Integration;
using Test.Helpers.Integration.Infrastructure;
using AdjunctBatch = DLCS.HydraModel.AdjunctBatch;
using CustomerAdjunctQueue = DLCS.HydraModel.CustomerAdjunctQueue;

namespace API.Tests.Integration;

[Trait("Category", "Integration")]
[Collection(StorageCollection.CollectionName)]
public class CustomerAdjunctQueueTests : IClassFixture<ProtagonistAppFactory<Startup>>
{
    private readonly HttpClient httpClient;
    private readonly DlcsContext dbContext;
    private static readonly IDeliverableNotificationSender DeliverableNotificationSender = A.Fake<IDeliverableNotificationSender>();
    private static readonly IIngestNotificationSender IngestNotificationSender = A.Fake<IIngestNotificationSender>();
    private static readonly IBatchCompletedNotificationSender BatchCompletedNotificationSender = A.Fake<IBatchCompletedNotificationSender>();

    public CustomerAdjunctQueueTests(StorageFixture storageFixture, ProtagonistAppFactory<Startup> factory)
    {
        httpClient = factory.ConfigureBasicAuthedIntegrationTestHttpClient(
            storageFixture.DbFixture, "API-Test",
            f => f.WithLocalStack(storageFixture.LocalStackFixture)
                .WithTestServices(services =>
                {
                    services.AddAuthentication("API-Test")
                        .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(
                            "API-Test", o => { });
                    services.AddSingleton(_ => DeliverableNotificationSender);
                    services.AddScoped(_ => IngestNotificationSender);
                    services.AddScoped(_ => BatchCompletedNotificationSender);
                }));
        dbContext = storageFixture.DbFixture.DbContext;
        storageFixture.DbFixture.CleanUp();
    }

    [Fact]
    public async Task PostAdjunctBatch_Returns400_WhenMembersEmpty()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        const string json = """{ "member": [] }""";

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .PostAsync($"/customers/{assetId.Customer}/adjunctQueue",
                new StringContent(json, Encoding.UTF8, "application/json"));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PostAdjunctBatch_Returns400_WhenAssetFieldMissing()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        const string json = """
                            {
                              "member": [{
                                "id": "adj-1",
                                "@type": "Image",
                                "mediaType": "image/jpeg",
                                "iiifLink": "seeAlso",
                                "externalId": "https://example.com/adj"
                              }]
                            }
                            """;

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .PostAsync($"/customers/{assetId.Customer}/adjunctQueue",
                new StringContent(json, Encoding.UTF8, "application/json"));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = await response.ReadAsJsonAsync<Error>(ensureSuccess: false);
        error.Detail.Should().Contain("asset");
    }

    [Theory]
    [InlineData("not-valid")]
    [InlineData("just/two")]
    [InlineData("https://example.com/no/asset/path")]
    public async Task PostAdjunctBatch_Returns400_WhenAssetIdInvalidFormat(string invalidAsset)
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var json = $$"""
                     {
                       "member": [{
                         "id": "adj-1",
                         "asset": "{{invalidAsset}}",
                         "@type": "Image",
                         "mediaType": "image/jpeg",
                         "iiifLink": "seeAlso",
                         "externalId": "https://example.com/adj"
                       }]
                     }
                     """;

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .PostAsync($"/customers/{assetId.Customer}/adjunctQueue",
                new StringContent(json, Encoding.UTF8, "application/json"));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PostAdjunctBatch_Returns400_WhenAssetBelongsToDifferentCustomer()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        const int differentCustomer = 1;
        var json = $$"""
                     {
                       "member": [{
                         "id": "adj-1",
                         "asset": "{{differentCustomer}}/1/some-asset",
                         "@type": "Image",
                         "mediaType": "image/jpeg",
                         "iiifLink": "seeAlso",
                         "externalId": "https://example.com/adj"
                       }]
                     }
                     """;

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .PostAsync($"/customers/{assetId.Customer}/adjunctQueue",
                new StringContent(json, Encoding.UTF8, "application/json"));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = await response.ReadAsJsonAsync<Error>(ensureSuccess: false);
        error.Detail.Should().Contain($"does not belong to customer {assetId.Customer}");
    }

    [Fact]
    public async Task PostAdjunctBatch_Returns404_WhenAssetDoesNotExist()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var json = $$"""
                     {
                       "member": [{
                         "id": "adj-1",
                         "asset": "{{assetId}}",
                         "@type": "Image",
                         "mediaType": "image/jpeg",
                         "iiifLink": "seeAlso",
                         "externalId": "https://example.com/adj"
                       }]
                     }
                     """;

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .PostAsync($"/customers/{assetId.Customer}/adjunctQueue",
                new StringContent(json, Encoding.UTF8, "application/json"));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task PostAdjunctBatch_Returns201_WithBatch_ForSingleExternalAdjunct()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        await dbContext.Images.AddTestAsset(assetId);
        await dbContext.SaveChangesAsync();

        var json = $$"""
                     {
                       "member": [{
                         "id": "adj-1",
                         "asset": "{{assetId}}",
                         "@type": "Image",
                         "mediaType": "image/jpeg",
                         "iiifLink": "seeAlso",
                         "externalId": "https://example.com/adj"
                       }]
                     }
                     """;

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .PostAsync($"/customers/{assetId.Customer}/adjunctQueue",
                new StringContent(json, Encoding.UTF8, "application/json"));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = await response.ReadAsHydraResponseAsync<AdjunctBatch>();
        batch.Count.Should().Be(1);
        batch.Completed.Should().Be(1, "external adjuncts complete immediately");
        batch.Errors.Should().Be(0);
        batch.Finished.Should().NotBeNull("all adjuncts are external so batch is finished");

        var batchId = ParseBatchId(batch);
        var dbBatch = await dbContext.AdjunctBatches.AsNoTracking().SingleAsync(b => b.Id == batchId);
        dbBatch.Count.Should().Be(1);
        dbBatch.Completed.Should().Be(1);

        var junctionRecord = await dbContext.AdjunctBatchAdjuncts.AsNoTracking().SingleAsync(a => a.BatchId == batchId);
        junctionRecord.AdjunctId.Should().Be("adj-1");
        junctionRecord.Status.Should().Be(DLCS.Model.Assets.BatchStatus.Completed);

        A.CallTo(() => IngestNotificationSender.SendIngestAdjunctRequest(
                A<IReadOnlyList<DLCS.Model.Assets.Adjunct>>._, A<CancellationToken>._))
            .MustNotHaveHappened();
        A.CallTo(() => BatchCompletedNotificationSender.SendBatchCompletedMessage(
                A<DLCS.Model.Assets.AdjunctBatch>.That.Matches(b => b.Id == batchId), A<CancellationToken>._))
            .MustHaveHappened(1, Times.Exactly);
    }

    [Fact]
    public async Task PostAdjunctBatch_Returns201_WithBatch_ForSingleHostedAdjunct()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        await dbContext.Images.AddTestAsset(assetId);
        await dbContext.SaveChangesAsync();

        A.CallTo(() => IngestNotificationSender.SendIngestAdjunctRequest(
                A<IReadOnlyList<DLCS.Model.Assets.Adjunct>>._, A<CancellationToken>._))
            .ReturnsLazily(_ => Task.FromResult(1));

        var json = $$"""
                     {
                       "member": [{
                         "id": "adj-hosted-1",
                         "asset": "{{assetId}}",
                         "@type": "Image",
                         "mediaType": "image/jpeg",
                         "iiifLink": "seeAlso",
                         "origin": "https://example.com/source.jpg"
                       }]
                     }
                     """;

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .PostAsync($"/customers/{assetId.Customer}/adjunctQueue",
                new StringContent(json, Encoding.UTF8, "application/json"));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = await response.ReadAsHydraResponseAsync<AdjunctBatch>();
        batch.Count.Should().Be(1);
        batch.Completed.Should().Be(0, "hosted adjunct is not yet complete");
        batch.Finished.Should().BeNull("batch is not finished until engine processes the adjunct");

        var batchId = ParseBatchId(batch);
        var junctionRecord = await dbContext.AdjunctBatchAdjuncts.AsNoTracking().SingleAsync(a => a.BatchId == batchId);
        junctionRecord.AdjunctId.Should().Be("adj-hosted-1");
        junctionRecord.Status.Should().Be(DLCS.Model.Assets.BatchStatus.Waiting);

        A.CallTo(() => IngestNotificationSender.SendIngestAdjunctRequest(
                A<IReadOnlyList<DLCS.Model.Assets.Adjunct>>.That.Matches(a => a.Single().Id == "adj-hosted-1"),
                A<CancellationToken>._))
            .MustHaveHappened(1, Times.Exactly);
        A.CallTo(() => BatchCompletedNotificationSender.SendBatchCompletedMessage(
                A<DLCS.Model.Assets.AdjunctBatch>.That.Matches(b => b.Id == batchId), A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task PostAdjunctBatch_Returns201_WithMixedExternalAndHosted_CountsCorrect()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        await dbContext.Images.AddTestAsset(assetId);
        await dbContext.SaveChangesAsync();

        A.CallTo(() => IngestNotificationSender.SendIngestAdjunctRequest(
                A<IReadOnlyList<DLCS.Model.Assets.Adjunct>>._, A<CancellationToken>._))
            .ReturnsLazily(call => Task.FromResult(
                ((IReadOnlyList<DLCS.Model.Assets.Adjunct>)call.Arguments[0]!).Count));

        var json = $$"""
                     {
                       "member": [
                         {
                           "id": "adj-ext",
                           "asset": "{{assetId}}",
                           "@type": "Image",
                           "mediaType": "image/jpeg",
                           "iiifLink": "seeAlso",
                           "externalId": "https://example.com/ext.jpg"
                         },
                         {
                           "id": "adj-hosted",
                           "asset": "{{assetId}}",
                           "@type": "Image",
                           "mediaType": "image/jpeg",
                           "iiifLink": "seeAlso",
                           "origin": "https://example.com/source.jpg"
                         }
                       ]
                     }
                     """;

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .PostAsync($"/customers/{assetId.Customer}/adjunctQueue",
                new StringContent(json, Encoding.UTF8, "application/json"));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = await response.ReadAsHydraResponseAsync<AdjunctBatch>();
        batch.Count.Should().Be(2);
        batch.Completed.Should().Be(1, "only the external adjunct completes immediately");
        batch.Finished.Should().BeNull("one hosted adjunct is still pending");

        var batchId = ParseBatchId(batch);
        var junctionRecords = await dbContext.AdjunctBatchAdjuncts.AsNoTracking()
            .Where(a => a.BatchId == batchId)
            .ToListAsync();
        junctionRecords.Should().HaveCount(2);
        junctionRecords.Single(a => a.AdjunctId == "adj-ext").Status.Should().Be(DLCS.Model.Assets.BatchStatus.Completed);
        junctionRecords.Single(a => a.AdjunctId == "adj-hosted").Status.Should().Be(DLCS.Model.Assets.BatchStatus.Waiting);
        A.CallTo(() => BatchCompletedNotificationSender.SendBatchCompletedMessage(
                A<DLCS.Model.Assets.AdjunctBatch>.That.Matches(b => b.Id == batchId), A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task PostAdjunctBatch_Returns201_UpsertsExistingAdjunct()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct("adj-existing", externalId: "https://example.com/old.jpg");
        await dbContext.SaveChangesAsync();

        var json = $$"""
                     {
                       "member": [{
                         "id": "adj-existing",
                         "asset": "{{assetId}}",
                         "@type": "Image",
                         "mediaType": "image/png",
                         "iiifLink": "seeAlso",
                         "externalId": "https://example.com/new.jpg"
                       }]
                     }
                     """;

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .PostAsync($"/customers/{assetId.Customer}/adjunctQueue",
                new StringContent(json, Encoding.UTF8, "application/json"));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var batchId = ParseBatchId(await response.ReadAsHydraResponseAsync<AdjunctBatch>());

        var updatedAdjunct = await dbContext.Adjuncts.AsNoTracking()
            .SingleAsync(a => a.AssetId == assetId && a.Id == "adj-existing");
        updatedAdjunct.ExternalId.Should().Be(new Uri("https://example.com/new.jpg"));
        updatedAdjunct.MediaType.Should().Be("image/png");
        updatedAdjunct.Batch.Should().Be(batchId);
    }

    [Fact]
    public async Task PostAdjunctBatch_Returns201_AdjunctHasBatchIdSet()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        await dbContext.Images.AddTestAsset(assetId);
        await dbContext.SaveChangesAsync();

        var json = $$"""
                     {
                       "member": [{
                         "id": "adj-batch-fk",
                         "asset": "{{assetId}}",
                         "@type": "Image",
                         "mediaType": "image/jpeg",
                         "iiifLink": "seeAlso",
                         "externalId": "https://example.com/adj"
                       }]
                     }
                     """;

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .PostAsync($"/customers/{assetId.Customer}/adjunctQueue",
                new StringContent(json, Encoding.UTF8, "application/json"));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var batchId = ParseBatchId(await response.ReadAsHydraResponseAsync<AdjunctBatch>());

        var adjunct = await dbContext.Adjuncts.AsNoTracking()
            .SingleAsync(a => a.AssetId == assetId && a.Id == "adj-batch-fk");
        adjunct.Batch.Should().Be(batchId, "adjunct should reference the created batch");
    }

    [Fact]
    public async Task GetAdjunctQueue_Returns404_WhenQueueNotFound()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .GetAsync($"/customers/{assetId.Customer}/adjunctQueue");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetAdjunctQueue_Returns200_WithSizeFromQueueRow_WhenNoBatches()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        await dbContext.Queues.AddAsync(new Queue { Customer = assetId.Customer, Name = QueueNames.Adjunct, Size = 7 });
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .GetAsync($"/customers/{assetId.Customer}/adjunctQueue");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var queue = await response.ReadAsHydraResponseAsync<CustomerAdjunctQueue>();
        queue.Size.Should().Be(7);
        queue.BatchesWaiting.Should().Be(0);
        queue.AdjunctsWaiting.Should().Be(0);
    }

    [Fact]
    public async Task GetAdjunctQueue_Returns200_WithBatchesWaitingAndAdjunctsWaiting_ExcludingInProgressAndFinishedBatches()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        await dbContext.Queues.AddAsync(new Queue { Customer = assetId.Customer, Name = QueueNames.Adjunct, Size = 10 });
        // finished - excluded
        await dbContext.AdjunctBatches.AddTestAdjunctBatch(customer: assetId.Customer, count: 5, completed: 5,
            finished: DateTime.UtcNow);
        // unfinished, nothing started yet - counts as waiting
        await dbContext.AdjunctBatches.AddTestAdjunctBatch(customer: assetId.Customer, count: 5, completed: 0);
        // unfinished but already partially processed - excluded, still being worked on
        await dbContext.AdjunctBatches.AddTestAdjunctBatch(customer: assetId.Customer, count: 8, completed: 6);
        // unfinished but has an error recorded - also excluded, platform has started working on it
        await dbContext.AdjunctBatches.AddTestAdjunctBatch(customer: assetId.Customer, count: 3, errors: 1);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .GetAsync($"/customers/{assetId.Customer}/adjunctQueue");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var queue = await response.ReadAsHydraResponseAsync<CustomerAdjunctQueue>();
        queue.Size.Should().Be(10);
        queue.BatchesWaiting.Should().Be(1, "only batch 2 has not started processing");
        queue.AdjunctsWaiting.Should().Be(5, "only batch 2's 5 adjuncts have not started processing");
    }

    [Fact]
    public async Task GetAdjunctQueue_Links_ResolveToWorkingCollectionEndpoints()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        await dbContext.Queues.AddAsync(new Queue { Customer = assetId.Customer, Name = QueueNames.Adjunct, Size = 0 });
        await dbContext.AdjunctBatches.AddTestAdjunctBatch(customer: assetId.Customer, count: 1, completed: 0);
        await dbContext.AdjunctBatches.AddTestAdjunctBatch(customer: assetId.Customer, count: 1, completed: 1,
            finished: DateTime.UtcNow);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .GetAsync($"/customers/{assetId.Customer}/adjunctQueue");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var queue = await response.ReadAsHydraResponseAsync<CustomerAdjunctQueue>();

        // Assert
        queue.Batches.Should().EndWith("/adjunctQueue/batches");
        queue.Active.Should().EndWith("/adjunctQueue/active");
        queue.Recent.Should().EndWith("/adjunctQueue/recent");

        var batches = await (await httpClient.AsCustomer(assetId.Customer).GetAsync(queue.Batches))
            .ReadAsHydraResponseAsync<HydraCollection<AdjunctBatch>>();
        batches.TotalItems.Should().Be(2);

        var active = await (await httpClient.AsCustomer(assetId.Customer).GetAsync(queue.Active))
            .ReadAsHydraResponseAsync<HydraCollection<AdjunctBatch>>();
        active.TotalItems.Should().Be(1);

        var recent = await (await httpClient.AsCustomer(assetId.Customer).GetAsync(queue.Recent))
            .ReadAsHydraResponseAsync<HydraCollection<AdjunctBatch>>();
        recent.TotalItems.Should().Be(1);
    }

    [Fact]
    public async Task GetAdjunctBatches_Returns200_Empty_WhenNoBatches()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .GetAsync($"/customers/{assetId.Customer}/adjunctQueue/batches");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var batches = await response.ReadAsHydraResponseAsync<HydraCollection<AdjunctBatch>>();
        batches.Members.Should().BeEmpty();
    }

    [Fact]
    public async Task GetAdjunctBatches_Returns200_MostRecentlySubmittedFirst_ByDefault()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var earlier = DateTime.UtcNow.AddMinutes(-10);
        var later = DateTime.UtcNow;
        var earlierBatch = (await dbContext.AdjunctBatches.AddTestAdjunctBatch(customer: assetId.Customer,
            submitted: earlier, finished: DateTime.UtcNow)).Entity;
        var laterBatch = (await dbContext.AdjunctBatches.AddTestAdjunctBatch(customer: assetId.Customer,
            submitted: later)).Entity;
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .GetAsync($"/customers/{assetId.Customer}/adjunctQueue/batches");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var batches = await response.ReadAsHydraResponseAsync<HydraCollection<AdjunctBatch>>();
        batches.Members.Select(b => b.GetLastPathElementAsInt()).Should().ContainInOrder(laterBatch.Id, earlierBatch.Id);
    }

    [Fact]
    public async Task GetAdjunctBatches_Returns200_OrdersAscending_WhenOrderByRequested()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var earlier = DateTime.UtcNow.AddMinutes(-10);
        var later = DateTime.UtcNow;
        var earlierBatch = (await dbContext.AdjunctBatches.AddTestAdjunctBatch(customer: assetId.Customer,
            submitted: earlier)).Entity;
        var laterBatch = (await dbContext.AdjunctBatches.AddTestAdjunctBatch(customer: assetId.Customer,
            submitted: later)).Entity;
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .GetAsync($"/customers/{assetId.Customer}/adjunctQueue/batches?orderBy=submitted");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var batches = await response.ReadAsHydraResponseAsync<HydraCollection<AdjunctBatch>>();
        batches.Members.Select(b => b.GetLastPathElementAsInt()).Should().ContainInOrder(earlierBatch.Id, laterBatch.Id);
    }

    [Fact]
    public async Task GetActiveAdjunctBatches_Returns200_OnlyUnfinishedBatches()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var activeBatch = (await dbContext.AdjunctBatches.AddTestAdjunctBatch(customer: assetId.Customer)).Entity;
        await dbContext.AdjunctBatches.AddTestAdjunctBatch(customer: assetId.Customer, finished: DateTime.UtcNow);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .GetAsync($"/customers/{assetId.Customer}/adjunctQueue/active");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var batches = await response.ReadAsHydraResponseAsync<HydraCollection<AdjunctBatch>>();
        batches.Members.Should().ContainSingle(b => b.GetLastPathElementAsInt() == activeBatch.Id);
    }

    [Fact]
    public async Task GetActiveAdjunctBatches_Returns200_OrdersDescending_WhenOrderByDescendingRequested()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var earlier = DateTime.UtcNow.AddMinutes(-10);
        var later = DateTime.UtcNow;
        var earlierBatch = (await dbContext.AdjunctBatches.AddTestAdjunctBatch(customer: assetId.Customer,
            submitted: earlier)).Entity;
        var laterBatch = (await dbContext.AdjunctBatches.AddTestAdjunctBatch(customer: assetId.Customer,
            submitted: later)).Entity;
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .GetAsync($"/customers/{assetId.Customer}/adjunctQueue/active?orderByDescending=submitted");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var batches = await response.ReadAsHydraResponseAsync<HydraCollection<AdjunctBatch>>();
        batches.Members.Select(b => b.GetLastPathElementAsInt()).Should().ContainInOrder(laterBatch.Id, earlierBatch.Id);
    }

    [Fact]
    public async Task GetRecentAdjunctBatches_Returns200_OnlyFinishedBatches_OrderedByFinishedDescending()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        await dbContext.AdjunctBatches.AddTestAdjunctBatch(customer: assetId.Customer);
        var olderFinishedBatch = (await dbContext.AdjunctBatches.AddTestAdjunctBatch(customer: assetId.Customer,
            finished: DateTime.UtcNow.AddDays(-7))).Entity;
        var newerFinishedBatch = (await dbContext.AdjunctBatches.AddTestAdjunctBatch(customer: assetId.Customer,
            finished: DateTime.UtcNow)).Entity;
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .GetAsync($"/customers/{assetId.Customer}/adjunctQueue/recent");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var batches = await response.ReadAsHydraResponseAsync<HydraCollection<AdjunctBatch>>();
        batches.Members.Select(b => b.GetLastPathElementAsInt()).Should().ContainInOrder(newerFinishedBatch.Id, olderFinishedBatch.Id);
    }

    [Fact]
    public async Task GetAdjunctBatch_Returns404_WhenBatchNotFound()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .GetAsync($"/customers/{assetId.Customer}/adjunctQueue/batches/999999");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetAdjunctBatch_Returns404_WhenBatchBelongsToDifferentCustomer()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        await dbContext.Images.AddTestAsset(assetId);
        await dbContext.SaveChangesAsync();

        // Create a batch owned by a different customer directly in DB
        var otherCustomerBatch = new DLCS.Model.Assets.AdjunctBatch
        {
            Customer = assetId.Customer + 1,
            Submitted = DateTime.UtcNow,
            Count = 0,
            Completed = 0,
            Errors = 0
        };
        dbContext.AdjunctBatches.Add(otherCustomerBatch);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .GetAsync($"/customers/{assetId.Customer}/adjunctQueue/batches/{otherCustomerBatch.Id}");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetAdjunctBatch_Returns200_WithBatchDetails()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        await dbContext.Images.AddTestAsset(assetId);
        await dbContext.SaveChangesAsync();

        var json = $$"""
                     {
                       "member": [{
                         "id": "adj-get-test",
                         "asset": "{{assetId}}",
                         "@type": "Image",
                         "mediaType": "image/jpeg",
                         "iiifLink": "seeAlso",
                         "externalId": "https://example.com/adj"
                       }]
                     }
                     """;

        var postResponse = await httpClient.AsCustomer(assetId.Customer)
            .PostAsync($"/customers/{assetId.Customer}/adjunctQueue",
                new StringContent(json, Encoding.UTF8, "application/json"));
        postResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var createdBatch = await postResponse.ReadAsHydraResponseAsync<AdjunctBatch>();
        var batchId = ParseBatchId(createdBatch);

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .GetAsync($"/customers/{assetId.Customer}/adjunctQueue/batches/{batchId}");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var batch = await response.ReadAsHydraResponseAsync<AdjunctBatch>();
        batch.Count.Should().Be(createdBatch.Count);
        batch.Completed.Should().Be(createdBatch.Completed);
        batch.Errors.Should().Be(createdBatch.Errors);
        batch.Finished.Should().BeCloseTo(createdBatch.Finished.Value, TimeSpan.FromSeconds(2));
        ParseBatchId(batch).Should().Be(batchId);
    }

    [Fact]
    public async Task GetBatchCurrentAdjuncts_Returns404_WhenBatchNotFound()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .GetAsync($"/customers/{assetId.Customer}/adjunctQueue/batches/999999/current");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetBatchCurrentAdjuncts_Returns404_WhenBatchBelongsToDifferentCustomer()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var otherCustomerBatch = new DLCS.Model.Assets.AdjunctBatch
        {
            Customer = assetId.Customer + 1,
            Submitted = DateTime.UtcNow,
            Count = 0,
            Completed = 0,
            Errors = 0
        };
        dbContext.AdjunctBatches.Add(otherCustomerBatch);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .GetAsync($"/customers/{assetId.Customer}/adjunctQueue/batches/{otherCustomerBatch.Id}/current");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetBatchCurrentAdjuncts_Returns200_WithAdjuncts()
    {
        // Arrange
        var assetIdOne = AssetIdGenerator.GetAssetId(assetPostfix: "1");
        var assetIdTwo = AssetIdGenerator.GetAssetId(assetPostfix: "2");

        var batch = new DLCS.Model.Assets.AdjunctBatch
        {
            Customer = assetIdOne.Customer, Submitted = DateTime.UtcNow, Count = 2, Completed = 2, Errors = 0
        };
        dbContext.AdjunctBatches.Add(batch);
        await dbContext.SaveChangesAsync();

        await dbContext.Images.AddTestAsset(assetIdOne).WithTestAdjunct("adj-1", batch: batch.Id);
        await dbContext.Images.AddTestAsset(assetIdTwo).WithTestAdjunct("adj-2", batch: batch.Id);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.AsCustomer(assetIdOne.Customer)
            .GetAsync($"/customers/{assetIdOne.Customer}/adjunctQueue/batches/{batch.Id}/current");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var adjuncts = await response.ReadAsHydraResponseAsync<HydraCollection<DLCS.HydraModel.Adjunct>>();
        adjuncts.TotalItems.Should().Be(2);
        adjuncts.Members.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetBatchCurrentAdjuncts_Returns200_SupportsPaging()
    {
        // Arrange
        var assetIdOne = AssetIdGenerator.GetAssetId(assetPostfix: "1");
        var assetIdTwo = AssetIdGenerator.GetAssetId(assetPostfix: "2");
        var assetIdThree = AssetIdGenerator.GetAssetId(assetPostfix: "3");

        var batch = new DLCS.Model.Assets.AdjunctBatch
        {
            Customer = assetIdOne.Customer, Submitted = DateTime.UtcNow, Count = 3, Completed = 3, Errors = 0
        };
        dbContext.AdjunctBatches.Add(batch);
        await dbContext.SaveChangesAsync();

        await dbContext.Images.AddTestAsset(assetIdOne).WithTestAdjunct("adj-1", batch: batch.Id);
        await dbContext.Images.AddTestAsset(assetIdTwo).WithTestAdjunct("adj-2", batch: batch.Id);
        await dbContext.Images.AddTestAsset(assetIdThree).WithTestAdjunct("adj-3", batch: batch.Id);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.AsCustomer(assetIdOne.Customer)
            .GetAsync($"/customers/{assetIdOne.Customer}/adjunctQueue/batches/{batch.Id}/current?pageSize=2&page=2");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var adjuncts = await response.ReadAsHydraResponseAsync<HydraCollection<DLCS.HydraModel.Adjunct>>();
        adjuncts.TotalItems.Should().Be(3);
        adjuncts.Members.Should().HaveCount(1);
    }

    [Fact]
    public async Task GetBatchCurrentAdjuncts_Returns200_OrdersByCreatedDescending()
    {
        // Arrange
        var assetIdOne = AssetIdGenerator.GetAssetId(assetPostfix: "1");
        var assetIdTwo = AssetIdGenerator.GetAssetId(assetPostfix: "2");

        var batch = new DLCS.Model.Assets.AdjunctBatch
        {
            Customer = assetIdOne.Customer, Submitted = DateTime.UtcNow, Count = 2, Completed = 2, Errors = 0
        };
        dbContext.AdjunctBatches.Add(batch);
        await dbContext.SaveChangesAsync();

        var earlier = DateTime.UtcNow.AddMinutes(-10);
        var later = DateTime.UtcNow;
        await dbContext.Images.AddTestAsset(assetIdOne).WithTestAdjunct("adj-early", batch: batch.Id, created: earlier);
        await dbContext.Images.AddTestAsset(assetIdTwo).WithTestAdjunct("adj-late", batch: batch.Id, created: later);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.AsCustomer(assetIdOne.Customer)
            .GetAsync($"/customers/{assetIdOne.Customer}/adjunctQueue/batches/{batch.Id}/current?orderByDescending=created");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var adjuncts = await response.ReadAsHydraResponseAsync<HydraCollection<DLCS.HydraModel.Adjunct>>();
        adjuncts.Members.Should().HaveCount(2);
        adjuncts.Members![0].Id.Should().EndWith("/adj-late");
        adjuncts.Members![1].Id.Should().EndWith("/adj-early");
    }

    [Fact]
    public async Task GetBatchCurrentAdjuncts_Returns200_OrdersByCreatedDescending_WhenUnknownOrderByField()
    {
        // Arrange
        var assetIdOne = AssetIdGenerator.GetAssetId(assetPostfix: "1");
        var assetIdTwo = AssetIdGenerator.GetAssetId(assetPostfix: "2");

        var batch = new DLCS.Model.Assets.AdjunctBatch
        {
            Customer = assetIdOne.Customer, Submitted = DateTime.UtcNow, Count = 2, Completed = 2, Errors = 0
        };
        dbContext.AdjunctBatches.Add(batch);
        await dbContext.SaveChangesAsync();

        var earlier = DateTime.UtcNow.AddMinutes(-10);
        var later = DateTime.UtcNow;
        await dbContext.Images.AddTestAsset(assetIdOne).WithTestAdjunct("adj-early", batch: batch.Id, created: earlier);
        await dbContext.Images.AddTestAsset(assetIdTwo).WithTestAdjunct("adj-late", batch: batch.Id, created: later);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.AsCustomer(assetIdOne.Customer)
            .GetAsync($"/customers/{assetIdOne.Customer}/adjunctQueue/batches/{batch.Id}/current?orderByDescending=notAllowed");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var adjuncts = await response.ReadAsHydraResponseAsync<HydraCollection<DLCS.HydraModel.Adjunct>>();
        adjuncts.Members.Should().HaveCount(2);
        adjuncts.Members![0].Id.Should().EndWith("/adj-late");
        adjuncts.Members![1].Id.Should().EndWith("/adj-early");
    }

    [Fact]
    public async Task GetBatchAdjuncts_Returns404_WhenBatchNotFound()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .GetAsync($"/customers/{assetId.Customer}/adjunctQueue/batches/999999/adjuncts");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetBatchAdjuncts_Returns404_WhenBatchBelongsToDifferentCustomer()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        var otherCustomerBatch = new DLCS.Model.Assets.AdjunctBatch
        {
            Customer = assetId.Customer + 1,
            Submitted = DateTime.UtcNow,
            Count = 0,
            Completed = 0,
            Errors = 0
        };
        dbContext.AdjunctBatches.Add(otherCustomerBatch);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .GetAsync($"/customers/{assetId.Customer}/adjunctQueue/batches/{otherCustomerBatch.Id}/adjuncts");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetBatchAdjuncts_Returns200_WithAdjuncts()
    {
        // Arrange
        var assetIdOne = AssetIdGenerator.GetAssetId(assetPostfix: "1");
        var assetIdTwo = AssetIdGenerator.GetAssetId(assetPostfix: "2");

        var batch = new DLCS.Model.Assets.AdjunctBatch
        {
            Customer = assetIdOne.Customer, Submitted = DateTime.UtcNow, Count = 2, Completed = 2, Errors = 0
        };
        dbContext.AdjunctBatches.Add(batch);
        await dbContext.SaveChangesAsync();

        await dbContext.Images.AddTestAsset(assetIdOne).WithTestAdjunct("adj-1");
        await dbContext.Images.AddTestAsset(assetIdTwo).WithTestAdjunct("adj-2");
        await dbContext.SaveChangesAsync();

        batch.AddAdjunctBatchAdjunct("adj-1", assetIdOne).AddAdjunctBatchAdjunct("adj-2", assetIdTwo);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.AsCustomer(assetIdOne.Customer)
            .GetAsync($"/customers/{assetIdOne.Customer}/adjunctQueue/batches/{batch.Id}/adjuncts");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var adjuncts = await response.ReadAsHydraResponseAsync<HydraCollection<DLCS.HydraModel.Adjunct>>();
        adjuncts.TotalItems.Should().Be(2);
        adjuncts.Members.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetBatchAdjuncts_Returns200_SupportsPaging()
    {
        // Arrange
        var assetIdOne = AssetIdGenerator.GetAssetId(assetPostfix: "1");
        var assetIdTwo = AssetIdGenerator.GetAssetId(assetPostfix: "2");
        var assetIdThree = AssetIdGenerator.GetAssetId(assetPostfix: "3");

        var batch = new DLCS.Model.Assets.AdjunctBatch
        {
            Customer = assetIdOne.Customer, Submitted = DateTime.UtcNow, Count = 3, Completed = 3, Errors = 0
        };
        dbContext.AdjunctBatches.Add(batch);
        await dbContext.SaveChangesAsync();

        await dbContext.Images.AddTestAsset(assetIdOne).WithTestAdjunct("adj-1");
        await dbContext.Images.AddTestAsset(assetIdTwo).WithTestAdjunct("adj-2");
        await dbContext.Images.AddTestAsset(assetIdThree).WithTestAdjunct("adj-3");
        await dbContext.SaveChangesAsync();

        batch.AddAdjunctBatchAdjunct("adj-1", assetIdOne)
            .AddAdjunctBatchAdjunct("adj-2", assetIdTwo)
            .AddAdjunctBatchAdjunct("adj-3", assetIdThree);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.AsCustomer(assetIdOne.Customer)
            .GetAsync($"/customers/{assetIdOne.Customer}/adjunctQueue/batches/{batch.Id}/adjuncts?pageSize=2&page=2");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var adjuncts = await response.ReadAsHydraResponseAsync<HydraCollection<DLCS.HydraModel.Adjunct>>();
        adjuncts.TotalItems.Should().Be(3);
        adjuncts.Members.Should().HaveCount(1);
    }

    [Fact]
    public async Task GetBatchAdjuncts_Returns200_ExcludesReassignedAdjunct_ButAdjunctsEndpointIncludesIt()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        await dbContext.Images.AddTestAsset(assetId);
        await dbContext.SaveChangesAsync();

        var jsonBatchOne = $$"""
                     {
                       "member": [{
                         "id": "adj-reassign",
                         "asset": "{{assetId}}",
                         "@type": "Image",
                         "mediaType": "image/jpeg",
                         "iiifLink": "seeAlso",
                         "externalId": "https://example.com/one.jpg"
                       }]
                     }
                     """;
        var responseBatchOne = await httpClient.AsCustomer(assetId.Customer)
            .PostAsync($"/customers/{assetId.Customer}/adjunctQueue",
                new StringContent(jsonBatchOne, Encoding.UTF8, "application/json"));
        responseBatchOne.StatusCode.Should().Be(HttpStatusCode.Created);
        var batchOneId = ParseBatchId(await responseBatchOne.ReadAsHydraResponseAsync<AdjunctBatch>());

        var jsonBatchTwo = $$"""
                     {
                       "member": [{
                         "id": "adj-reassign",
                         "asset": "{{assetId}}",
                         "@type": "Image",
                         "mediaType": "image/jpeg",
                         "iiifLink": "seeAlso",
                         "externalId": "https://example.com/two.jpg"
                       }]
                     }
                     """;
        var responseBatchTwo = await httpClient.AsCustomer(assetId.Customer)
            .PostAsync($"/customers/{assetId.Customer}/adjunctQueue",
                new StringContent(jsonBatchTwo, Encoding.UTF8, "application/json"));
        responseBatchTwo.StatusCode.Should().Be(HttpStatusCode.Created);
        var batchTwoId = ParseBatchId(await responseBatchTwo.ReadAsHydraResponseAsync<AdjunctBatch>());

        // Act & Assert
        var currentInBatchOne = await (await httpClient.AsCustomer(assetId.Customer)
                .GetAsync($"/customers/{assetId.Customer}/adjunctQueue/batches/{batchOneId}/current"))
            .ReadAsHydraResponseAsync<HydraCollection<DLCS.HydraModel.Adjunct>>();
        currentInBatchOne.TotalItems.Should().Be(0, "adjunct has since been reassigned to another batch");

        var adjunctsInBatchOne = await (await httpClient.AsCustomer(assetId.Customer)
                .GetAsync($"/customers/{assetId.Customer}/adjunctQueue/batches/{batchOneId}/adjuncts"))
            .ReadAsHydraResponseAsync<HydraCollection<DLCS.HydraModel.Adjunct>>();
        adjunctsInBatchOne.TotalItems.Should().Be(1, "historical record of batch membership is retained");

        var currentInBatchTwo = await (await httpClient.AsCustomer(assetId.Customer)
                .GetAsync($"/customers/{assetId.Customer}/adjunctQueue/batches/{batchTwoId}/current"))
            .ReadAsHydraResponseAsync<HydraCollection<DLCS.HydraModel.Adjunct>>();
        currentInBatchTwo.TotalItems.Should().Be(1);

        var adjunctsInBatchTwo = await (await httpClient.AsCustomer(assetId.Customer)
                .GetAsync($"/customers/{assetId.Customer}/adjunctQueue/batches/{batchTwoId}/adjuncts"))
            .ReadAsHydraResponseAsync<HydraCollection<DLCS.HydraModel.Adjunct>>();
        adjunctsInBatchTwo.TotalItems.Should().Be(1);
    }

    [Fact]
    public async Task GetBatchAdjuncts_Returns200_ExcludesDeletedAdjunct()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        await dbContext.Images.AddTestAsset(assetId);
        await dbContext.SaveChangesAsync();

        var json = $$"""
                     {
                       "member": [{
                         "id": "adj-deleted",
                         "asset": "{{assetId}}",
                         "@type": "Image",
                         "mediaType": "image/jpeg",
                         "iiifLink": "seeAlso",
                         "externalId": "https://example.com/deleted.jpg"
                       }]
                     }
                     """;
        var postResponse = await httpClient.AsCustomer(assetId.Customer)
            .PostAsync($"/customers/{assetId.Customer}/adjunctQueue",
                new StringContent(json, Encoding.UTF8, "application/json"));
        postResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var batchId = ParseBatchId(await postResponse.ReadAsHydraResponseAsync<AdjunctBatch>());

        var adjunct = await dbContext.Adjuncts.SingleAsync(a => a.AssetId == assetId && a.Id == "adj-deleted");
        dbContext.Adjuncts.Remove(adjunct);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .GetAsync($"/customers/{assetId.Customer}/adjunctQueue/batches/{batchId}/adjuncts");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var adjuncts = await response.ReadAsHydraResponseAsync<HydraCollection<DLCS.HydraModel.Adjunct>>();
        adjuncts.TotalItems.Should().Be(0);
    }

    /// <summary>
    /// Get the batch Id from the JSON-LD @id URL, e.g. ".../adjunctQueue/batches/42" → 42.
    /// ModelId is [JsonIgnore] so cannot be read directly from the deserialized response.
    /// </summary>
    private static int ParseBatchId(AdjunctBatch batch)
        => batch.GetLastPathElementAsInt()!.Value;

    [Fact]
    public async Task PostAdjunctBatch_Returns201_ForAdjunctWithoutContentSource()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        await dbContext.Images.AddTestAsset(assetId);
        await dbContext.SaveChangesAsync();

        var json = $$"""
                     {
                       "member": [{
                         "id": "adj-no-content",
                         "asset": "{{assetId}}",
                         "@type": "Image",
                         "mediaType": "image/jpeg",
                         "iiifLink": "seeAlso"
                       }]
                     }
                     """;

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .PostAsync($"/customers/{assetId.Customer}/adjunctQueue",
                new StringContent(json, Encoding.UTF8, "application/json"));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = await response.ReadAsHydraResponseAsync<AdjunctBatch>();
        batch.Count.Should().Be(1);
        batch.Completed.Should().Be(1, "nothing to ingest so completes immediately");
        batch.Finished.Should().NotBeNull("batch processing is complete, even though adjunct content is to come");

        var dbAdjunct = await dbContext.Adjuncts.AsNoTracking()
            .SingleAsync(a => a.AssetId == assetId && a.Id == "adj-no-content");
        dbAdjunct.Origin.Should().BeNull();
        dbAdjunct.ExternalId.Should().BeNull();
        dbAdjunct.Finished.Should().BeNull("content is to be supplied in a later step");

        A.CallTo(() => IngestNotificationSender.SendIngestAdjunctRequest(
                A<IReadOnlyList<DLCS.Model.Assets.Adjunct>>.That.Matches(a => a.Any(adj => adj.AssetId == assetId)),
                A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task PostAdjunctBatch_Returns201_AddingContentSource_WhenExistingHasNone()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct("adj-existing", withoutContentSource: true);
        await dbContext.SaveChangesAsync();

        var json = $$"""
                     {
                       "member": [{
                         "id": "adj-existing",
                         "asset": "{{assetId}}",
                         "@type": "Image",
                         "mediaType": "image/jpeg",
                         "iiifLink": "seeAlso",
                         "externalId": "https://example.com/new.jpg"
                       }]
                     }
                     """;

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .PostAsync($"/customers/{assetId.Customer}/adjunctQueue",
                new StringContent(json, Encoding.UTF8, "application/json"));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var dbAdjunct = await dbContext.Adjuncts.AsNoTracking()
            .SingleAsync(a => a.AssetId == assetId && a.Id == "adj-existing");
        dbAdjunct.ExternalId.Should().Be(new Uri("https://example.com/new.jpg"));
    }

    [Fact]
    public async Task PostAdjunctBatch_Returns400_WhenRemovingContentSource()
    {
        // Arrange
        var assetId = AssetIdGenerator.GetAssetId();
        await dbContext.Images.AddTestAsset(assetId)
            .WithTestAdjunct("adj-existing", externalId: "https://example.com/old.jpg")
            .WithTestAdjunct("adj-other", withoutContentSource: true);
        await dbContext.SaveChangesAsync();

        var json = $$"""
                     {
                       "member": [{
                         "id": "adj-existing",
                         "asset": "{{assetId}}",
                         "@type": "Image",
                         "mediaType": "image/png",
                         "iiifLink": "seeAlso"
                       },
                       {
                         "id": "adj-other",
                         "asset": "{{assetId}}",
                         "@type": "Image",
                         "mediaType": "image/png",
                         "iiifLink": "seeAlso",
                         "externalId": "https://example.com/other.jpg"
                       }]
                     }
                     """;

        // Act
        var response = await httpClient.AsCustomer(assetId.Customer)
            .PostAsync($"/customers/{assetId.Customer}/adjunctQueue",
                new StringContent(json, Encoding.UTF8, "application/json"));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = await response.ReadAsJsonAsync<Error>(ensureSuccess: false);
        error.Detail.Should().Contain("adj-existing").And.NotContain("adj-other");

        var dbAdjuncts = await dbContext.Adjuncts.AsNoTracking()
            .Where(a => a.AssetId == assetId)
            .ToDictionaryAsync(a => a.Id);
        dbAdjuncts["adj-existing"].ExternalId.Should().Be(new Uri("https://example.com/old.jpg"));
        dbAdjuncts["adj-existing"].Batch.Should().BeNull("no batch created");
        dbAdjuncts["adj-other"].ExternalId.Should().BeNull("whole batch rejected");
    }
}
