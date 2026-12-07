using System;
using System.IO;
using EasyMovie.Plugin.Configuration;
using EasyMovie.Plugin.Playback;
using FluentAssertions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace EasyMovie.Plugin.Tests.Playback;

public class PrerollVideoLibraryServiceTests
{
    [Fact]
    public void IsPluginVideo_RecognizesAllConfiguredPathsIncludingTrial_CaseInsensitive()
    {
        var service = CreateService(new Mock<ILibraryManager>());
        var config = new PluginConfiguration
        {
            Videos = new PluginConfiguration.VideoPaths
            {
                Active = "/media/active.mp4",
                Expiring = "/media/expiring.mp4",
                Expired = "/media/expired.mp4",
                Courtesy = "/media/courtesy.mp4",
                Trial = "/media/trial.mp4"
            }
        };

        service.IsPluginVideo("/MEDIA/TRIAL.MP4", config).Should().BeTrue();
        service.IsPluginVideo("/media/active.mp4", config).Should().BeTrue();
        service.IsPluginVideo("/media/other.mp4", config).Should().BeFalse();
        service.IsPluginVideo(null, config).Should().BeFalse();
    }

    [Fact]
    public void GetOrCreateLibraryItem_CachesItemIdAndAvoidsRepeatedFindByPath()
    {
        var libraryManager = new Mock<ILibraryManager>();
        var video = new Video { Id = Guid.NewGuid(), Path = "/media/intro.mp4" };
        libraryManager.Setup(m => m.FindByPath("/media/intro.mp4", false)).Returns(video);
        libraryManager.Setup(m => m.GetItemById(video.Id)).Returns(video);

        var service = CreateService(libraryManager);

        var first = service.GetOrCreateLibraryItem("/media/intro.mp4");
        var second = service.GetOrCreateLibraryItem("/media/intro.mp4");

        first.Should().BeSameAs(video);
        second.Should().BeSameAs(video);
        libraryManager.Verify(m => m.FindByPath("/media/intro.mp4", false), Times.Once);
        libraryManager.Verify(m => m.GetItemById(video.Id), Times.Once);
    }

    [Fact]
    public void GetOrCreateLibraryItem_InvalidatesCacheWhenLibraryItemMissing()
    {
        var libraryManager = new Mock<ILibraryManager>();
        var oldId = Guid.NewGuid();
        var oldVideo = new Video { Id = oldId, Path = "/media/intro.mp4" };
        var newVideo = new Video { Id = Guid.NewGuid(), Path = "/media/intro.mp4" };

        libraryManager.SetupSequence(m => m.FindByPath("/media/intro.mp4", false))
            .Returns(oldVideo)
            .Returns(newVideo);
        libraryManager.Setup(m => m.GetItemById(oldId)).Returns((BaseItem?)null);

        var service = CreateService(libraryManager);

        var first = service.GetOrCreateLibraryItem("/media/intro.mp4");
        var second = service.GetOrCreateLibraryItem("/media/intro.mp4");

        first.Should().BeSameAs(oldVideo);
        second.Should().BeSameAs(newVideo);
        libraryManager.Verify(m => m.FindByPath("/media/intro.mp4", false), Times.Exactly(2));
    }

    [Fact]
    public void GetIndexedPluginVideoIds_ReturnsUniqueIdsForConfiguredVideos()
    {
        var libraryManager = new Mock<ILibraryManager>();
        var activeVideo = new Video { Id = Guid.NewGuid(), Path = "/media/active.mp4" };
        var trialVideo = new Video { Id = Guid.NewGuid(), Path = "/media/trial.mp4" };
        libraryManager.Setup(m => m.FindByPath("/media/active.mp4", false)).Returns(activeVideo);
        libraryManager.Setup(m => m.FindByPath("/media/trial.mp4", false)).Returns(trialVideo);

        var service = CreateService(libraryManager);
        var config = new PluginConfiguration
        {
            Videos = new PluginConfiguration.VideoPaths
            {
                Active = "/media/active.mp4",
                Trial = "/media/trial.mp4",
                Courtesy = "/media/active.mp4"
            }
        };

        var ids = service.GetIndexedPluginVideoIds(config);

        ids.Should().BeEquivalentTo(new[] { activeVideo.Id, trialVideo.Id });
    }

    [Fact]
    public void WarmUp_PreIndexesExistingFilesAndIgnoresMissingOnes()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"easymovie-test-{Guid.NewGuid():N}.mp4");
        File.WriteAllBytes(tempFile, [0x00]);
        try
        {
            var libraryManager = new Mock<ILibraryManager>();
            libraryManager.Setup(m => m.FindByPath(It.IsAny<string>(), false)).Returns((BaseItem?)null);

            var service = CreateService(libraryManager);
            var config = new PluginConfiguration
            {
                Videos = new PluginConfiguration.VideoPaths
                {
                    Active = tempFile,
                    Expired = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.mp4")
                }
            };

            service.WarmUp(config);

            libraryManager.Verify(m => m.CreateItem(It.Is<Video>(v => v.Path == tempFile), null), Times.Once);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    private static PrerollVideoLibraryService CreateService(Mock<ILibraryManager> libraryManager)
    {
        var configProvider = new Mock<IPrerollConfigurationProvider>();
        return new PrerollVideoLibraryService(
            libraryManager.Object,
            configProvider.Object,
            new Mock<ILogger<PrerollVideoLibraryService>>().Object);
    }
}
