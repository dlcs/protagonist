using System;
using System.Net;
using System.Threading.Tasks;
using DLCS.Core.Exceptions;
using DLCS.Model.PathElements;
using DLCS.Web.Requests.AssetDelivery;
using FakeItEasy;
using Microsoft.Extensions.Logging.Abstractions;

namespace DLCS.Web.Tests.Requests.AssetDelivery;

public class AssetDeliveryPathParserTests
{
    private readonly IPathCustomerRepository pathCustomerRepository;
    private readonly AssetDeliveryPathParser sut;

    public AssetDeliveryPathParserTests()
    {
        pathCustomerRepository = A.Fake<IPathCustomerRepository>();
        sut = new AssetDeliveryPathParser(pathCustomerRepository, new NullLogger<AssetDeliveryPathParser>());
    }

    [Fact]
    public async Task Parse_ImageRequest_WithCustomerId_ReturnsCorrectRequest()
    {
        // Arrange
        const string path = "/thumbs/99/1/the-astronaut";
        var customer = new CustomerPathElement(99, "Test-Customer");
        A.CallTo(() => pathCustomerRepository.GetCustomerPathElement("99"))
            .Returns(customer);

        // Act
        var thumbnailRequest = await sut.Parse<ImageAssetDeliveryRequest>(path);
        
        // Assert
        thumbnailRequest.RoutePrefix.Should().Be("thumbs");
        thumbnailRequest.VersionedRoutePrefix.Should().Be("thumbs");
        thumbnailRequest.VersionPathValue.Should().BeNull();
        thumbnailRequest.CustomerPathValue.Should().Be("99");
        thumbnailRequest.Customer.Should().Be(customer);
        thumbnailRequest.BasePath.Should().Be("/thumbs/99/1/");
        thumbnailRequest.Space.Should().Be(1);
        thumbnailRequest.AssetPath.Should().Be("the-astronaut");
        thumbnailRequest.AssetId.Should().Be("the-astronaut");
    }
    
    [Theory]
    [InlineData("/thumbs/99/1/the-astronaut?foo=bar")]
    [InlineData("/thumbs/99/1/the-astronaut?foo=bar&baz=qux")]
    [InlineData("/thumbs/99/1/the-astronaut#test")]
    [InlineData("/thumbs/99/1/the-astronaut#test?foo=bar")]
    [InlineData("/thumbs/99/1/the-astronaut?foo=bar#test")]
    public async Task Parse_ImageRequest_WithAdditionalParams_ReturnsCorrectRequest(string path)
    {
        // Arrange
        var customer = new CustomerPathElement(99, "Test-Customer");
        A.CallTo(() => pathCustomerRepository.GetCustomerPathElement("99"))
            .Returns(customer);

        // Act
        var thumbnailRequest = await sut.Parse<ImageAssetDeliveryRequest>(path);
        
        // Assert
        thumbnailRequest.RoutePrefix.Should().Be("thumbs");
        thumbnailRequest.VersionedRoutePrefix.Should().Be("thumbs");
        thumbnailRequest.VersionPathValue.Should().BeNull();
        thumbnailRequest.CustomerPathValue.Should().Be("99");
        thumbnailRequest.Customer.Should().Be(customer);
        thumbnailRequest.BasePath.Should().Be("/thumbs/99/1/");
        thumbnailRequest.Space.Should().Be(1);
        thumbnailRequest.AssetPath.Should().Be("the-astronaut");
        thumbnailRequest.AssetId.Should().Be("the-astronaut");
    }

    [Fact]
    public async Task Parse_ImageRequest_WithCustomerName_ReturnsCorrectRequest()
    {
        // Arrange
        const string path = "/thumbs/test-customer/1/the-astronaut";
        var customer = new CustomerPathElement(99, "test-customer");
        A.CallTo(() => pathCustomerRepository.GetCustomerPathElement("test-customer"))
            .Returns(customer);

        // Act
        var thumbnailRequest = await sut.Parse<ImageAssetDeliveryRequest>(path);

        // Assert
        thumbnailRequest.RoutePrefix.Should().Be("thumbs");
        thumbnailRequest.VersionedRoutePrefix.Should().Be("thumbs");
        thumbnailRequest.VersionPathValue.Should().BeNull();
        thumbnailRequest.CustomerPathValue.Should().Be("test-customer");
        thumbnailRequest.Customer.Should().Be(customer);
        thumbnailRequest.BasePath.Should().Be("/thumbs/test-customer/1/");
        thumbnailRequest.Space.Should().Be(1);
        thumbnailRequest.AssetPath.Should().Be("the-astronaut");
        thumbnailRequest.AssetId.Should().Be("the-astronaut");
    }
    
    [Fact]
    public async Task Parse_ImageRequest_WithCustomerName_FullParse()
    {
        // Arrange
        const string path = "/iiif-img/test-customer/1/the-astronaut/full/!800,400/0/default.jpg";
        var customer = new CustomerPathElement(99, "test-customer");
        A.CallTo(() => pathCustomerRepository.GetCustomerPathElement("test-customer"))
            .Returns(customer);

        // Act
        var imageRequest = await sut.Parse<ImageAssetDeliveryRequest>(path);

        // Assert
        imageRequest.RoutePrefix.Should().Be("iiif-img");
        imageRequest.VersionedRoutePrefix.Should().Be("iiif-img");
        imageRequest.VersionPathValue.Should().BeNull();
        imageRequest.CustomerPathValue.Should().Be("test-customer");
        imageRequest.Customer.Should().Be(customer);
        imageRequest.BasePath.Should().Be("/iiif-img/test-customer/1/");
        imageRequest.Space.Should().Be(1);
        imageRequest.AssetPath.Should().Be("the-astronaut/full/!800,400/0/default.jpg");
        imageRequest.AssetId.Should().Be("the-astronaut");
        imageRequest.IIIFImageRequest.ImageRequestPath.Should().Be("/full/!800,400/0/default.jpg");
    }

    [Fact]
    public async Task Parse_ImageRequest_HandlesEscapedUrl()
    {
        // Arrange
        const string path = "/iiif-img/test-customer/1/the-astronaut/full/%5E!800,400/0/default.jpg";
        var customer = new CustomerPathElement(99, "test-customer");
        A.CallTo(() => pathCustomerRepository.GetCustomerPathElement("test-customer"))
            .Returns(customer);

        // Act
        var imageRequest = await sut.Parse<ImageAssetDeliveryRequest>(path);

        // Assert
        imageRequest.RoutePrefix.Should().Be("iiif-img");
        imageRequest.VersionedRoutePrefix.Should().Be("iiif-img");
        imageRequest.VersionPathValue.Should().BeNull();
        imageRequest.CustomerPathValue.Should().Be("test-customer");
        imageRequest.Customer.Should().Be(customer);
        imageRequest.BasePath.Should().Be("/iiif-img/test-customer/1/");
        imageRequest.Space.Should().Be(1);
        imageRequest.AssetPath.Should().Be("the-astronaut/full/^!800,400/0/default.jpg");
        imageRequest.AssetId.Should().Be("the-astronaut");
        imageRequest.IIIFImageRequest.ImageRequestPath.Should().Be("/full/^!800,400/0/default.jpg");
    }
    
    [Fact]
    public async Task Parse_ImageRequest_WithCustomerNameStartingV_IsNotParsedAsVersioned()
    {
        // Arrange
        const string path = "/iiif-img/v33/1/the-astronaut/full/!800,400/0/default.jpg";
        var customer = new CustomerPathElement(99, "v33");
        A.CallTo(() => pathCustomerRepository.GetCustomerPathElement("v33"))
            .Returns(customer);

        // Act
        var imageRequest = await sut.Parse<ImageAssetDeliveryRequest>(path);

        // Assert
        imageRequest.RoutePrefix.Should().Be("iiif-img");
        imageRequest.VersionedRoutePrefix.Should().Be("iiif-img");
        imageRequest.VersionPathValue.Should().BeNull();
        imageRequest.CustomerPathValue.Should().Be("v33");
        imageRequest.Customer.Should().Be(customer);
        imageRequest.BasePath.Should().Be("/iiif-img/v33/1/");
        imageRequest.Space.Should().Be(1);
        imageRequest.AssetPath.Should().Be("the-astronaut/full/!800,400/0/default.jpg");
        imageRequest.AssetId.Should().Be("the-astronaut");
        imageRequest.IIIFImageRequest.ImageRequestPath.Should().Be("/full/!800,400/0/default.jpg");
    }
    
    [Theory]
    [InlineData("test-customer")]
    [InlineData("99")]
    public async Task Parse_ImageRequest_SetsNormalisedPath(string customerPathValue)
    {
        // Arrange
        var path = $"/iiif-img/{customerPathValue}/1/the-astronaut/full/!800,400/0/default.jpg";
        var customer = new CustomerPathElement(99, "test-customer");
        A.CallTo(() => pathCustomerRepository.GetCustomerPathElement(A<string>._)).Returns(customer);

        // Act
        var imageRequest = await sut.Parse<ImageAssetDeliveryRequest>(path);

        // Assert
        imageRequest.RoutePrefix.Should().Be("iiif-img");
        imageRequest.VersionedRoutePrefix.Should().Be("iiif-img");
        imageRequest.VersionPathValue.Should().BeNull();
        imageRequest.CustomerPathValue.Should().Be(customerPathValue);
        imageRequest.Customer.Should().Be(customer);
        imageRequest.BasePath.Should().Be($"/iiif-img/{customerPathValue}/1/");
        imageRequest.Space.Should().Be(1);
        imageRequest.AssetPath.Should().Be("the-astronaut/full/!800,400/0/default.jpg");
        imageRequest.AssetId.Should().Be("the-astronaut");
        imageRequest.IIIFImageRequest.ImageRequestPath.Should().Be("/full/!800,400/0/default.jpg");
        imageRequest.NormalisedBasePath.Should().Be("/iiif-img/99/1/");
        imageRequest.NormalisedFullPath.Should().Be("/iiif-img/99/1/the-astronaut/full/!800,400/0/default.jpg");
    }
    
    [Theory]
    [InlineData("v2", "test-customer")]
    [InlineData("v3", "99")]
    public async Task Parse_VersionedImageRequest_SetsNormalisedPath(string version, string customerPathValue)
    {
        // Arrange
        var path = $"/iiif-img/{version}/{customerPathValue}/1/the-astronaut/full/!800,400/0/default.jpg";
        var customer = new CustomerPathElement(99, "test-customer");
        A.CallTo(() => pathCustomerRepository.GetCustomerPathElement(A<string>._)).Returns(customer);

        // Act
        var imageRequest = await sut.Parse<ImageAssetDeliveryRequest>(path);

        // Assert
        imageRequest.RoutePrefix.Should().Be("iiif-img");
        imageRequest.VersionedRoutePrefix.Should().Be($"iiif-img/{version}");
        imageRequest.VersionPathValue.Should().Be($"{version}");
        imageRequest.CustomerPathValue.Should().Be(customerPathValue);
        imageRequest.Customer.Should().Be(customer);
        imageRequest.BasePath.Should().Be($"/iiif-img/{version}/{customerPathValue}/1/");
        imageRequest.Space.Should().Be(1);
        imageRequest.AssetPath.Should().Be("the-astronaut/full/!800,400/0/default.jpg");
        imageRequest.AssetId.Should().Be("the-astronaut");
        imageRequest.IIIFImageRequest.ImageRequestPath.Should().Be("/full/!800,400/0/default.jpg");
        imageRequest.NormalisedBasePath.Should().Be($"/iiif-img/{version}/99/1/");
        imageRequest.NormalisedFullPath.Should()
            .Be($"/iiif-img/{version}/99/1/the-astronaut/full/!800,400/0/default.jpg");
    }
    
    [Theory]
    [InlineData("/iiif-img/full/!800,400/0/default.jpg")]
    [InlineData("/iiif-img/customer-test/1,2,3/full/!800,400/0/default.jpg")]
    public async Task Parse_ImageRequest_ThrowsFormatException_IfBaseAssetPathInUnknownFormat(string path)
    {
        // Act
        Func<Task> action = () => sut.Parse<ImageAssetDeliveryRequest>(path);
        
        // Assert
        await action.Should().ThrowAsync<FormatException>();
    }
    
    [Theory]
    [InlineData("/iiif-img/test-customer/1/the-astronaut/max/0/default.jpg")]
    [InlineData("/iiif-av/test-customer/1/the-astronaut/full/full/max/max/0/default.mp3")]
    public async Task Parse_ImageRequest_ThrowsArgumentException_IfPathInUnknownFormat(string path)
    {
        // Act
        Func<Task> action = () => sut.Parse<ImageAssetDeliveryRequest>(path);
        
        // Assert
        await action.Should().ThrowAsync<ArgumentException>();
    }

    [Theory]
    [InlineData("/thumbs/99/1/the-astronaut_%04d.jp2/full/!800,400/0/default.jpg")] // unfilled printf placeholder
    [InlineData("/iiif-img/99/1/the-astronaut%0D%0Ax-foo:bar/full/!800,400/0/default.jpg")]
    [InlineData("/iiif-img/99/1/the-astronaut%00/full/!800,400/0/default.jpg")]
    [InlineData("/iiif-img/99/1/the-astronaut%7F/full/!800,400/0/default.jpg")]
    public async Task ParseForHttp_ImageRequest_ThrowsBadRequest_IfAssetIdContainsControlCharacters(string path)
    {
        // Arrange
        A.CallTo(() => pathCustomerRepository.GetCustomerPathElement("99"))
            .Returns(new CustomerPathElement(99, "Test-Customer"));

        // Act
        Func<Task> action = () => sut.ParseForHttp<ImageAssetDeliveryRequest>(path);

        // Assert
        (await action.Should().ThrowAsync<HttpException>()).Which.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ParseForHttp_AdjunctRequest_AllowsControlCharacters_InAdjunctId()
    {
        // Arrange - only the asset id is written to response headers. API doesn't prevent these in adjunct ids
        A.CallTo(() => pathCustomerRepository.GetCustomerPathElement("99"))
            .Returns(new CustomerPathElement(99, "Test-Customer"));

        // Act
        var request = await sut.ParseForHttp<AdjunctDeliveryRequest>("/adjuncts/99/1/the-astronaut/notes%091");

        // Assert
        request.AssetId.Should().Be("the-astronaut");
        request.AdjunctId.Should().Be("notes\t1");
    }

    [Theory]
    [InlineData("the%20astronaut", "the astronaut")]
    [InlineData("the-astronaut_%2504d.jp2", "the-astronaut_%04d.jp2")]
    [InlineData("%C3%A9toile", "\u00e9toile")]
    public async Task ParseForHttp_ImageRequest_AllowsEscapedCharacters_ThatAreNotControlCharacters(string escaped,
        string expected)
    {
        // Arrange
        A.CallTo(() => pathCustomerRepository.GetCustomerPathElement("99"))
            .Returns(new CustomerPathElement(99, "Test-Customer"));

        // Act
        var request =
            await sut.ParseForHttp<ImageAssetDeliveryRequest>($"/thumbs/99/1/{escaped}/full/!800,400/0/default.jpg");

        // Assert
        request.AssetId.Should().Be(expected);
    }

    [Theory]
    [InlineData("/iiif-img/99/1/the-astronaut/full/!800,/0/default.jpg")]
    [InlineData("/iiif-img/99/1/the-astronaut/full/!,800/0/default.jpg")]
    [InlineData("/iiif-img/99/1/the-astronaut/full/!800/0/default.jpg")]
    [InlineData("/iiif-img/99/1/the-astronaut/info.json/full/800,/0/default.jpg")]
    [InlineData("/thumbs/99/1/the-astronaut/full/!800,/0/default.jpg")]
    [InlineData("/thumbs/99/1/the-astronaut/info.json/full/800,/0/default.jpg")]
    public async Task ParseForHttp_ImageRequest_ThrowsBadRequest_IfImageRequestInvalid(string path)
    {
        // Arrange
        A.CallTo(() => pathCustomerRepository.GetCustomerPathElement("99"))
            .Returns(new CustomerPathElement(99, "Test-Customer"));

        // Act
        Func<Task> action = () => sut.ParseForHttp<ImageAssetDeliveryRequest>(path);

        // Assert
        (await action.Should().ThrowAsync<HttpException>()).Which.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Parse_TimeBasedRequest_WithCustomerName_FullParse()
    {
        // Arrange
        const string path = "/iiif-av/test-customer/1/the-astronaut/full/full/max/max/0/default.mp4";
        var customer = new CustomerPathElement(99, "test-customer");
        A.CallTo(() => pathCustomerRepository.GetCustomerPathElement("test-customer"))
            .Returns(customer);

        // Act
        var imageRequest = await sut.Parse<TimeBasedAssetDeliveryRequest>(path);

        // Assert
        imageRequest.RoutePrefix.Should().Be("iiif-av");
        imageRequest.VersionedRoutePrefix.Should().Be("iiif-av");
        imageRequest.VersionPathValue.Should().BeNull();
        imageRequest.CustomerPathValue.Should().Be("test-customer");
        imageRequest.Customer.Should().Be(customer);
        imageRequest.BasePath.Should().Be("/iiif-av/test-customer/1/");
        imageRequest.Space.Should().Be(1);
        imageRequest.AssetPath.Should().Be("the-astronaut/full/full/max/max/0/default.mp4");
        imageRequest.AssetId.Should().Be("the-astronaut");
        imageRequest.TimeBasedRequest.Should().Be("/full/full/max/max/0/default.mp4");
    }
    
    [Theory]
    [InlineData("test-customer")]
    [InlineData("99")]
    public async Task Parse_TimeBasedRequest_SetsNormalisedPath(string customerPathValue)
    {
        // Arrange
        var path = $"/iiif-av/{customerPathValue}/1/the-astronaut/full/full/max/max/0/default.mp4";
        var customer = new CustomerPathElement(99, "test-customer");
        A.CallTo(() => pathCustomerRepository.GetCustomerPathElement(A<string>._)).Returns(customer);

        // Act
        var imageRequest = await sut.Parse<TimeBasedAssetDeliveryRequest>(path);

        // Assert
        imageRequest.RoutePrefix.Should().Be("iiif-av");
        imageRequest.VersionedRoutePrefix.Should().Be("iiif-av");
        imageRequest.VersionPathValue.Should().BeNull();
        imageRequest.CustomerPathValue.Should().Be(customerPathValue);
        imageRequest.Customer.Should().Be(customer);
        imageRequest.BasePath.Should().Be($"/iiif-av/{customerPathValue}/1/");
        imageRequest.Space.Should().Be(1);
        imageRequest.AssetPath.Should().Be("the-astronaut/full/full/max/max/0/default.mp4");
        imageRequest.AssetId.Should().Be("the-astronaut");
        imageRequest.TimeBasedRequest.Should().Be("/full/full/max/max/0/default.mp4");
        imageRequest.NormalisedBasePath.Should().Be("/iiif-av/99/1/");
        imageRequest.NormalisedFullPath.Should().Be("/iiif-av/99/1/the-astronaut/full/full/max/max/0/default.mp4");
    }

    [Fact]
    public async Task Parse_FileRequest_Parse()
    {
        // Arrange
        const string path = "/file/test-customer/1/the-astronaut";
        var customer = new CustomerPathElement(99, "test-customer");
        A.CallTo(() => pathCustomerRepository.GetCustomerPathElement("test-customer"))
            .Returns(customer);

        // Act
        var imageRequest = await sut.Parse<FileAssetDeliveryRequest>(path);

        // Assert
        imageRequest.RoutePrefix.Should().Be("file");
        imageRequest.VersionedRoutePrefix.Should().Be("file");
        imageRequest.VersionPathValue.Should().BeNull();
        imageRequest.CustomerPathValue.Should().Be("test-customer");
        imageRequest.Customer.Should().Be(customer);
        imageRequest.BasePath.Should().Be("/file/test-customer/1/");
        imageRequest.Space.Should().Be(1);
        imageRequest.AssetPath.Should().Be("the-astronaut");
        imageRequest.AssetId.Should().Be("the-astronaut");
    }
    
    [Theory]
    [InlineData("test-customer")]
    [InlineData("99")]
    public async Task Parse_FileRequest_SetsNormalisedPath(string customerPathValue)
    {
        // Arrange
        var path = $"/file/{customerPathValue}/1/the-astronaut";
        var customer = new CustomerPathElement(99, "test-customer");
        A.CallTo(() => pathCustomerRepository.GetCustomerPathElement(A<string>._)).Returns(customer);

        // Act
        var imageRequest = await sut.Parse<FileAssetDeliveryRequest>(path);

        // Assert
        imageRequest.RoutePrefix.Should().Be("file");
        imageRequest.VersionedRoutePrefix.Should().Be("file");
        imageRequest.VersionPathValue.Should().BeNull();
        imageRequest.CustomerPathValue.Should().Be(customerPathValue);
        imageRequest.Customer.Should().Be(customer);
        imageRequest.BasePath.Should().Be($"/file/{customerPathValue}/1/");
        imageRequest.Space.Should().Be(1);
        imageRequest.AssetPath.Should().Be("the-astronaut");
        imageRequest.AssetId.Should().Be("the-astronaut");
        imageRequest.NormalisedBasePath.Should().Be("/file/99/1/");
        imageRequest.NormalisedFullPath.Should().Be("/file/99/1/the-astronaut");
    }
}