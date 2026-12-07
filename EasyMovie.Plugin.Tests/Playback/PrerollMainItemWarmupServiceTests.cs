using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EasyMovie.Plugin.Playback;
using FluentAssertions;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace EasyMovie.Plugin.Tests.Playback;

public class PrerollMainItemWarmupServiceTests
{
    [Fact]
    public void TriggerWarmUp_DeduplicatesWithinCooldownWindow()
    {
        var mediaSourceManager = new Mock<IMediaSourceManager>();
        mediaSourceManager
            .Setup(m => m.GetPlaybackMediaSources(It.IsAny<BaseItem>(), It.IsAny<User>(), true, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<MediaSourceInfo>());

        var service = new PrerollMainItemWarmupService(
            mediaSourceManager.Object,
            new Mock<ILogger<PrerollMainItemWarmupService>>().Object);

        var item = new Video { Id = Guid.NewGuid(), Name = "Movie" };
        var user = new User("test", "Test", "User");

        var first = service.TriggerWarmUp(item, user);
        var second = service.TriggerWarmUp(item, user);

        first.Should().BeTrue();
        second.Should().BeFalse();
    }

    [Fact]
    public async Task WarmUpAsync_CallsGetPlaybackMediaSourcesWithAllowMediaProbeTrue()
    {
        var mediaSourceManager = new Mock<IMediaSourceManager>();
        mediaSourceManager
            .Setup(m => m.GetPlaybackMediaSources(It.IsAny<BaseItem>(), It.IsAny<User>(), true, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MediaSourceInfo>());

        var service = new PrerollMainItemWarmupService(
            mediaSourceManager.Object,
            new Mock<ILogger<PrerollMainItemWarmupService>>().Object);

        var item = new Video { Id = Guid.NewGuid(), Name = "Movie" };
        var user = new User("test", "Test", "User");

        await service.WarmUpAsync(item, user);

        mediaSourceManager.Verify(
            m => m.GetPlaybackMediaSources(item, user, true, false, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task WarmUpAsync_SwallowsExceptionsGracefully()
    {
        var mediaSourceManager = new Mock<IMediaSourceManager>();
        mediaSourceManager
            .Setup(m => m.GetPlaybackMediaSources(It.IsAny<BaseItem>(), It.IsAny<User>(), true, false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("probe failed"));

        var service = new PrerollMainItemWarmupService(
            mediaSourceManager.Object,
            new Mock<ILogger<PrerollMainItemWarmupService>>().Object);

        var item = new Video { Id = Guid.NewGuid(), Name = "Movie" };
        var user = new User("test", "Test", "User");

        var act = () => service.WarmUpAsync(item, user);
        await act.Should().NotThrowAsync();
    }
}
