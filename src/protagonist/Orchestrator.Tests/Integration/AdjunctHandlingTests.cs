using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using DLCS.Core.Collections;
using DLCS.Core.Types;
using DLCS.Model.Assets;
using DLCS.Model.Policies;
using DLCS.Repository;
using DLCS.Web.Auth;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orchestrator.Settings;
using Orchestrator.Tests.Integration.Infrastructure;
using Stubbery;
using Test.Helpers.Data;
using Test.Helpers.Integration;
using Yarp.ReverseProxy.Forwarder;

namespace Orchestrator.Tests.Integration;

/// <summary>
/// Tests of all /adjuncts/ requests
/// </summary>
[Trait("Category", "Integration")]
[Collection(OrchestratorCollection.CollectionName)]
public class AdjunctHandlingTests : IClassFixture<ProtagonistAppFactory<Startup>>
{
    private readonly ProtagonistAppFactory<Startup> appFactory;
    private readonly DlcsContext dbContext;
    private readonly HttpClient httpClient;
    private readonly string stubAddress;
    private readonly ApiStub apiStub;
    private readonly IAmazonS3 amazonS3;
    private const string CdnSecret = "test-cdn-secret";
    private const string ContentSigningSecret = "test-adjunct-content-secret-0123456789abcdef";
    private readonly List<ImageDeliveryChannel> deliveryChannelsForFile =
    [
        new()
        {
            Channel = AssetDeliveryChannels.File,
            DeliveryChannelPolicyId = KnownDeliveryChannelPolicies.ImageDefault
        }
    ];

    public AdjunctHandlingTests(ProtagonistAppFactory<Startup> factory, OrchestratorFixture orchestratorFixture)
    {
        appFactory = factory;
        var dbFixture1 = orchestratorFixture.DbFixture;
        dbContext = dbFixture1.DbContext;
        stubAddress = orchestratorFixture.ApiStub.Address;
        apiStub = orchestratorFixture.ApiStub;
        amazonS3 = orchestratorFixture.LocalStackFixture.AWSS3ClientFactory();
        httpClient = factory
            .WithConnectionString(dbFixture1.ConnectionString)
            .WithLocalStack(orchestratorFixture.LocalStackFixture)
            .WithConfigValue("Auth:Auth2ServiceRoot", $"{stubAddress}/auth2/")
            .WithConfigValue("Auth:CdnOriginVerify:Secrets:0", CdnSecret)
            .WithConfigValue("AdjunctContentSigning:Secret", ContentSigningSecret)
            .WithTestServices(services =>
            {
                services
                    .AddSingleton<IForwarderHttpClientFactory, TestProxyHttpClientFactory>()
                    .AddSingleton<IHttpForwarder, TestProxyForwarder>()
                    .AddSingleton<TestProxyHandler>();
            })
            .CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        dbFixture1.CleanUp();
        ConfigureStubbery(orchestratorFixture);
    }
    
    [Fact]
    public async Task Options_Returns200_WithCorsHeaders()
    {
        // Arrange
        var corsHeaders = new[]
        {
            "Access-Control-Allow-Origin", "Access-Control-Allow-Headers", "Access-Control-Allow-Methods"
        };
        const string path = "adjuncts/1/1/my-file.pdf/fnord";

        // Act
        var request = new HttpRequestMessage(HttpMethod.Options, path);
        var response = await httpClient.SendAsync(request);
        
        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.Should().ContainKeys(corsHeaders);
    }        

    [Fact]
    public async Task Get_UnknownCustomer_Returns404()
    {
        // Arrange
        const string path = "adjuncts/1/1/my-file.pdf/quark";

        // Act
        var response = await httpClient.GetAsync(path);
        
        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
    
    [Fact]
    public async Task Get_UnknownSpace_Returns404()
    {
        // Arrange
        const string path = "adjuncts/99/5/my-file.pdf/plum";

        // Act
        var response = await httpClient.GetAsync(path);
        
        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
    
    [Fact]
    public async Task Get_UnknownImage_Returns404()
    {
        // Arrange
        const string path = "adjuncts/99/1/my-file.pdf/quack";

        // Act
        var response = await httpClient.GetAsync(path);
        
        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
    
    [Fact]
    public async Task Get_NotOptimisedOrigin_ReturnsAdjunctFromDLCSStorage()
    {
        // Arrange
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = nameof(Get_NotOptimisedOrigin_ReturnsAdjunctFromDLCSStorage);
        await dbContext.Images.AddTestAsset(id, mediaType: "text/plain",
            origin: $"{stubAddress}/testfile", imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, origin:$"{stubAddress}/testadjunct");
        
        await dbContext.SaveChangesAsync();

        var expectedPath = new Uri($"https://protagonist-storage.s3.eu-west-1.amazonaws.com/{id}/adjuncts/{adjunctId}");

        // Act
        var response = await httpClient.GetAsync($"adjuncts/{id}/{adjunctId}");
        
        // Assert
        var proxyResponse = await response.Content.ReadFromJsonAsync<ProxyResponse>();
        proxyResponse.Uri.Should().Be(expectedPath);
        response.Headers.Should().ContainKey("x-asset-id").WhoseValue.Should().ContainSingle(id.ToString());
    }
    
    [Fact]
    public async Task Get_DoesNotForwardCdnOriginVerifyHeader_ToOrigin()
    {
        // Arrange
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = nameof(Get_DoesNotForwardCdnOriginVerifyHeader_ToOrigin);
        await dbContext.Images.AddTestAsset(id, mediaType: "text/plain",
            origin: $"{stubAddress}/testfile", imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, origin:$"{stubAddress}/testadjunct");
        await dbContext.SaveChangesAsync();

        // Act
        var request = new HttpRequestMessage(HttpMethod.Get, $"adjuncts/{id}/{adjunctId}");
        request.Headers.Add("X-Origin-Verify", CdnSecret);
        request.Headers.Add("X-Test-Header", "forwarded");
        var response = await httpClient.SendAsync(request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var proxyResponse = await response.Content.ReadFromJsonAsync<ProxyResponse>();
        proxyResponse.Headers.Keys.Should().Contain(k => k.Equals("X-Test-Header", StringComparison.OrdinalIgnoreCase),
            "request headers are copied to proxied request");
        proxyResponse.Headers.Keys.Should().NotContain(k => k.Equals("X-Origin-Verify", StringComparison.OrdinalIgnoreCase),
            "CDN secret header must never be sent to origin");
    }

    [Fact]
    public async Task Get_OptimisedOrigin_ReturnsFile_AssetNotOptimized()
    {
        // Arrange
        var id = AssetIdGenerator.GetAssetId();
        var adjunctId = nameof(Get_OptimisedOrigin_ReturnsFile_AssetNotOptimized);
        var s3Key = $"{id}/this-is-where";
        var adjS3Key = $"{s3Key}/adjuncts/{adjunctId}";
        await dbContext.Images.AddTestAsset(id, 
            mediaType: "text/plain",
            origin: $"{stubAddress}/testfile", 
            imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, origin:$"http://{LocalStackFixture.OriginBucketName}.s3.amazonaws.com/{adjS3Key}");
      
        
        await dbContext.SaveChangesAsync();

        var expectedPathRegex = GetExpectedPathRegex(adjS3Key);

        // Act
        var response = await httpClient.GetAsync($"adjuncts/{id}/{adjunctId}");
        var proxyResponse = await response.Content.ReadFromJsonAsync<ProxyResponse>();
        
        // Assert
        proxyResponse.Uri.ToString().Should().MatchRegex(expectedPathRegex);
        response.Headers.Should().ContainKey("x-asset-id").WhoseValue.Should().ContainSingle(id.ToString());
    }
    
    [Fact]
    public async Task Get_OptimisedOrigin_ReturnsFile()
    {
        // Arrange
        var id = AssetIdGenerator.GetAssetId();
        var adjunctId = nameof(Get_OptimisedOrigin_ReturnsFile);
        var s3Key = $"{id}/this-is-where";
        var adjS3Key = $"{s3Key}/adjuncts/{adjunctId}";
        await dbContext.Images.AddTestAsset(id,
                mediaType: "text/plain",
                origin: $"http://{LocalStackFixture.OriginBucketName}.s3.amazonaws.com/{s3Key}",
                imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId,
                origin: $"http://{LocalStackFixture.OriginBucketName}.s3.amazonaws.com/{adjS3Key}");
        
        await dbContext.SaveChangesAsync();

        var expectedPathRegex = GetExpectedPathRegex(adjS3Key);

        // Act
        var response = await httpClient.GetAsync($"adjuncts/{id}/{adjunctId}");
        var proxyResponse = await response.Content.ReadFromJsonAsync<ProxyResponse>();
        
        // Assert
        proxyResponse.Uri.ToString().Should().MatchRegex(expectedPathRegex);
        response.Headers.Should().ContainKey("x-asset-id").WhoseValue.Should().ContainSingle(id.ToString());
    }
    
    [Fact]
    public async Task Get_UploadedContent_ReturnsFileFromOriginBucket()
    {
        // Arrange
        var id = AssetIdGenerator.GetAssetId();
        var adjunctId = nameof(Get_UploadedContent_ReturnsFileFromOriginBucket);
        var s3Key = $"{id}/adjuncts/{adjunctId}";
        await dbContext.Images.AddTestAsset(id).WithTestAdjunct(adjunctId,
            uploadedContent: $"http://{LocalStackFixture.OriginBucketName}.s3.amazonaws.com/{s3Key}");
        await dbContext.SaveChangesAsync();

        // Uploaded content is served from where it was uploaded, as for an optimised origin
        var expectedPathRegex = GetExpectedPathRegex(s3Key);

        // Act
        var response = await httpClient.GetAsync($"adjuncts/{id}/{adjunctId}");
        var proxyResponse = await response.Content.ReadFromJsonAsync<ProxyResponse>();

        // Assert
        proxyResponse.Uri.ToString().Should().MatchRegex(expectedPathRegex);
    }

    [Fact]
    public async Task Get_AnnotationAdjunct_RewritesTopLevelId()
    {
        // Arrange
        var id = AssetIdGenerator.GetAssetId();
        var adjunctId = nameof(Get_AnnotationAdjunct_RewritesTopLevelId);
        var s3Key = $"{id}/adjuncts/{adjunctId}";
        var origin = $"http://{LocalStackFixture.OriginBucketName}.s3.amazonaws.com/{s3Key}";

        const string originalJson = """
            {
              "id": "https://old.example.org/annotation-page/1",
              "type": "AnnotationPage",
              "items": []
            }
            """;

        await amazonS3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = LocalStackFixture.OriginBucketName,
            Key = s3Key,
            ContentBody = originalJson,
            ContentType = "application/json"
        });

        await dbContext.Images
            .AddTestAsset(id, mediaType: "text/plain", origin: $"{stubAddress}/testfile",
                imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, mediaType: "application/json", iiifLinkType: IIIFLinkType.Annotations,
                origin: origin);
        await dbContext.SaveChangesAsync();

        var requestPath = $"adjuncts/{id}/{adjunctId}";
        var expectedId = $"http://localhost/{requestPath}";

        // Act — include query params to verify they are excluded from the rewritten id
        var response = await httpClient.GetAsync($"{requestPath}?page=2&format=json");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
        var body = await response.Content.ReadAsStringAsync();
        var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("id").GetString().Should().Be(expectedId);
        doc.RootElement.GetProperty("type").GetString().Should().Be("AnnotationPage");
    }

    [Fact]
    public async Task Get_AnnotationAdjunct_NonOptimisedOrigin_RewritesTopLevelId()
    {
        // Arrange — adjunct origin is not an S3 URL, so OptimisedOrigin=false and the orchestrator
        // fetches from DLCS storage rather than directly from the origin.
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = nameof(Get_AnnotationAdjunct_NonOptimisedOrigin_RewritesTopLevelId);
        var s3Key = $"{id}/adjuncts/{adjunctId}";

        const string originalJson = """
            {
              "id": "https://old.example.org/annotation-page/1",
              "type": "AnnotationPage",
              "items": []
            }
            """;

        await amazonS3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = LocalStackFixture.StorageBucketName,
            Key = s3Key,
            ContentBody = originalJson,
            ContentType = "application/json"
        });

        await dbContext.Images
            .AddTestAsset(id, mediaType: "text/plain", origin: $"{stubAddress}/testfile",
                imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, mediaType: "application/json", iiifLinkType: IIIFLinkType.Annotations,
                origin: $"{stubAddress}/testadjunct");
        await dbContext.SaveChangesAsync();

        var requestPath = $"adjuncts/{id}/{adjunctId}";
        var expectedId = $"http://localhost/{requestPath}";

        // Act
        var response = await httpClient.GetAsync(requestPath);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("id").GetString().Should().Be(expectedId);
        doc.RootElement.GetProperty("type").GetString().Should().Be("AnnotationPage");
    }

    [Theory]
    [InlineData("my-proxy.com", "const_value/{0}/{1}/{2}")]
    [InlineData("non-versioned.com", "adjuncts/{0}/{1}/{2}")]
    [InlineData("versioned.com", "adj/_{1}/{2}")]
    public async Task Get_AnnotationAdjunct_RewrittenId_RespectsPathTemplate(string host, string pathFormat)
    {
        // {0}=customer, {1}=asset, {2}=adjunctId. All three templates drop {space} and produce a path
        // that Scheme+Host+Request.Path alone could never generate, verifying IAssetPathGenerator is used.
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = "path-template-adjunct";
        var s3Key = $"{id}/adjuncts/{adjunctId}";
        var origin = $"http://{LocalStackFixture.OriginBucketName}.s3.amazonaws.com/{s3Key}";

        const string originalJson = """
            {
              "id": "https://old.example.org/annotation-page/1",
              "type": "AnnotationPage",
              "items": []
            }
            """;

        await amazonS3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = LocalStackFixture.OriginBucketName,
            Key = s3Key,
            ContentBody = originalJson,
            ContentType = "application/json"
        });

        await dbContext.Images
            .AddTestAsset(id, mediaType: "text/plain", origin: $"{stubAddress}/testfile",
                imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, mediaType: "application/json", iiifLinkType: IIIFLinkType.Annotations,
                origin: origin);
        await dbContext.SaveChangesAsync();

        var expectedId = $"http://{host}/{string.Format(pathFormat, id.Customer, id.Asset, adjunctId)}";

        var request = new HttpRequestMessage(HttpMethod.Get, $"adjuncts/{id}/{adjunctId}");
        request.Headers.Host = host;

        // Act
        var response = await httpClient.SendAsync(request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("id").GetString().Should().Be(expectedId);
    }

    [Fact]
    public async Task Get_AnnotationAdjunct_Returns404_WhenS3ObjectMissing()
    {
        // Arrange
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = nameof(Get_AnnotationAdjunct_Returns404_WhenS3ObjectMissing);
        var origin = $"http://{LocalStackFixture.OriginBucketName}.s3.amazonaws.com/{id}/adjuncts/{adjunctId}-missing";

        await dbContext.Images
            .AddTestAsset(id, mediaType: "text/plain", origin: $"{stubAddress}/testfile",
                imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, mediaType: "application/json", iiifLinkType: IIIFLinkType.Annotations,
                origin: origin);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.GetAsync($"adjuncts/{id}/{adjunctId}");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(IIIFLinkType.SeeAlso)]
    [InlineData(IIIFLinkType.Annotations)]
    public async Task Get_AdjunctWithoutContent_Returns404(IIIFLinkType iiifLinkType)
    {
        // Arrange
        var id = AssetIdGenerator.GetAssetId(assetPostfix: iiifLinkType.ToString());
        const string adjunctId = nameof(Get_AdjunctWithoutContent_Returns404);

        await dbContext.Images
            .AddTestAsset(id, mediaType: "text/plain", origin: $"{stubAddress}/testfile",
                imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, mediaType: "application/json", iiifLinkType: iiifLinkType,
                withoutContentSource: true);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.GetAsync($"adjuncts/{id}/{adjunctId}");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Get_ExternalAdjunct_Returns404()
    {
        // Arrange
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = nameof(Get_ExternalAdjunct_Returns404);

        await dbContext.Images
            .AddTestAsset(id, mediaType: "text/plain", origin: $"{stubAddress}/testfile",
                imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, externalId: "https://example.org/external/adjunct");
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.GetAsync($"adjuncts/{id}/{adjunctId}");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Get_RequiresAuth_Returns401_IfNoCookie()
    {
        // Arrange
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = nameof(Get_RequiresAuth_Returns401_IfNoCookie);
        await dbContext.Images.AddTestAsset(id, mediaType: "text/plain",
                origin: $"{stubAddress}/testfile", roles: "basic", imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, origin: $"{stubAddress}/testadjunct");
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.GetAsync($"adjuncts/{id}/{adjunctId}");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.Should().ContainKey("x-asset-id").WhoseValue.Should().ContainSingle(id.ToString());
    }

    [Fact]
    public async Task Get_RequiresAuth_Returns401_IfInvalidCookie()
    {
        // Arrange
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = nameof(Get_RequiresAuth_Returns401_IfInvalidCookie);
        await dbContext.Images.AddTestAsset(id, mediaType: "text/plain",
                origin: $"{stubAddress}/testfile", roles: "basic", imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, origin: $"{stubAddress}/testadjunct");
        await dbContext.SaveChangesAsync();

        // Act
        var request = new HttpRequestMessage(HttpMethod.Get, $"adjuncts/{id}/{adjunctId}");
        request.Headers.Add("Cookie", "dlcs-token-99=blabla;");
        var response = await httpClient.SendAsync(request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.Should().ContainKey("x-asset-id").WhoseValue.Should().ContainSingle(id.ToString());
    }

    [Fact]
    public async Task Get_RequiresAuth_Returns401_IfAuth1CookieProvided()
    {
        // Adjuncts can only be accessed via IIIF Auth v2, a valid Auth1 cookie is not sufficient
        
        // Arrange
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = nameof(Get_RequiresAuth_Returns401_IfAuth1CookieProvided);
        await dbContext.Images.AddTestAsset(id, mediaType: "text/plain",
                origin: $"{stubAddress}/testfile", roles: "clickthrough",
                imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, origin: $"{stubAddress}/testadjunct");
        var userSession =
            await dbContext.SessionUsers.AddTestSession(DlcsDatabaseFixture.ClickThroughAuthService.AsList());
        var authToken = await dbContext.AuthTokens.AddTestToken(expires: DateTime.UtcNow.AddMinutes(15),
            sessionUserId: userSession.Entity.Id);
        await dbContext.SaveChangesAsync();

        // Act
        var request = new HttpRequestMessage(HttpMethod.Get, $"adjuncts/{id}/{adjunctId}");
        request.Headers.Add("Cookie", $"dlcs-token-99=id={authToken.Entity.CookieId};");
        var response = await httpClient.SendAsync(request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.Should().ContainKey("x-asset-id").WhoseValue.Should().ContainSingle(id.ToString());
    }

    [Fact]
    public async Task Get_RequiresAuth_ReturnsAdjunct_IfAuth2VerifiesAdjunctAccess()
    {
        // Arrange
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = nameof(Get_RequiresAuth_ReturnsAdjunct_IfAuth2VerifiesAdjunctAccess);
        await dbContext.Images.AddTestAsset(id, mediaType: "text/plain",
                origin: $"{stubAddress}/testfile", roles: "auth2-role",
                imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, origin: $"{stubAddress}/testadjunct");
        await dbContext.SaveChangesAsync();
        apiStub.Get($"/auth2/verifyaccess/{id}/{adjunctId}", (_, _) => string.Empty)
            .IfQueryArg("roles", "auth2-role");

        // Act
        var request = new HttpRequestMessage(HttpMethod.Get, $"adjuncts/{id}/{adjunctId}");
        request.Headers.Add("Cookie", $"dlcs-auth2-{id.Customer}=anything;");
        var response = await httpClient.SendAsync(request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.Private.Should().BeTrue("authorised adjuncts must not be cached publicly");
    }

    [Fact]
    public async Task Get_RequiresAuth_ReturnsAdjunct_IfIpRole_AndAuth2VerifiesAccess_WithoutCookie()
    {
        // Arrange
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = nameof(Get_RequiresAuth_ReturnsAdjunct_IfIpRole_AndAuth2VerifiesAccess_WithoutCookie);
        await dbContext.Images.AddTestAsset(id, mediaType: "text/plain",
                origin: $"{stubAddress}/testfile", roles: "ip:reading-room",
                imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, origin: $"{stubAddress}/testadjunct");
        await dbContext.SaveChangesAsync();
        apiStub.Get($"/auth2/verifyaccess/{id}/{adjunctId}", (_, _) => string.Empty)
            .IfQueryArg("roles", "ip:reading-room")
            .IfHeader("X-Forwarded-For", "10.0.0.5");

        // Act
        var request = new HttpRequestMessage(HttpMethod.Get, $"adjuncts/{id}/{adjunctId}");
        request.Headers.Add("X-Forwarded-For", "10.0.0.5, 10.1.0.10");
        var response = await httpClient.SendAsync(request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.Private.Should().BeTrue("authorised adjuncts must not be cached publicly");
    }

    [Fact]
    public async Task Get_RequiresAuth_ReturnsAdjunct_IfIpRole_AndAuth2VerifiesViewerIp_ViaCdn()
    {
        // Arrange
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = nameof(Get_RequiresAuth_ReturnsAdjunct_IfIpRole_AndAuth2VerifiesViewerIp_ViaCdn);
        await dbContext.Images.AddTestAsset(id, mediaType: "text/plain",
                origin: $"{stubAddress}/testfile", roles: "ip:reading-room",
                imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, origin: $"{stubAddress}/testadjunct");
        await dbContext.SaveChangesAsync();
        apiStub.Get($"/auth2/verifyaccess/{id}/{adjunctId}", (_, _) => string.Empty)
            .IfQueryArg("roles", "ip:reading-room")
            .IfHeader("X-Forwarded-For", "203.0.113.7");

        // Act - via CDN: spoofed entry, viewer added by CDN, CDN edge added by load balancer
        var request = new HttpRequestMessage(HttpMethod.Get, $"adjuncts/{id}/{adjunctId}");
        request.Headers.Add("X-Forwarded-For", "10.0.0.5, 203.0.113.7, 130.176.0.1, 10.1.0.10");
        request.Headers.Add("X-Origin-Verify", CdnSecret);
        var response = await httpClient.SendAsync(request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Get_RequiresAuth_Returns401_IfIpRole_AndSpoofedForwardedFor_WithoutCdnSecret()
    {
        // Arrange
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = nameof(Get_RequiresAuth_Returns401_IfIpRole_AndSpoofedForwardedFor_WithoutCdnSecret);
        await dbContext.Images.AddTestAsset(id, mediaType: "text/plain",
                origin: $"{stubAddress}/testfile", roles: "ip:reading-room",
                imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, origin: $"{stubAddress}/testadjunct");
        await dbContext.SaveChangesAsync();

        // Auth2 would grant access to the spoofed IP only
        apiStub.Get($"/auth2/verifyaccess/{id}/{adjunctId}", (_, _) => string.Empty)
            .IfQueryArg("roles", "ip:reading-room")
            .IfHeader("X-Forwarded-For", "10.0.0.5");

        // Act - direct to load balancer: spoofed entry, caller added by load balancer
        var request = new HttpRequestMessage(HttpMethod.Get, $"adjuncts/{id}/{adjunctId}");
        request.Headers.Add("X-Forwarded-For", "10.0.0.5, 198.51.100.9, 10.1.0.10");
        var response = await httpClient.SendAsync(request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "rightmost IP forwarded, not spoofed entry");
    }

    [Fact]
    public async Task Get_RequiresAuth_Returns401_IfNoIpRole_AndNoCookie()
    {
        // Arrange
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = nameof(Get_RequiresAuth_Returns401_IfNoIpRole_AndNoCookie);
        await dbContext.Images.AddTestAsset(id, mediaType: "text/plain",
                origin: $"{stubAddress}/testfile", roles: "auth2-role",
                imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, origin: $"{stubAddress}/testadjunct");
        await dbContext.SaveChangesAsync();

        // Auth2 would grant access, but isn't called as there's no cookie and no IP role
        apiStub.Get($"/auth2/verifyaccess/{id}/{adjunctId}", (_, _) => string.Empty)
            .IfQueryArg("roles", "auth2-role");

        // Act
        var request = new HttpRequestMessage(HttpMethod.Get, $"adjuncts/{id}/{adjunctId}");
        request.Headers.Add("X-Forwarded-For", "10.0.0.5");
        var response = await httpClient.SendAsync(request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Get_RequiresAuth_Returns401_IfAuth2OnlyVerifiesAssetAccess()
    {
        // Arrange
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = nameof(Get_RequiresAuth_Returns401_IfAuth2OnlyVerifiesAssetAccess);
        await dbContext.Images.AddTestAsset(id, mediaType: "text/plain",
                origin: $"{stubAddress}/testfile", roles: "auth2-role",
                imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, origin: $"{stubAddress}/testadjunct");
        await dbContext.SaveChangesAsync();

        // Only the parent asset is verified - the adjunct-specific path is not stubbed so returns 404
        apiStub.Get($"/auth2/verifyaccess/{id}", (_, _) => string.Empty)
            .IfQueryArg("roles", "auth2-role");

        // Act
        var request = new HttpRequestMessage(HttpMethod.Get, $"adjuncts/{id}/{adjunctId}");
        request.Headers.Add("Cookie", $"dlcs-auth2-{id.Customer}=anything;");
        var response = await httpClient.SendAsync(request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("ip:reading-room", HttpStatusCode.OK)]
    [InlineData("ip:reading-room+auth2-role", HttpStatusCode.Unauthorized)]
    public async Task Get_NoCookie_OnlyVerifiesAccess_IfEntryOfOnlyIpRoles(string roles, HttpStatusCode expected)
    {
        // Arrange
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = nameof(Get_NoCookie_OnlyVerifiesAccess_IfEntryOfOnlyIpRoles);
        await dbContext.Images.AddTestAsset(id, mediaType: "text/plain",
                origin: $"{stubAddress}/testfile", roles: roles,
                imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, origin: $"{stubAddress}/testadjunct");
        await dbContext.SaveChangesAsync();

        // Grants access if called, so a 401 means verifyaccess wasn't called
        apiStub.Get($"/auth2/verifyaccess/{id}/{adjunctId}", (_, _) => string.Empty);

        // Act
        var response = await httpClient.GetAsync($"adjuncts/{id}/{adjunctId}");

        // Assert
        response.StatusCode.Should().Be(expected);
    }

    [Fact]
    public async Task Get_NoRoles_ReturnsAdjunct_WithoutAuthCheck()
    {
        // Arrange — ACs: requests continue to work as-is when the parent Asset has no roles
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = nameof(Get_NoRoles_ReturnsAdjunct_WithoutAuthCheck);
        await dbContext.Images.AddTestAsset(id, mediaType: "text/plain",
                origin: $"{stubAddress}/testfile", imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, origin: $"{stubAddress}/testadjunct");
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.GetAsync($"adjuncts/{id}/{adjunctId}");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl.Should().BeNull();
    }

    [Fact]
    public async Task Get_SeeAlsoAdjunct_IsProxied_NotRewritten()
    {
        // Arrange
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = nameof(Get_SeeAlsoAdjunct_IsProxied_NotRewritten);
        var s3Key = $"{id}/this-is-see-also";
        var adjS3Key = $"{s3Key}/adjuncts/{adjunctId}";

        await dbContext.Images
            .AddTestAsset(id,
                mediaType: "text/plain",
                origin: $"http://{LocalStackFixture.OriginBucketName}.s3.amazonaws.com/{s3Key}",
                imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, iiifLinkType: IIIFLinkType.SeeAlso,
                origin: $"http://{LocalStackFixture.OriginBucketName}.s3.amazonaws.com/{adjS3Key}");
        await dbContext.SaveChangesAsync();

        var expectedPathRegex = GetExpectedPathRegex(adjS3Key);

        // Act
        var response = await httpClient.GetAsync($"adjuncts/{id}/{adjunctId}");
        var proxyResponse = await response.Content.ReadFromJsonAsync<ProxyResponse>();

        // Assert — still goes through the YARP proxy, not the id-rewriter path
        proxyResponse.Uri.ToString().Should().MatchRegex(expectedPathRegex);
    }

    [Fact]
    public async Task Get_AnnotationAdjunct_Returns500_WhenJsonIsMalformed()
    {
        // Arrange
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = nameof(Get_AnnotationAdjunct_Returns500_WhenJsonIsMalformed);
        var s3Key = $"{id}/adjuncts/{adjunctId}";
        var origin = $"http://{LocalStackFixture.OriginBucketName}.s3.amazonaws.com/{s3Key}";

        await amazonS3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = LocalStackFixture.OriginBucketName,
            Key = s3Key,
            ContentBody = "{ this is not valid json ]",
            ContentType = "application/json"
        });

        await dbContext.Images
            .AddTestAsset(id, mediaType: "text/plain", origin: $"{stubAddress}/testfile",
                imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, mediaType: "application/json", iiifLinkType: IIIFLinkType.Annotations,
                origin: origin);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.GetAsync($"adjuncts/{id}/{adjunctId}");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
    }

    [Fact]
    public async Task Get_AnnotationAdjunct_Returns500_WhenExceedsMaxSizeBytes()
    {
        // Arrange
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = nameof(Get_AnnotationAdjunct_Returns500_WhenExceedsMaxSizeBytes);
        var s3Key = $"{id}/adjuncts/{adjunctId}";
        var origin = $"http://{LocalStackFixture.OriginBucketName}.s3.amazonaws.com/{s3Key}";

        await amazonS3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = LocalStackFixture.OriginBucketName,
            Key = s3Key,
            ContentBody = """{ "id": "https://old.example.org/1", "type": "AnnotationPage", "items": [] }""",
            ContentType = "application/json"
        });

        await dbContext.Images
            .AddTestAsset(id, mediaType: "text/plain", origin: $"{stubAddress}/testfile",
                imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, mediaType: "application/json", iiifLinkType: IIIFLinkType.Annotations,
                origin: origin);
        await dbContext.SaveChangesAsync();

        // Use a client configured with a 1-byte size limit so any real object is rejected
        using var sizeLimitedClient = appFactory
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.PostConfigure<OrchestratorSettings>(s => s.MaxAdjunctSizeBytes = 1)))
            .CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        // Act
        var response = await sizeLimitedClient.GetAsync($"adjuncts/{id}/{adjunctId}");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
    }

    [Fact]
    public async Task Get_Signed_ReturnsAdjunct_WithoutAuthCheck_AndNotCached()
    {
        // Arrange - signed requests come from API's '/content' endpoint, where API credentials have been checked
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = nameof(Get_Signed_ReturnsAdjunct_WithoutAuthCheck_AndNotCached);
        await dbContext.Images.AddTestAsset(id, mediaType: "text/plain",
                origin: $"{stubAddress}/testfile", roles: "basic", imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, origin: $"{stubAddress}/testadjunct");
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.GetAsync(SignedPath(id, adjunctId));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK, "a valid signature bypasses access control");
        response.Headers.CacheControl!.NoStore.Should().BeTrue("signed responses bypass access control");
        response.Headers.CacheControl.Private.Should().BeTrue();
        response.Headers.Should().ContainKey("Referrer-Policy").WhoseValue.Should().ContainSingle("no-referrer");
        (await response.Content.ReadFromJsonAsync<ProxyResponse>())!.Uri.Query.Should()
            .NotContain(AdjunctContentSigner.SignatureParam, "the signature isn't forwarded to storage");
    }

    [Fact]
    public async Task Get_Signed_AnnotationAdjunct_RewritesTopLevelId_AndNotCached()
    {
        // Arrange - content is the same as for 'publicId'
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = nameof(Get_Signed_AnnotationAdjunct_RewritesTopLevelId_AndNotCached);
        var s3Key = $"{id}/adjuncts/{adjunctId}";
        await amazonS3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = LocalStackFixture.OriginBucketName,
            Key = s3Key,
            ContentBody = """{ "id": "https://old.example.org/1", "type": "AnnotationPage", "items": [] }""",
            ContentType = "application/json"
        });
        await dbContext.Images.AddTestAsset(id, roles: "basic")
            .WithTestAdjunct(adjunctId, mediaType: "application/json", iiifLinkType: IIIFLinkType.Annotations,
                uploadedContent: $"http://{LocalStackFixture.OriginBucketName}.s3.amazonaws.com/{s3Key}");
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.GetAsync(SignedPath(id, adjunctId));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        json.GetProperty("id").GetString().Should().EndWith($"/adjuncts/{id}/{adjunctId}",
            "the id is the adjunct's publicId, not the signed route");
    }

    [Fact]
    public async Task Get_Signed_ServesCurrentAdjunct_RatherThanCached()
    {
        // Arrange - adjunct without content, so the cached adjunct has nothing to serve
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = nameof(Get_Signed_ServesCurrentAdjunct_RatherThanCached);
        await dbContext.Images.AddTestAsset(id).WithTestAdjunct(adjunctId, withoutContentSource: true);
        await dbContext.SaveChangesAsync();
        (await httpClient.GetAsync($"adjuncts/{id}/{adjunctId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Content is then supplied
        var uploadedContent = $"http://{LocalStackFixture.OriginBucketName}.s3.amazonaws.com/{id}/adjuncts/{adjunctId}";
        await dbContext.Adjuncts
            .Where(a => a.AssetId == id && a.Id == adjunctId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.UploadedContent, uploadedContent));

        // Act
        var response = await httpClient.GetAsync(SignedPath(id, adjunctId));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK, "signed requests don't use the cached adjunct");
    }

    [Fact]
    public async Task Get_Signed_Returns404_AndNotCached_IfNoContent()
    {
        // Arrange
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = nameof(Get_Signed_Returns404_AndNotCached_IfNoContent);
        await dbContext.Images.AddTestAsset(id).WithTestAdjunct(adjunctId, withoutContentSource: true);
        await dbContext.SaveChangesAsync();

        // Act
        var response = await httpClient.GetAsync(SignedPath(id, adjunctId));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
    }

    [Theory]
    [InlineData("unsigned")]
    [InlineData("expired")]
    [InlineData("other-adjunct")]
    [InlineData("tampered")]
    [InlineData("expiry-only")]
    public async Task Get_InvalidSignature_Returns403_AndNotCached(string scenario)
    {
        // Arrange - adjunct is open, so would be served on its publicId, but the signed route requires a signature
        var id = AssetIdGenerator.GetAssetId(assetPostfix: $"_{scenario}");
        const string adjunctId = nameof(Get_InvalidSignature_Returns403_AndNotCached);
        await dbContext.Images.AddTestAsset(id, mediaType: "text/plain",
                origin: $"{stubAddress}/testfile", imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, origin: $"{stubAddress}/testadjunct");
        await dbContext.SaveChangesAsync();

        var path = scenario switch
        {
            "expired" => SignedPath(id, adjunctId, DateTimeOffset.UtcNow.AddMinutes(-5)),
            "unsigned" => $"adjuncts-content/{id}/{adjunctId}",
            "other-adjunct" => $"adjuncts-content/{id}/{adjunctId}?{GetSigner().GetQueryString(id, "other")}",
            "tampered" => SignedPath(id, adjunctId)[..^1] + "x",
            _ => $"adjuncts-content/{id}/{adjunctId}?{AdjunctContentSigner.ExpiresParam}=9999999999",
        };

        // Act
        var response = await httpClient.GetAsync(path);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.Should().ContainKey("Referrer-Policy").WhoseValue.Should().ContainSingle("no-referrer");
    }

    [Fact]
    public async Task Get_PublicId_IgnoresSignature()
    {
        // Arrange - signatures are only accepted on the signed route, so 'publicId' access control still applies
        var id = AssetIdGenerator.GetAssetId();
        const string adjunctId = nameof(Get_PublicId_IgnoresSignature);
        await dbContext.Images.AddTestAsset(id, mediaType: "text/plain",
                origin: $"{stubAddress}/testfile", roles: "basic", imageDeliveryChannels: deliveryChannelsForFile)
            .WithTestAdjunct(adjunctId, origin: $"{stubAddress}/testadjunct");
        await dbContext.SaveChangesAsync();

        // Act
        var response =
            await httpClient.GetAsync($"adjuncts/{id}/{adjunctId}?{GetSigner().GetQueryString(id, adjunctId)}");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private static string SignedPath(AssetId id, string adjunctId, DateTimeOffset? now = null)
        => GetSigner(now).GetSignedPath(id, adjunctId)!;

    private static AdjunctContentSigner GetSigner(DateTimeOffset? now = null)
    {
        var timeProvider = A.Fake<TimeProvider>();
        A.CallTo(() => timeProvider.GetUtcNow()).Returns(now ?? DateTimeOffset.UtcNow);
        return new AdjunctContentSigner(new AdjunctContentSigningSettings { Secret = ContentSigningSecret },
            timeProvider);
    }

    // Regex for presignedURL, port will depend on what localStack is using. Date + Signature will always differ.
    // AWS SDK v4 signs presigned URLs with SigV4 (X-Amz-* query params) rather than the SigV2 params used by v3
    private static string GetExpectedPathRegex(string s3Key) =>
        $"https://localhost:\\d+/{LocalStackFixture.OriginBucketName}/{s3Key}\\?X-Amz-Expires=\\d+\\&X-Amz-Algorithm=AWS4-HMAC-SHA256\\&X-Amz-Credential=foo.*\\&X-Amz-Signature=.*";


    private static void ConfigureStubbery(OrchestratorFixture orchestratorFixture)
    {
        orchestratorFixture.ApiStub.Get("/testfile", (_, _) => "from-stub")
            .Header("Content-Type", "text/plain");
        
        orchestratorFixture.ApiStub.Get("/testadjunct", (_, _) => "from-stub-as-well")
            .Header("Content-Type", "text/plain");
    }
}
