using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using EasyMovie.Plugin.Api;
using EasyMovie.Plugin.Configuration;
using EasyMovie.Plugin.Models;
using EasyMovie.Plugin.Playback;
using FluentAssertions;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using Xunit;

namespace EasyMovie.Plugin.Tests.Playback;

public class PlaybackInterceptorTests
{
    [Fact]
    public async Task OnPlaybackStart_ExpiredUserWithSessionId_SendsStopCommandUsingEventSessionId()
    {
        var sessionManager = new Mock<ISessionManager>();
        var videoLibrary = new Mock<IPrerollVideoLibraryService>();
        var config = new PluginConfiguration
        {
            ApiUrl = "http://test.com/api",
            CacheDurationMinutes = 0
        };
        var subscriptionClient = CreateSubscriptionClient("expired");
        var logger = new Mock<ILogger<PlaybackInterceptor>>().Object;

        var stopSent = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<PlaybackProgressEventArgs>? startHandler = null;
        sessionManager
            .SetupAdd(s => s.PlaybackStart += It.IsAny<EventHandler<PlaybackProgressEventArgs>>())
            .Callback<EventHandler<PlaybackProgressEventArgs>>(h => startHandler = h);
        sessionManager
            .Setup(s => s.SendPlaystateCommand(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.Is<PlaystateRequest>(r => r.Command == PlaystateCommand.Stop),
                It.IsAny<CancellationToken>()))
            .Callback<string, string, PlaystateRequest, CancellationToken>((sessionId, _, _, _) =>
                stopSent.TrySetResult(sessionId))
            .Returns(Task.CompletedTask);

        using var interceptor = new PlaybackInterceptor(
            sessionManager.Object,
            videoLibrary.Object,
            subscriptionClient,
            logger,
            () => config);

        await interceptor.StartAsync(CancellationToken.None);

        var session = new SessionInfo(sessionManager.Object, new Mock<ILogger>().Object)
        {
            Id = "roku-session-123"
        };
        var args = new PlaybackProgressEventArgs
        {
            Session = session,
            Item = new Video { Id = Guid.NewGuid(), Name = "Movie", Path = "/media/movies/movie.mkv" },
            Users = new List<User> { new("expireduser", "Expired", "User") { Id = Guid.NewGuid() } },
            ClientName = "Jellyfin Roku",
            DeviceId = "roku-device-1"
        };

        startHandler.Should().NotBeNull();
        startHandler!(sessionManager.Object, args);

        var completed = await Task.WhenAny(stopSent.Task, Task.Delay(TimeSpan.FromSeconds(3)));
        completed.Should().Be(stopSent.Task);
        (await stopSent.Task).Should().Be("roku-session-123");

        sessionManager.Verify(s => s.GetSession(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task OnPlaybackProgress_ExpiredUser_SendsStopWithThrottling()
    {
        var sessionManager = new Mock<ISessionManager>();
        var videoLibrary = new Mock<IPrerollVideoLibraryService>();
        var config = new PluginConfiguration
        {
            ApiUrl = "http://test.com/api",
            CacheDurationMinutes = 0
        };
        var subscriptionClient = CreateSubscriptionClient("expired");
        var logger = new Mock<ILogger<PlaybackInterceptor>>().Object;

        var stopCount = 0;
        var firstStop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<PlaybackProgressEventArgs>? progressHandler = null;
        sessionManager
            .SetupAdd(s => s.PlaybackProgress += It.IsAny<EventHandler<PlaybackProgressEventArgs>>())
            .Callback<EventHandler<PlaybackProgressEventArgs>>(h => progressHandler = h);
        sessionManager
            .Setup(s => s.SendPlaystateCommand(
                "roku-session-456",
                "roku-session-456",
                It.Is<PlaystateRequest>(r => r.Command == PlaystateCommand.Stop),
                It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                Interlocked.Increment(ref stopCount);
                firstStop.TrySetResult(true);
            })
            .Returns(Task.CompletedTask);

        using var interceptor = new PlaybackInterceptor(
            sessionManager.Object,
            videoLibrary.Object,
            subscriptionClient,
            logger,
            () => config);

        await interceptor.StartAsync(CancellationToken.None);

        var session = new SessionInfo(sessionManager.Object, new Mock<ILogger>().Object)
        {
            Id = "roku-session-456"
        };
        var args = new PlaybackProgressEventArgs
        {
            Session = session,
            Item = new Video { Id = Guid.NewGuid(), Name = "Movie", Path = "/media/movies/movie.mkv" },
            Users = new List<User> { new("expireduser", "Expired", "User") { Id = Guid.NewGuid() } },
            ClientName = "Jellyfin Roku",
            DeviceId = "roku-device-2"
        };

        progressHandler.Should().NotBeNull();
        progressHandler!(sessionManager.Object, args);

        var completed = await Task.WhenAny(firstStop.Task, Task.Delay(TimeSpan.FromSeconds(3)));
        completed.Should().Be(firstStop.Task);

        // Second immediate progress event must be throttled
        progressHandler!(sessionManager.Object, args);
        await Task.Delay(200);

        stopCount.Should().Be(1);
        sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task OnPlaybackStart_NullSessionAndNullGetSession_DoesNotThrow()
    {
        var sessionManager = new Mock<ISessionManager>();
        var videoLibrary = new Mock<IPrerollVideoLibraryService>();
        var config = new PluginConfiguration
        {
            ApiUrl = "http://test.com/api",
            CacheDurationMinutes = 0
        };
        var subscriptionClient = CreateSubscriptionClient("expired");
        var logger = new Mock<ILogger<PlaybackInterceptor>>().Object;

        EventHandler<PlaybackProgressEventArgs>? startHandler = null;
        sessionManager
            .SetupAdd(s => s.PlaybackStart += It.IsAny<EventHandler<PlaybackProgressEventArgs>>())
            .Callback<EventHandler<PlaybackProgressEventArgs>>(h => startHandler = h);
        sessionManager
            .Setup(s => s.GetSession(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Returns((SessionInfo)null!);

        using var interceptor = new PlaybackInterceptor(
            sessionManager.Object,
            videoLibrary.Object,
            subscriptionClient,
            logger,
            () => config);

        await interceptor.StartAsync(CancellationToken.None);

        var args = new PlaybackProgressEventArgs
        {
            Session = null,
            Item = new Video { Id = Guid.NewGuid(), Name = "Movie", Path = "/media/movies/movie.mkv" },
            Users = new List<User> { new("expireduser", "Expired", "User") { Id = Guid.NewGuid() } },
            ClientName = "Jellyfin Roku",
            DeviceId = "missing-device"
        };

        var act = async () =>
        {
            startHandler!(sessionManager.Object, args);
            await Task.Delay(200);
        };

        await act.Should().NotThrowAsync();
        sessionManager.Verify(
            s => s.SendPlaystateCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PlaystateRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private static SubscriptionClient CreateSubscriptionClient(string status)
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        var handlerMock = new Mock<HttpMessageHandler>();
        handlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent(JsonSerializer.Serialize(new SubscriptionStatus { Status = status }))
            });

        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock
            .Setup(f => f.CreateClient(NamedClient.Default))
            .Returns(() => new HttpClient(handlerMock.Object));

        return new SubscriptionClient(cache, factoryMock.Object, new Mock<ILogger<SubscriptionClient>>().Object);
    }
}
