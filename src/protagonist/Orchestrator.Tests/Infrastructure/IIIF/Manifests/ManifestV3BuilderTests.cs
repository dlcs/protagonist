using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using DLCS.Core.Collections;
using DLCS.Core.Types;
using DLCS.Model.Assets;
using DLCS.Model.Assets.Metadata;
using DLCS.Model.PathElements;
using DLCS.Web.Requests.AssetDelivery;
using DLCS.Web.Response;
using IIIF;
using IIIF.Auth.V2;
using IIIF.ImageApi.V3;
using IIIF.Presentation.V3.Annotation;
using IIIF.Presentation.V3.Content;
using IIIF.Presentation.V3.Strings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Orchestrator.Infrastructure.IIIF;
using Orchestrator.Infrastructure.IIIF.Manifests;
using Orchestrator.Settings;
using Test.Helpers;
using Test.Helpers.Data;

namespace Orchestrator.Tests.Infrastructure.IIIF.Manifests;

public class ManifestV3BuilderTests
{
    private readonly IManifestBuilderUtils builderUtils;
    private readonly CustomerPathElement pathElement = new(99, "test");
    private readonly IAssetPathGenerator assetPathGenerator;
    private readonly IIIIFAuthBuilder authBuilder;

    private readonly ManifestV3Builder sut;
    
    public ManifestV3BuilderTests()
    {
        builderUtils = A.Fake<IManifestBuilderUtils>();
        assetPathGenerator = A.Fake<IAssetPathGenerator>();
        authBuilder = A.Fake<IIIIFAuthBuilder>();

        A.CallTo(() => builderUtils.RetrieveThumbnails(A<Asset>._, A<CancellationToken>._))
            .Returns(new ImageSizeDetails(
                new List<Size> { new(150, 100), new(300, 200) },
                new(300, 200)));

        sut = new ManifestV3Builder(builderUtils, assetPathGenerator, authBuilder,
            Options.Create(new OrchestratorSettings()), new NullLogger<ManifestV3Builder>());
    }

    [Fact]
    public async Task BuildManifest_ImageOnly()
    {
        var asset = GetImageAsset("iiif-img");
        var manifestId = $"https://dlcs.test/iiif-manifest/{asset}";
        A.CallTo(() => builderUtils.GetFullQualifiedImagePath(asset, pathElement, A<Size>._, false))
            .Returns("https://dlcs.test/image-url/");
        var imageServices = new List<IService> { new ImageService3 { Id = "test-service" } };
        A.CallTo(() => builderUtils.GetImageServices(asset, pathElement, null))
            .Returns(imageServices);

        var manifest = await sut.BuildManifest(manifestId, "testLabel", asset.AsList(), pathElement,
            ManifestType.NamedQuery, CancellationToken.None);

        manifest.Id.Should().Be(manifestId);
        manifest.Thumbnail.Should().BeNull("No thumbnail delivery channel");
        var canvas = manifest.Items!.Single();
        canvas.Thumbnail.Should().BeNull("No thumbnail delivery channel");
        canvas.Rendering.Should().BeNull("No file delivery channel");
        
        var image = canvas.GetCanvasPaintingBody<Image>();
        image.Width.Should().Be(300, "Width of largest derivative");
        image.Height.Should().Be(200, "Height of largest derivative");
        image.Id.Should().Be("https://dlcs.test/image-url/");
        image.Service.Should().BeEquivalentTo(imageServices, "Verify it sets results of GetImageServices()");
    }
    
    [Fact]
    public async Task BuildManifest_ImageThumb()
    {
        var asset = GetImageAsset("iiif-img,thumbs");
        
        var manifestId = $"https://dlcs.test/iiif-manifest/{asset}";
        A.CallTo(() => builderUtils.GetFullQualifiedImagePath(asset, pathElement, A<Size>._, false))
            .Returns("https://dlcs.test/image-url/");
        var imageServices = new List<IService> { new ImageService3 { Id = "test-service" } };
        A.CallTo(() => builderUtils.GetImageServices(asset, pathElement, null))
            .Returns(imageServices);
        A.CallTo(() => builderUtils.ShouldAddThumbs(asset, A<ImageSizeDetails>._)).Returns(true);

        var manifest = await sut.BuildManifest(manifestId, "testLabel", asset.AsList(), pathElement,
            ManifestType.NamedQuery, CancellationToken.None);

        manifest.Id.Should().Be(manifestId);
        manifest.Thumbnail.Should().NotBeNull("Has thumbnail delivery channel");
        
        var canvas = manifest.Items!.Single();
        canvas.Thumbnail.Should().NotBeNull("Has thumbnail delivery channel");
        canvas.Rendering.Should().BeNull("No file delivery channel");
        
        var image = canvas.GetCanvasPaintingBody<Image>();
        image.Width.Should().Be(300, "Width of largest derivative");
        image.Height.Should().Be(200, "Height of largest derivative");
        image.Id.Should().Be("https://dlcs.test/image-url/");
        image.Service.Should().BeEquivalentTo(imageServices, "Verify it sets results of GetImageServices()");
    }
    
    [Fact]
    public async Task BuildManifest_ImageThumbFile()
    {
        var asset = GetImageAsset("iiif-img,thumbs,file");
        
        var manifestId = $"https://dlcs.test/iiif-manifest/{asset}";
        A.CallTo(() => builderUtils.GetFullQualifiedImagePath(asset, pathElement, A<Size>._, false))
            .Returns("https://dlcs.test/image-url/");
        var imageServices = new List<IService> { new ImageService3 { Id = "test-service" } };
        A.CallTo(() => builderUtils.GetImageServices(asset, pathElement, null))
            .Returns(imageServices);
        A.CallTo(() => builderUtils.ShouldAddThumbs(asset, A<ImageSizeDetails>._)).Returns(true);

        var manifest = await sut.BuildManifest(manifestId, "testLabel", asset.AsList(), pathElement,
            ManifestType.NamedQuery, CancellationToken.None);

        manifest.Id.Should().Be(manifestId);
        manifest.Thumbnail.Should().NotBeNull("Has thumbnail delivery channel");
        
        var canvas = manifest.Items!.Single();
        canvas.Thumbnail.Should().NotBeNull("Has thumbnail delivery channel");
        var rendering = canvas.Rendering!.Single().As<Image>();
        rendering.Should().NotBeNull("Has file delivery channel");
        rendering.Width.Should().Be(1500, "Width of origin");
        rendering.Height.Should().Be(1000, "Height of origin");
        
        var image = canvas.GetCanvasPaintingBody<Image>();
        image.Width.Should().Be(300, "Width of largest derivative");
        image.Height.Should().Be(200, "Height of largest derivative");
        image.Id.Should().Be("https://dlcs.test/image-url/");
        image.Service.Should().BeEquivalentTo(imageServices, "Verify it sets results of GetImageServices()");
    }
    
    [Fact]
    public async Task BuildManifest_Thumb()
    {
        var asset = GetImageAsset("thumbs");
        
        var manifestId = $"https://dlcs.test/iiif-manifest/{asset}";
        A.CallTo(() => builderUtils.GetFullQualifiedImagePath(asset, pathElement, A<Size>._, true))
            .Returns("https://dlcs.test/thumbs-url/");
        A.CallTo(() => builderUtils.GetFullQualifiedThumb(asset, pathElement, A<List<Size>>._))
            .Returns(new ThumbnailPathAndSize("https://dlcs.test/thumbs-url/full/!100,200/0/default.jpg",
                new Size(100, 200)));
        A.CallTo(() => builderUtils.ShouldAddThumbs(asset, A<ImageSizeDetails>._)).Returns(true);

        var manifest = await sut.BuildManifest(manifestId, "testLabel", asset.AsList(), pathElement,
            ManifestType.NamedQuery, CancellationToken.None);
    
        manifest.Id.Should().Be(manifestId);
        ValidateThumbnail(manifest.Thumbnail);

        var canvas = manifest.Items!.Single();
        ValidateThumbnail(canvas.Thumbnail);
        canvas.Rendering.Should().BeNull("No file delivery channel");
        
        var image = canvas.GetCanvasPaintingBody<Image>();
        image.Width.Should().Be(300, "Width of largest derivative");
        image.Height.Should().Be(200, "Height of largest derivative");
        image.Id.Should().Be("https://dlcs.test/thumbs-url/");
        image.Service.Should().BeNull("No image delivery channel");

        void ValidateThumbnail(List<ExternalResource> thumbnails)
        {
            thumbnails.Should().NotBeNull("Has thumbnail delivery channel");
            var manifestThumbnail = thumbnails.Cast<Image>().Single();
            manifestThumbnail.Id.Should().Be("https://dlcs.test/thumbs-url/full/!100,200/0/default.jpg");
            manifestThumbnail.Width.Should().Be(100);
            manifestThumbnail.Height.Should().Be(200);
        }
    }
    
    [Fact]
    public async Task BuildManifest_ThumbFile()
    {
        var asset = GetImageAsset("thumbs,file");
        
        var manifestId = $"https://dlcs.test/iiif-manifest/{asset}";
        A.CallTo(() => builderUtils.GetFullQualifiedImagePath(asset, pathElement, A<Size>._, true))
            .Returns("https://dlcs.test/thumbs-url/");
        A.CallTo(() => builderUtils.ShouldAddThumbs(asset, A<ImageSizeDetails>._)).Returns(true);

        var manifest = await sut.BuildManifest(manifestId, "testLabel", asset.AsList(), pathElement,
            ManifestType.NamedQuery, CancellationToken.None);

        manifest.Id.Should().Be(manifestId);
        manifest.Thumbnail.Should().NotBeNull("Has thumbnail delivery channel");
        
        var canvas = manifest.Items!.Single();
        canvas.Thumbnail.Should().NotBeNull("Has thumbnail delivery channel");
        var rendering = canvas.Rendering!.Single().As<Image>();
        rendering.Should().NotBeNull("Has file delivery channel");
        rendering.Width.Should().Be(1500, "Width of origin");
        rendering.Height.Should().Be(1000, "Height of origin");
        
        var image = canvas.GetCanvasPaintingBody<Image>();
        image.Width.Should().Be(300, "Width of largest derivative");
        image.Height.Should().Be(200, "Height of largest derivative");
        image.Id.Should().Be("https://dlcs.test/thumbs-url/");
        image.Service.Should().BeNull("No image delivery channel");
    }
    
    [Fact]
    public async Task BuildManifest_TimebasedOnly_Audio()
    {
        var asset = new Asset
        {
            Id = AssetIdGenerator.GetAssetId(),
            MediaType = "audio/wav",
            Duration = 15000,
            ImageDeliveryChannels = "iiif-av".GenerateDeliveryChannels()
        }.WithTestTranscodeMetadata(new AVTranscode
        {
            Duration = 14666, MediaType = "audio/mp3",
            Location = new Uri("s3://dlcs-storage/2/1/foo/full/max/default.mp3")
        }.AsList());
        
        var manifestId = $"https://dlcs.test/iiif-manifest/{asset}";

        var manifest = await sut.BuildManifest(manifestId, "testLabel", asset.AsList(), pathElement,
            ManifestType.NamedQuery, CancellationToken.None);

        manifest.Id.Should().Be(manifestId);
        manifest.Thumbnail.Should().BeNull("No thumbnail delivery channel");
        
        var canvas = manifest.Items!.Single();
        canvas.Thumbnail.Should().BeNull("No thumbnail delivery channel");
        canvas.Rendering.Should().BeNull("No file delivery channel");
        
        var sound = canvas.GetCanvasPaintingBody<Sound>();
        sound.Duration.Should().Be(14.666, "Duration of transcode");
    }
    
    [Fact]
    public async Task BuildManifest_TimebasedFile_Audio()
    {
        var asset = new Asset
        {
            Id = AssetIdGenerator.GetAssetId(),
            MediaType = "audio/wav",
            Duration = 15000,
            ImageDeliveryChannels = "iiif-av,file".GenerateDeliveryChannels()
        }.WithTestTranscodeMetadata(new AVTranscode
        {
            Duration = 14666, MediaType = "audio/mp3",
            Location = new Uri("s3://dlcs-storage/2/1/foo/full/max/default.mp3")
        }.AsList());
        
        var manifestId = $"https://dlcs.test/iiif-manifest/{asset}";

        var manifest = await sut.BuildManifest(manifestId, "testLabel", asset.AsList(), pathElement,
            ManifestType.NamedQuery, CancellationToken.None);

        manifest.Id.Should().Be(manifestId);
        manifest.Thumbnail.Should().BeNull("No thumbnail delivery channel");
        
        var canvas = manifest.Items!.Single();
        canvas.Thumbnail.Should().BeNull("No thumbnail delivery channel");
        var rendering = canvas.Rendering!.Single().As<Sound>();
        rendering.Should().NotBeNull("Has file delivery channel");
        rendering.Duration.Should().Be(15, "Duration of origin");
        rendering.Format.Should().Be("audio/wav", "Mediatype of origin");
        
        var sound = canvas.GetCanvasPaintingBody<Sound>();
        sound.Duration.Should().Be(14.666, "Duration of transcode");
    }
    
    [Fact]
    public async Task BuildManifest_TimebasedOnly_VideoMultiple()
    {
        var asset = new Asset
        {
            Id = AssetIdGenerator.GetAssetId(),
            MediaType = "video/raw",
            Duration = 15000,
            Width = 800,
            Height = 800,
            ImageDeliveryChannels = "iiif-av".GenerateDeliveryChannels()
        }.WithTestTranscodeMetadata(new List<AVTranscode>
        {
            new()
            {
                Duration = 14666, MediaType = "video/mp4", Width = 400, Height = 401,
                Location = new Uri("s3://dlcs-storage/2/1/foo/full/full/max/max/0/default.mp4")
            },
            new()
            {
                Duration = 15002, MediaType = "video/mpeg", Width = 500, Height = 500,
                Location = new Uri("s3://dlcs-storage/2/1/foo/full/full/max/max/0/default.mpeg")
            }
        });
        
        var manifestId = $"https://dlcs.test/iiif-manifest/{asset}";

        var manifest = await sut.BuildManifest(manifestId, "testLabel", asset.AsList(), pathElement,
            ManifestType.NamedQuery, CancellationToken.None);

        manifest.Id.Should().Be(manifestId);
        manifest.Thumbnail.Should().BeNull("No thumbnail delivery channel");
        
        var canvas = manifest.Items!.Single();
        canvas.Thumbnail.Should().BeNull("No thumbnail delivery channel");
        canvas.Rendering.Should().BeNull("No file delivery channel");
        
        var choice = canvas.GetCanvasPaintingBody<PaintingChoice>();
        choice.Items.Should().HaveCount(2, "2 transcodes for video");
        var first = choice.Items![0].As<Video>();
        first.Duration.Should().Be(14.666, "From first transcode");
        first.Format.Should().Be("video/mp4", "From first transcode");
        first.Width.Should().Be(400, "From first transcode");
        first.Height.Should().Be(401, "From first transcode");
        var second = choice.Items[1].As<Video>();
        second.Duration.Should().Be(15.002, "From second transcode");
        second.Format.Should().Be("video/mpeg", "From second transcode");
        second.Width.Should().Be(500, "From second transcode");
        second.Height.Should().Be(500, "From second transcode");
    }
    
    [Fact]
    public async Task BuildManifest_TimebasedFile_VideoMultiple()
    {
        var asset = new Asset
        {
            Id = AssetIdGenerator.GetAssetId(),
            MediaType = "video/raw",
            Duration = 15000,
            Width = 800,
            Height = 800,
            ImageDeliveryChannels = "iiif-av,file".GenerateDeliveryChannels()
        }.WithTestTranscodeMetadata(new List<AVTranscode>
        {
            new()
            {
                Duration = 14666, MediaType = "video/mp4", Width = 400, Height = 401,
                Location = new Uri("s3://dlcs-storage/2/1/foo/full/full/max/max/0/default.mp4")
            },
            new()
            {
                Duration = 15002, MediaType = "video/mpeg", Width = 500, Height = 500,
                Location = new Uri("s3://dlcs-storage/2/1/foo/full/full/max/max/0/default.mpeg")
            }
        });
        
        var manifestId = $"https://dlcs.test/iiif-manifest/{asset}";

        var manifest = await sut.BuildManifest(manifestId, "testLabel", asset.AsList(), pathElement,
            ManifestType.NamedQuery, CancellationToken.None);

        manifest.Id.Should().Be(manifestId);
        manifest.Thumbnail.Should().BeNull("No thumbnail delivery channel");
        
        var canvas = manifest.Items!.Single();
        canvas.Thumbnail.Should().BeNull("No thumbnail delivery channel");
        var rendering = canvas.Rendering!.Single().As<Video>();
        rendering.Should().NotBeNull("Has file delivery channel");
        rendering.Duration.Should().Be(15, "Duration of origin");
        rendering.Width.Should().Be(800, "Width of origin");
        rendering.Height.Should().Be(800, "Height of origin");
        rendering.Format.Should().Be("video/raw", "Mediatype of origin");
        
        var choice = canvas.GetCanvasPaintingBody<PaintingChoice>();
        choice.Items.Should().HaveCount(2, "2 transcodes for video");
        var first = choice.Items![0].As<Video>();
        first.Duration.Should().Be(14.666, "From first transcode");
        first.Format.Should().Be("video/mp4", "From first transcode");
        first.Width.Should().Be(400, "From first transcode");
        first.Height.Should().Be(401, "From first transcode");
        var second = choice.Items[1].As<Video>();
        second.Duration.Should().Be(15.002, "From second transcode");
        second.Format.Should().Be("video/mpeg", "From second transcode");
        second.Width.Should().Be(500, "From second transcode");
        second.Height.Should().Be(500, "From second transcode");
    }
    
    [Fact]
    public async Task BuildManifest_TimebasedOnly_NoAssetApplicationMetadata()
    {
        var asset = new Asset
        {
            Id = AssetIdGenerator.GetAssetId(),
            MediaType = "video/raw",
            Duration = 15000,
            Width = 800,
            Height = 800,
            ImageDeliveryChannels = "iiif-av".GenerateDeliveryChannels()
        };
        
        var manifestId = $"https://dlcs.test/iiif-manifest/{asset}";

        var manifest = await sut.BuildManifest(manifestId, "testLabel", asset.AsList(), pathElement,
            ManifestType.NamedQuery, CancellationToken.None);

        manifest.Id.Should().Be(manifestId);
        manifest.Thumbnail.Should().BeNull("No thumbnail delivery channel");
        manifest.Items.Should().BeNullOrEmpty("No asset application metadata");
    }
    
    [Fact]
    public async Task BuildManifest_File()
    {
        var asset = GetImageAsset("file");
        
        var manifestId = $"https://dlcs.test/iiif-manifest/{asset}";
        A.CallTo(() => builderUtils.GetFullQualifiedImagePath(asset, pathElement, A<Size>._, false))
            .Returns("https://dlcs.test/image-url/");
        A.CallTo(() => builderUtils.GetCanvasId(asset, pathElement, A<int>._))
            .Returns("https://dlcs.test/canvas/0");

        var manifest = await sut.BuildManifest(manifestId, "testLabel", asset.AsList(), pathElement,
            ManifestType.NamedQuery, CancellationToken.None);

        manifest.Id.Should().Be(manifestId);
        manifest.Thumbnail.Should().BeNull("No thumbnail delivery channel");
        manifest.Context.As<List<string>>().Should()
            .Contain("https://iiif.wellcomecollection.org/extensions/born-digital/context.json",
                "Using custom behaviours");
        
        var canvas = manifest.Items!.Single();
        canvas.Thumbnail.Should().BeNull("No thumbnail delivery channel");
        canvas.Behavior.Should().Contain("placeholder", "Placeholder canvas for original");
        var rendering = canvas.Rendering!.Single().As<Image>();
        rendering.Should().NotBeNull("Has file delivery channel");
        rendering.Behavior.Should().Contain("original");
        rendering.Width.Should().Be(1500, "Width of origin");
        rendering.Height.Should().Be(1000, "Height of origin");
        rendering.Format.Should().Be("image/tiff", "Format of origin");
        
        var image = canvas.GetCanvasPaintingBody<Image>();
        image.Width.Should().Be(1000, "Width of static placeholder");
        image.Height.Should().Be(1000, "Height of static placeholder");
        image.Format.Should().Be("image/png", "Type of static placeholder");
        image.Service.Should().BeNull("No image service");
    }
    
    [Fact]
    public async Task BuildManifest_FileBinary()
    {
        var asset = new Asset
        {
            Id = AssetIdGenerator.GetAssetId(),
            MediaType = "application/pdf",
            ImageDeliveryChannels = "file".GenerateDeliveryChannels()
        };
        
        var manifestId = $"https://dlcs.test/iiif-manifest/{asset}";
        A.CallTo(() => builderUtils.GetFullQualifiedImagePath(asset, pathElement, A<Size>._, false))
            .Returns("https://dlcs.test/image-url/");
        A.CallTo(() => builderUtils.GetCanvasId(asset, pathElement, A<int>._))
            .Returns("https://dlcs.test/canvas/0");

        var manifest = await sut.BuildManifest(manifestId, "testLabel", asset.AsList(), pathElement,
            ManifestType.NamedQuery, CancellationToken.None);

        manifest.Id.Should().Be(manifestId);
        manifest.Thumbnail.Should().BeNull("No thumbnail delivery channel");
        manifest.Context.As<List<string>>().Should()
            .Contain("https://iiif.wellcomecollection.org/extensions/born-digital/context.json",
                "Using custom behaviours");
        
        var canvas = manifest.Items!.Single();
        canvas.Thumbnail.Should().BeNull("No thumbnail delivery channel");
        canvas.Behavior.Should().Contain("placeholder", "Placeholder canvas for original");
        var rendering = canvas.Rendering!.Single().As<ExternalResource>();
        rendering.Should().NotBeNull("Has file delivery channel");
        rendering.Behavior.Should().Contain("original");
        rendering.Format.Should().Be("application/pdf", "Format of origin");
        
        var image = canvas.GetCanvasPaintingBody<Image>();
        image.Width.Should().Be(1000, "Width of static placeholder");
        image.Height.Should().Be(1000, "Height of static placeholder");
        image.Format.Should().Be("image/png", "Type of static placeholder");
        image.Service.Should().BeNull("No image service");
    }
    
    [Fact]
    public async Task BuildManifest_FileAudio()
    {
        var asset = new Asset
        {
            Id = AssetIdGenerator.GetAssetId(),
            MediaType = "audio/mp3",
            ImageDeliveryChannels = "file".GenerateDeliveryChannels(),
            Duration = 0,
        };
        
        var manifestId = $"https://dlcs.test/iiif-manifest/{asset}";
        A.CallTo(() => builderUtils.GetFullQualifiedImagePath(asset, pathElement, A<Size>._, false))
            .Returns("https://dlcs.test/image-url/");
        A.CallTo(() => builderUtils.GetCanvasId(asset, pathElement, A<int>._))
            .Returns("https://dlcs.test/canvas/0");

        var manifest = await sut.BuildManifest(manifestId, "testLabel", asset.AsList(), pathElement,
            ManifestType.NamedQuery, CancellationToken.None);

        manifest.Id.Should().Be(manifestId);
        manifest.Thumbnail.Should().BeNull("No thumbnail delivery channel");
        manifest.Context.As<List<string>>().Should()
            .Contain("https://iiif.wellcomecollection.org/extensions/born-digital/context.json",
                "Using custom behaviours");
        
        var canvas = manifest.Items!.Single();
        canvas.Thumbnail.Should().BeNull("No thumbnail delivery channel");
        canvas.Behavior.Should().Contain("placeholder", "Placeholder canvas for original");
        var rendering = canvas.Rendering!.Single().As<Sound>();
        rendering.Duration.Should().BeNull("Duration not known");
        rendering.Should().NotBeNull("Has file delivery channel");
        rendering.Behavior.Should().Contain("original");
        rendering.Format.Should().Be("audio/mp3", "Format of origin");
        
        var image = canvas.GetCanvasPaintingBody<Image>();
        image.Width.Should().Be(1000, "Width of static placeholder");
        image.Height.Should().Be(1000, "Height of static placeholder");
        image.Format.Should().Be("image/png", "Type of static placeholder");
        image.Service.Should().BeNull("No image service");
    }
    
    [Fact]
    public async Task BuildManifest_InlineAnnotation()
    {
        var asset = GetImageAsset("iiif-img");
        asset.Adjuncts =
        [
            new Adjunct
            {
                Id = "first",
                IIIFLink = IIIFLinkType.InlineAnnotation,
                MediaType = "text/plain",
                AssetId = AssetIdGenerator.GetAssetId(),
                Asset = asset,
                Type = "AnnotationPage",
                ExternalId = new Uri("http://some.id/first")
            },
            new Adjunct
            {
                Id = "second",
                IIIFLink = IIIFLinkType.InlineAnnotation,
                MediaType = "text/plain",
                AssetId = AssetIdGenerator.GetAssetId(),
                Asset = asset,
                Type = "AnnotationPage",
                Label = new LanguageMap("en", "first"),
                Motivation = "something",
                Language = ["en"],
                Profile = "some profile",
                Origin = "http://some.id/second"
            }
        ];
        
        var manifestId = $"https://dlcs.test/iiif-manifest/{asset}";
        A.CallTo(() => builderUtils.GetFullQualifiedImagePath(asset, pathElement, A<Size>._, false))
            .Returns("https://dlcs.test/image-url/");
        A.CallTo(() => builderUtils.GetCanvasId(asset, pathElement, A<int>._))
            .Returns("https://dlcs.test/canvas/0");
        A.CallTo(() => assetPathGenerator.GetFullPathForRequest(A<BasicPathElements>._, A<bool>._, A<bool>._))
            .ReturnsLazily(c =>
            {
                var e = (BasicPathElements) c.Arguments[0];
                return $"https://dlcs.test/{e.RoutePrefix}/{e.CustomerPathValue}/{e.Space}/{e.AssetPath}";
            });

        var manifest = await sut.BuildManifest(manifestId, "testLabel", asset.AsList(), pathElement,
            ManifestType.NamedQuery, CancellationToken.None);

        manifest.Id.Should().Be(manifestId);
        var annotations = manifest.Items![0].Annotations;
        annotations.Should().HaveCount(1);
        var annotation = annotations!.First();
        annotation.Id.Should().Be($"https://dlcs.test/adjunct-annotations/99/1/{nameof(BuildManifest_InlineAnnotation)}");
        annotation.Label!.Should().BeEquivalentTo(new LanguageMap("en", "Inline annotations"));
        annotation.Items.Should().HaveCount(2);
        
        var minimalInlinePaintingAnnotation =  annotation.Items!.First().As<GeneralAnnotation>();
        minimalInlinePaintingAnnotation.Id.Should().Be($"https://dlcs.test/adjunct-annotations/99/1/{nameof(BuildManifest_InlineAnnotation)}/first");
        minimalInlinePaintingAnnotation.Motivation.Should().Be(null);
        minimalInlinePaintingAnnotation.Target.Id.Should().Be("https://dlcs.test/canvas/0");
        var minimalInlinePaintingAnnotationBody = minimalInlinePaintingAnnotation.Body!.First().As<ExternalResource>();
        minimalInlinePaintingAnnotationBody.Id.Should().Be("http://some.id/first");
        minimalInlinePaintingAnnotationBody.Format.Should().Be("text/plain");
        minimalInlinePaintingAnnotationBody.Profile.Should().BeNull();
        minimalInlinePaintingAnnotationBody.Label.Should().BeNull();
        minimalInlinePaintingAnnotationBody.Language.Should().BeNull();
        
        var fullInlinePaintingAnnotation =  annotation.Items!.Last().As<GeneralAnnotation>();
        fullInlinePaintingAnnotation.Id.Should().Be($"https://dlcs.test/adjunct-annotations/99/1/{nameof(BuildManifest_InlineAnnotation)}/second");
        fullInlinePaintingAnnotation.Motivation.Should().Be("something");
        fullInlinePaintingAnnotation.Target.Id.Should().Be("https://dlcs.test/canvas/0");
        var fullInlinePaintingAnnotationBody = fullInlinePaintingAnnotation.Body!.First().As<ExternalResource>();
        fullInlinePaintingAnnotationBody.Id.Should().Be($"https://dlcs.test/adjuncts/99/1/{nameof(BuildManifest_InlineAnnotation)}/second");
        fullInlinePaintingAnnotationBody.Format.Should().Be("text/plain");
        fullInlinePaintingAnnotationBody.Profile.Should().Be("some profile");
        fullInlinePaintingAnnotationBody.Label!.Should().BeEquivalentTo(new LanguageMap("en", "first"));
        fullInlinePaintingAnnotationBody.Language.Should().OnlyContain(l => l == "en");
    }
    
    [Fact]
    public async Task BuildManifest_NoneChannel_WithAdjuncts_CreatesCanvas()
    {
        var asset = new Asset
        {
            Id = AssetIdGenerator.GetAssetId(),
            MediaType = "example/example",
            ImageDeliveryChannels = "none".GenerateDeliveryChannels(),
            Adjuncts =
            [
                new Adjunct
                {
                    Id = "dataset",
                    IIIFLink = IIIFLinkType.SeeAlso,
                    MediaType = "application/json",
                    AssetId = AssetIdGenerator.GetAssetId(),
                    Type = "Dataset",
                    ExternalId = new Uri("http://some.id/dataset")
                }
            ]
        };

        var manifestId = $"https://dlcs.test/iiif-manifest/{asset}";
        A.CallTo(() => builderUtils.GetCanvasId(asset, pathElement, A<int>._))
            .Returns("https://dlcs.test/canvas/0");

        var manifest = await sut.BuildManifest(manifestId, "testLabel", asset.AsList(), pathElement,
            ManifestType.NamedQuery, CancellationToken.None);

        manifest.Items.Should().HaveCount(1);
        var canvas = manifest.Items!.Single();
        canvas.Items.Should().BeNull("No painting annotation for none channel");
        canvas.SeeAlso.Should().HaveCount(1);
        var seeAlso = canvas.SeeAlso!.Single();
        seeAlso.Id.Should().Be("http://some.id/dataset");
        seeAlso.Format.Should().Be("application/json");
    }

    [Fact]
    public async Task BuildManifest_NoneChannel_WithOnlyAdjunctsWithoutOriginOrExternalId_CreatesCanvas()
    {
        var assetId = AssetIdGenerator.GetAssetId();
        var asset = new Asset
        {
            Id = assetId,
            MediaType = "example/example",
            ImageDeliveryChannels = "none".GenerateDeliveryChannels(),
            Adjuncts =
            [
                new Adjunct
                {
                    Id = "empty",
                    IIIFLink = IIIFLinkType.SeeAlso,
                    MediaType = "application/json",
                    AssetId = assetId,
                    Type = "Dataset",
                }
            ]
        };

        var manifestId = $"https://dlcs.test/iiif-manifest/{asset}";
        A.CallTo(() => builderUtils.GetCanvasId(asset, pathElement, A<int>._))
            .Returns("https://dlcs.test/canvas/0");
        A.CallTo(() => assetPathGenerator.GetFullPathForRequest(A<BasicPathElements>._, A<bool>._, A<bool>._))
            .ReturnsLazily(c =>
            {
                var e = (BasicPathElements) c.Arguments[0];
                return $"https://dlcs.test/{e.RoutePrefix}/{e.CustomerPathValue}/{e.Space}/{e.AssetPath}";
            });

        var manifest = await sut.BuildManifest(manifestId, "testLabel", asset.AsList(), pathElement,
            ManifestType.NamedQuery, CancellationToken.None);

        var seeAlso = manifest.Items.Should().ContainSingle().Which.SeeAlso.Should().ContainSingle().Subject;
        seeAlso.Id.Should().Be($"https://dlcs.test/adjuncts/{assetId.Customer}/{assetId.Space}/{assetId.Asset}/empty",
            "content will be served from the platform once supplied");
    }

    [Fact]
    public async Task BuildManifest_Adjuncts_IncludesAdjunctsWithoutOriginOrExternalId()
    {
        var asset = GetImageAsset("iiif-img");
        var empty = GetHostedAdjunct(asset, "empty.xml");
        empty.Origin = null;
        asset.Adjuncts = [GetHostedAdjunct(asset, "mets.xml"), empty];
        var manifestId = SetupCanvasPaths(asset);
        A.CallTo(() => assetPathGenerator.GetFullPathForRequest(A<BasicPathElements>._, A<bool>._, A<bool>._))
            .ReturnsLazily(c =>
            {
                var e = (BasicPathElements) c.Arguments[0];
                return $"https://dlcs.test/{e.RoutePrefix}/{e.CustomerPathValue}/{e.Space}/{e.AssetPath}";
            });

        var manifest = await sut.BuildManifest(manifestId, "testLabel", asset.AsList(), pathElement,
            ManifestType.NamedQuery, CancellationToken.None);

        var seeAlso = manifest.Items!.Single().SeeAlso;
        seeAlso.Should().HaveCount(2);
        seeAlso!.Select(s => s.Id).Should().Contain(id => id!.EndsWith("/mets.xml"))
            .And.Contain(id => id!.EndsWith("/empty.xml"), "content will be served from the platform once supplied");
    }

    [Fact]
    public async Task BuildManifest_NoneChannel_WithoutAdjuncts_NoCanvas()
    {
        var asset = new Asset
        {
            Id = AssetIdGenerator.GetAssetId(),
            MediaType = "example/example",
            ImageDeliveryChannels = "none".GenerateDeliveryChannels()
        };

        var manifestId = $"https://dlcs.test/iiif-manifest/{asset}";

        var manifest = await sut.BuildManifest(manifestId, "testLabel", asset.AsList(), pathElement,
            ManifestType.NamedQuery, CancellationToken.None);

        manifest.Items.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task BuildManifest_Adjuncts_IncludeProbeService_IfAssetRequiresAuth()
    {
        var asset = GetImageAsset("iiif-img");
        asset.Roles = ["clickthrough"];
        asset.Adjuncts =
        [
            new Adjunct
            {
                Id = "mets.xml",
                IIIFLink = IIIFLinkType.SeeAlso,
                MediaType = "application/xml",
                AssetId = asset.Id,
                Asset = asset,
                Type = "Dataset",
                Origin = "s3://origin/mets.xml"
            },
            new Adjunct
            {
                Id = "annos",
                IIIFLink = IIIFLinkType.Annotations,
                MediaType = "application/json",
                AssetId = asset.Id,
                Asset = asset,
                Type = "AnnotationPage",
                Origin = "s3://origin/annos"
            },
            new Adjunct
            {
                Id = "external",
                IIIFLink = IIIFLinkType.Rendering,
                MediaType = "application/pdf",
                AssetId = asset.Id,
                Asset = asset,
                Type = "Text",
                ExternalId = new Uri("http://some.id/external")
            }
        ];

        var probeId = $"https://dlcs.test/auth/v2/probe/{asset.Id}";
        const string accessId = "https://dlcs.test/auth/v2/access/99/clickthrough";
        A.CallTo(() => authBuilder.GetAuthServices(A<DeliverableId>._, A<IReadOnlyList<string>>._,
                A<CancellationToken>._))
            .ReturnsLazily((DeliverableId deliverableId, IReadOnlyList<string> _, CancellationToken _) =>
                (IService?)new AuthProbeService2
                {
                    Id = $"https://dlcs.test/auth/v2/probe/{deliverableId}",
                    Service = [new AuthAccessService2 { Id = accessId, Profile = "active" }]
                });

        var manifestId = $"https://dlcs.test/iiif-manifest/{asset}";
        A.CallTo(() => builderUtils.GetFullQualifiedImagePath(asset, pathElement, A<Size>._, false))
            .Returns("https://dlcs.test/image-url/");
        A.CallTo(() => builderUtils.GetCanvasId(asset, pathElement, A<int>._))
            .Returns("https://dlcs.test/canvas/0");

        var manifest = await sut.BuildManifest(manifestId, "testLabel", asset.AsList(), pathElement,
            ManifestType.NamedQuery, CancellationToken.None);

        var canvas = manifest.Items!.Single();

        var seeAlsoProbe = canvas.SeeAlso!.Single().Service!.Single().As<AuthProbeService2>();
        seeAlsoProbe.Id.Should().Be($"{probeId}/mets.xml");
        seeAlsoProbe.Service!.Single().As<AuthAccessService2>().Id.Should().Be(accessId);

        var annotationsProbe = canvas.Annotations!.Single().Service!.Single().As<AuthProbeService2>();
        annotationsProbe.Id.Should().Be($"{probeId}/annos");
        annotationsProbe.Service!.Single().As<AuthAccessService2>().Id.Should().Be(accessId);

        canvas.Rendering!.Single().Service.Should().BeNull("External adjuncts are not access controlled");
    }

    [Fact]
    public async Task BuildManifest_Adjuncts_NoProbeService_IfAssetDoesNotRequireAuth()
    {
        var asset = GetImageAsset("iiif-img");
        asset.Adjuncts =
        [
            new Adjunct
            {
                Id = "mets.xml",
                IIIFLink = IIIFLinkType.SeeAlso,
                MediaType = "application/xml",
                AssetId = asset.Id,
                Asset = asset,
                Type = "Dataset",
                Origin = "s3://origin/mets.xml"
            }
        ];

        var manifestId = $"https://dlcs.test/iiif-manifest/{asset}";
        A.CallTo(() => builderUtils.GetFullQualifiedImagePath(asset, pathElement, A<Size>._, false))
            .Returns("https://dlcs.test/image-url/");
        A.CallTo(() => builderUtils.GetCanvasId(asset, pathElement, A<int>._))
            .Returns("https://dlcs.test/canvas/0");

        var manifest = await sut.BuildManifest(manifestId, "testLabel", asset.AsList(), pathElement,
            ManifestType.NamedQuery, CancellationToken.None);

        manifest.Items!.Single().SeeAlso!.Single().Service.Should().BeNull();
        A.CallTo(() => authBuilder.GetAuthServices(A<DeliverableId>._, A<IReadOnlyList<string>>._,
            A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task BuildManifest_Adjuncts_UseProbeServiceFromAuthService_IfSameRolesAsAsset()
    {
        var asset = GetImageAsset("iiif-img");
        asset.Roles = ["clickthrough"];
        asset.Adjuncts = [GetHostedAdjunct(asset, "mets.xml")];

        A.CallTo(() => authBuilder.GetAuthServices(asset.Id, A<IReadOnlyList<string>>._,
                A<CancellationToken>._))
            .Returns(new AuthProbeService2
            {
                Id = $"https://dlcs.test/auth/v2/probe/{asset.Id}",
                Service = [new AuthAccessService2 { Id = "https://dlcs.test/auth/v2/access/99/clickthrough" }]
            });

        // Probe id is whatever the auth service returns, it isn't derived from the asset's probe id
        const string adjunctProbeId = "https://dlcs.test/some/other/probe/format";
        A.CallTo(() => authBuilder.GetAuthServices(new DeliverableId(asset.Id, "mets.xml"),
                A<IReadOnlyList<string>>.That.IsSameSequenceAs(new[] { "clickthrough" }), A<CancellationToken>._))
            .Returns(new AuthProbeService2
            {
                Id = adjunctProbeId,
                Service = [new AuthAccessService2 { Id = "https://dlcs.test/auth/v2/access/99/clickthrough" }]
            });
        var manifestId = SetupCanvasPaths(asset);

        var manifest = await sut.BuildManifest(manifestId, "testLabel", asset.AsList(), pathElement,
            ManifestType.NamedQuery, CancellationToken.None);

        manifest.Items!.Single().SeeAlso!.Single().Service!.Single().As<AuthProbeService2>().Id.Should()
            .Be(adjunctProbeId);
        manifest.Services!.OfType<AuthAccessService2>().Should().ContainSingle("access services are distinct");
    }

    [Fact]
    public async Task BuildManifest_Adjuncts_RequestOwnProbeService_IfDifferentRoles()
    {
        var asset = GetImageAsset("iiif-img");
        asset.Roles = ["clickthrough"];
        var adjunct = GetHostedAdjunct(asset, "mets.xml");
        adjunct.Asset = new Asset { Roles = ["other-role"] };
        asset.Adjuncts = [adjunct];

        const string assetAccessId = "https://dlcs.test/auth/v2/access/99/clickthrough";
        const string adjunctAccessId = "https://dlcs.test/auth/v2/access/99/other";
        A.CallTo(() => authBuilder.GetAuthServices(asset.Id, A<IReadOnlyList<string>>._,
                A<CancellationToken>._))
            .Returns(new AuthProbeService2
            {
                Id = $"https://dlcs.test/auth/v2/probe/{asset.Id}",
                Service = [new AuthAccessService2 { Id = assetAccessId }]
            });
        var adjunctDeliverableId = new DeliverableId(asset.Id, "mets.xml");
        A.CallTo(() => authBuilder.GetAuthServices(adjunctDeliverableId,
                A<IReadOnlyList<string>>.That.IsSameSequenceAs(new[] { "other-role" }), A<CancellationToken>._))
            .Returns(new AuthProbeService2
            {
                Id = $"https://dlcs.test/auth/v2/probe/{asset.Id}/mets.xml",
                Service = [new AuthAccessService2 { Id = adjunctAccessId }]
            });
        var manifestId = SetupCanvasPaths(asset);

        var manifest = await sut.BuildManifest(manifestId, "testLabel", asset.AsList(), pathElement,
            ManifestType.NamedQuery, CancellationToken.None);

        var adjunctProbe = manifest.Items!.Single().SeeAlso!.Single().Service!.Single().As<AuthProbeService2>();
        adjunctProbe.Id.Should().Be($"https://dlcs.test/auth/v2/probe/{asset.Id}/mets.xml");
        adjunctProbe.Service!.Single().As<AuthAccessService2>().Id.Should().Be(adjunctAccessId);
        manifest.Services!.OfType<AuthAccessService2>().Select(s => s.Id).Should()
            .BeEquivalentTo(assetAccessId, adjunctAccessId);
    }

    [Fact]
    public async Task BuildManifest_Adjuncts_IncludeProbeService_IfOnlyAdjunctRequiresAuth()
    {
        var asset = GetImageAsset("iiif-img");
        var adjunct = GetHostedAdjunct(asset, "mets.xml");
        adjunct.Asset = new Asset { Roles = ["clickthrough"] };
        asset.Adjuncts = [adjunct];

        const string accessId = "https://dlcs.test/auth/v2/access/99/clickthrough";
        A.CallTo(() => authBuilder.GetAuthServices(new DeliverableId(asset.Id, "mets.xml"),
                A<IReadOnlyList<string>>._, A<CancellationToken>._))
            .Returns(new AuthProbeService2
            {
                Id = $"https://dlcs.test/auth/v2/probe/{asset.Id}/mets.xml",
                Service = [new AuthAccessService2 { Id = accessId }]
            });
        var manifestId = SetupCanvasPaths(asset);

        var manifest = await sut.BuildManifest(manifestId, "testLabel", asset.AsList(), pathElement,
            ManifestType.NamedQuery, CancellationToken.None);

        manifest.Context.As<List<string>>().Should().Contain("http://iiif.io/api/auth/2/context.json");
        manifest.Services!.OfType<AuthAccessService2>().Single().Id.Should().Be(accessId);
        manifest.Items!.Single().SeeAlso!.Single().Service.Should().ContainSingle();
    }

    [Fact]
    public async Task BuildManifest_OrdersAccessServices_ExternalFirst_ThenById()
    {
        var clickthroughAsset = GetImageAsset("iiif-img");
        clickthroughAsset.Roles = ["clickthrough"];
        var ipAsset = GetImageAsset("iiif-img");
        ipAsset.Id = AssetIdGenerator.GetAssetId(assetPostfix: "-ip");
        ipAsset.Roles = ["ip:reading-room"];

        const string activeAccessId = "https://dlcs.test/auth/v2/access/99/a-clickthrough";
        const string externalAccessId = "https://dlcs.test/auth/v2/access/99/z-reading-room";
        const string otherActiveAccessId = "https://dlcs.test/auth/v2/access/99/b-oidc";
        A.CallTo(() => authBuilder.GetAuthServices(clickthroughAsset.Id, A<IReadOnlyList<string>>._,
                A<CancellationToken>._))
            .Returns(new AuthProbeService2
            {
                Id = $"https://dlcs.test/auth/v2/probe/{clickthroughAsset.Id}",
                Service =
                [
                    new AuthAccessService2 { Id = otherActiveAccessId, Profile = AuthAccessService2.ActiveProfile },
                    new AuthAccessService2 { Id = activeAccessId, Profile = AuthAccessService2.ActiveProfile }
                ]
            });
        A.CallTo(() => authBuilder.GetAuthServices(ipAsset.Id, A<IReadOnlyList<string>>._,
                A<CancellationToken>._))
            .Returns(new AuthProbeService2
            {
                Id = $"https://dlcs.test/auth/v2/probe/{ipAsset.Id}",
                Service =
                [
                    new AuthAccessService2 { Id = externalAccessId, Profile = AuthAccessService2.ExternalProfile },
                    new AuthAccessService2 { Id = activeAccessId, Profile = AuthAccessService2.ActiveProfile }
                ]
            });
        var manifestId = SetupCanvasPaths(clickthroughAsset);
        SetupCanvasPaths(ipAsset);

        var manifest = await sut.BuildManifest(manifestId, "testLabel", [clickthroughAsset, ipAsset], pathElement,
            ManifestType.NamedQuery, CancellationToken.None);

        manifest.Services!.OfType<AuthAccessService2>().Select(s => s.Id).Should()
            .ContainInOrder(externalAccessId, activeAccessId, otherActiveAccessId)
            .And.HaveCount(3);
    }

    private string SetupCanvasPaths(Asset asset)
    {
        A.CallTo(() => builderUtils.GetFullQualifiedImagePath(asset, pathElement, A<Size>._, false))
            .Returns("https://dlcs.test/image-url/");
        A.CallTo(() => builderUtils.GetCanvasId(asset, pathElement, A<int>._))
            .Returns("https://dlcs.test/canvas/0");
        return $"https://dlcs.test/iiif-manifest/{asset}";
    }

    private static Adjunct GetHostedAdjunct(Asset asset, string id) =>
        new()
        {
            Id = id,
            IIIFLink = IIIFLinkType.SeeAlso,
            MediaType = "application/xml",
            AssetId = asset.Id,
            Asset = asset,
            Type = "Dataset",
            Origin = $"s3://origin/{id}"
        };

    private static Asset GetImageAsset(string deliveryChannels) =>
        new()
        {
            Id = AssetIdGenerator.GetAssetId(),
            MediaType = "image/tiff",
            Width = 1500,
            Height = 1000,
            ImageDeliveryChannels = deliveryChannels.GenerateDeliveryChannels()
        };
}

