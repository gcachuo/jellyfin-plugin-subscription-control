using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EasyMovie.Plugin.Configuration;
using EasyMovie.Plugin.Playback;
using FluentAssertions;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace EasyMovie.Plugin.Tests.Playback;

public class RetryDetectionServiceTests
{
    [Fact]
    public async Task OnPlaybackStopped_PluginPrerollVideo_DoesNotRecordShortStop()
    {
        var sessionManager = new Mock<ISessionManager>();
        var config = new PluginConfiguration
        {
            RetryShortStopThresholdSeconds = 10
        };
        var tracker = new RetryTracker(new Mock<ILogger<RetryTracker>>().Object, () => config);
        var logger = new Mock<ILogger<RetryDetectionService>>().Object;
        var videoLibrary = new Mock<IPrerollVideoLibraryService>();
        videoLibrary
            .Setup(v => v.IsPluginVideo("/media/Preroll/expiring.mp4", config))
            .Returns(true);

        EventHandler<PlaybackStopEventArgs>? stoppedHandler = null;
        sessionManager
            .SetupAdd(s => s.PlaybackStopped += It.IsAny<EventHandler<PlaybackStopEventArgs>>())
            .Callback<EventHandler<PlaybackStopEventArgs>>(h => stoppedHandler = h);

        using var service = new RetryDetectionService(
            sessionManager.Object,
            tracker,
            logger,
            () => config,
            videoLibrary.Object);

        await service.StartAsync(CancellationToken.None);

        var userId = Guid.NewGuid();
        var deviceId = "device-preroll";
        var args = new PlaybackStopEventArgs
        {
            Item = new Video { Id = Guid.NewGuid(), Name = "expiring", Path = "/media/Preroll/expiring.mp4" },
            Users = new List<User> { new("test", "Test", "User") { Id = userId } },
            DeviceId = deviceId,
            PlaybackPositionTicks = TimeSpan.FromMilliseconds(968).Ticks
        };

        stoppedHandler.Should().NotBeNull();
        stoppedHandler!(sessionManager.Object, args);
        stoppedHandler!(sessionManager.Object, args);
        stoppedHandler!(sessionManager.Object, args);

        tracker.IsUnstable(userId, deviceId).Should().BeFalse();
    }
}
