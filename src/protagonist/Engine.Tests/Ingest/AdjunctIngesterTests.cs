using DLCS.AWS.Configuration;
using DLCS.Core.Types;
using DLCS.Model.Assets;
using DLCS.Model.Customers;
using DLCS.Model.Messaging;
using DLCS.Model.Storage;
using Engine.Data;
using Engine.Ingest;
using FakeItEasy;
using Microsoft.Extensions.Logging.Abstractions;

namespace Engine.Tests.Ingest;

public class AdjunctIngesterTests
{
    private readonly ICustomerOriginStrategyRepository customerOriginStrategyRepository;
    private readonly IEngineAssetRepository engineAssetRepository;
    private readonly IAdjunctIngesterWorker worker;
    private readonly AdjunctIngester sut;

    public AdjunctIngesterTests()
    {
        customerOriginStrategyRepository = A.Fake<ICustomerOriginStrategyRepository>();
        engineAssetRepository = A.Fake<IEngineAssetRepository>();
        A.CallTo(() => engineAssetRepository.UpdateIngestedDeliverable(A<IDeliverable>._, A<ImageLocation?>._,
                A<ImageStorage?>._, A<bool>._, A<CancellationToken>._))
            .Returns(true);
        worker = A.Fake<IAdjunctIngesterWorker>();
        A.CallTo(() => worker.Ingest(A<AdjunctIngestionContext>._, A<CustomerOriginStrategy>._,
                A<CancellationToken>._))
            .Returns(IngestResultStatus.Success);

        var workerBuilder = A.Fake<IWorkerBuilder>();
        A.CallTo(() => workerBuilder.GetWorkers(A<Adjunct>._)).Returns([worker]);

        var assetSizeCheck = A.Fake<IAssetIngestorSizeCheck>();
        A.CallTo(() => assetSizeCheck.CustomerHasNoStorageCheck(A<int>._)).Returns(true);

        var executor = new IngestExecutor(workerBuilder, engineAssetRepository, assetSizeCheck,
            A.Fake<IStorageRepository>(), new NullLogger<IngestExecutor>());

        sut = new AdjunctIngester(customerOriginStrategyRepository, A.Fake<ICustomerAwsContext>(), executor,
            engineAssetRepository, new NullLogger<AdjunctIngester>());
    }

    [Fact]
    public async Task Ingest_UploadedContent_UsesOptimisedS3Strategy_WithoutLookup()
    {
        // Arrange
        var adjunct = GivenAdjunct(origin: null, uploadedContent: "https://origin.s3.eu-west-1.amazonaws.com/1/2/asset/adjuncts/adjunct");

        // Act
        var result = await sut.Ingest(new IngestAdjunctRequest(adjunct.Id, adjunct.AssetId, DateTime.UtcNow, null));

        // Assert
        result.Status.Should().Be(IngestResultStatus.Success);
        A.CallTo(() => worker.Ingest(A<AdjunctIngestionContext>._,
                A<CustomerOriginStrategy>.That.Matches(cos =>
                    cos.Optimised && cos.Strategy == OriginStrategyType.S3Ambient && cos.Customer == 1),
                A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
        A.CallTo(() => customerOriginStrategyRepository.GetCustomerOriginStrategy(A<IDeliverable>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task Ingest_Origin_UsesMatchingStrategy()
    {
        // Arrange
        var adjunct = GivenAdjunct(origin: "https://example.org/adjunct.txt", uploadedContent: null);
        var matching = new CustomerOriginStrategy { Id = "matching", Strategy = OriginStrategyType.Default };
        A.CallTo(() => customerOriginStrategyRepository.GetCustomerOriginStrategy(adjunct)).Returns(matching);

        // Act
        await sut.Ingest(new IngestAdjunctRequest(adjunct.Id, adjunct.AssetId, DateTime.UtcNow, null));

        // Assert
        A.CallTo(() => worker.Ingest(A<AdjunctIngestionContext>._, matching, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    private Adjunct GivenAdjunct(string? origin, string? uploadedContent)
    {
        var assetId = new AssetId(1, 2, "asset");
        var adjunct = new Adjunct
        {
            Id = "adjunct", AssetId = assetId, Origin = origin, UploadedContent = uploadedContent,
            IIIFLink = IIIFLinkType.SeeAlso, MediaType = "text/plain", Type = "Text",
            Asset = new Asset { Id = assetId, Customer = 1, Space = 2 }
        };
        A.CallTo(() => engineAssetRepository.GetAdjunct(adjunct.Id, assetId, null, A<CancellationToken>._))
            .Returns(adjunct);
        return adjunct;
    }
}
