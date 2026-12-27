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
using Xunit.Abstractions;

namespace EasyMovie.Plugin.Tests.Playback;

public class PlaybackInterceptorTests
{
    private readonly ITestOutputHelper _output;

    public PlaybackInterceptorTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task TuzmerobScenario_RokuPlaybackWithApiTimeout_UsesStaleExpiredAndStopsPlayback()
    {
        // Arrange: real incident parameters (tuzmerob@gmail.com / Jellyfin Roku 3.2.5)
        var userId = Guid.Parse("51f3b7c3-08c9-4aa4-b99c-176bd0bcc50b");
        var user = new User("tuzmerob@gmail.com", "Tuzmerob", "User") { Id = userId };
        var sessionManager = new Mock<ISessionManager>();
        var videoLibrary = new Mock<IPrerollVideoLibraryService>();
        var config = new PluginConfiguration
        {
            ApiUrl = "https://easymovie.lat/api/subscription.php",
            ApiTimeoutSeconds = 5,
            CacheDurationMinutes = 0
        };

        var apiCalls = 0;
        var cache = new MemoryCache(new MemoryCacheOptions());
        var handlerMock = new Mock<HttpMessageHandler>();
        handlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>((_, _) =>
            {
                apiCalls++;
                if (apiCalls == 1)
                {
                    return Task.FromResult(new HttpResponseMessage
                    {
                        StatusCode = HttpStatusCode.OK,
                        Content = new StringContent(JsonSerializer.Serialize(new SubscriptionStatus
                        {
                            Status = "expired",
                            Email = "tuzmerob@gmail.com"
                        }))
                    });
                }

                // Simulate cold-cache latency timeout on subsequent check
                return Task.FromException<HttpResponseMessage>(new TaskCanceledException("Simulated 13s API timeout"));
            });

        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock
            .Setup(f => f.CreateClient(NamedClient.Default))
            .Returns(() => new HttpClient(handlerMock.Object));

        var subscriptionClient = new SubscriptionClient(
            cache,
            factoryMock.Object,
            new Mock<ILogger<SubscriptionClient>>().Object);

        var stopCount = 0;
        var firstStop = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<PlaybackProgressEventArgs>? startHandler = null;
        EventHandler<PlaybackProgressEventArgs>? progressHandler = null;

        sessionManager
            .SetupAdd(s => s.PlaybackStart += It.IsAny<EventHandler<PlaybackProgressEventArgs>>())
            .Callback<EventHandler<PlaybackProgressEventArgs>>(h => startHandler = h);
        sessionManager
            .SetupAdd(s => s.PlaybackProgress += It.IsAny<EventHandler<PlaybackProgressEventArgs>>())
            .Callback<EventHandler<PlaybackProgressEventArgs>>(h => progressHandler = h);
        sessionManager
            .Setup(s => s.SendPlaystateCommand(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.Is<PlaystateRequest>(r => r.Command == PlaystateCommand.Stop),
                It.IsAny<CancellationToken>()))
            .Callback<string, string, PlaystateRequest, CancellationToken>((sessionId, _, _, _) =>
            {
                Interlocked.Increment(ref stopCount);
                firstStop.TrySetResult(sessionId);
            })
            .Returns(Task.CompletedTask);

        using var interceptor = new PlaybackInterceptor(
            sessionManager.Object,
            videoLibrary.Object,
            subscriptionClient,
            new Mock<ILogger<PlaybackInterceptor>>().Object,
            () => config);

        await interceptor.StartAsync(CancellationToken.None);

        // Act 1: warm last-known status as expired
        var initialStatus = await subscriptionClient.GetStatusAsync(user, config, CancellationToken.None);
        _output.WriteLine($"[1] Initial API call -> Status={initialStatus.Status}, IsExpired={initialStatus.IsExpired}, Cached={initialStatus.Cached}, FailSafe={initialStatus.FailSafe}");

        // Act 2: Roku starts playback without calling GetIntros while API times out
        var session = new SessionInfo(sessionManager.Object, new Mock<ILogger>().Object)
        {
            Id = "roku-tuzmerob-session"
        };
        var args = new PlaybackProgressEventArgs
        {
            Session = session,
            Item = new Video { Id = Guid.NewGuid(), Name = "La posesión de la momia", Path = "/media/movies/la-posesion-de-la-momia.mkv" },
            Users = new List<User> { user },
            ClientName = "Jellyfin Roku 3.2.5",
            DeviceId = "roku-tuzmerob-device"
        };

        startHandler!(sessionManager.Object, args);
        var completed = await Task.WhenAny(firstStop.Task, Task.Delay(TimeSpan.FromSeconds(3)));
        completed.Should().Be(firstStop.Task);
        var stoppedSessionId = await firstStop.Task;

        // Act 3: immediate PlaybackProgress must be throttled
        progressHandler!(sessionManager.Object, args);
        await Task.Delay(200);

        _output.WriteLine($"[2] PlaybackStart during API timeout -> StoppedSessionId={stoppedSessionId}, StopCount={stopCount}, ApiCalls={apiCalls}");

        // Assert
        initialStatus.IsExpired.Should().BeTrue();
        stoppedSessionId.Should().Be("roku-tuzmerob-session");
        stopCount.Should().Be(1);
        apiCalls.Should().Be(2);
        sessionManager.Verify(s => s.GetSession(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }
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

    [Fact]
    public async Task OnPlaybackProgress_ActiveUserBurst_QueriesApiOnlyOncePerCooldownWindow()
    {
        var sessionManager = new Mock<ISessionManager>();
        var videoLibrary = new Mock<IPrerollVideoLibraryService>();
        var config = new PluginConfiguration
        {
            ApiUrl = "http://test.com/api",
            CacheDurationMinutes = 0
        };

        var apiCalls = 0;
        var handlerMock = new Mock<HttpMessageHandler>();
        handlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Returns(async (HttpRequestMessage _, CancellationToken _) =>
            {
                Interlocked.Increment(ref apiCalls);
                await Task.Delay(50);
                return new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent(JsonSerializer.Serialize(new SubscriptionStatus { Status = "active" }))
                };
            });

        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock
            .Setup(f => f.CreateClient(NamedClient.Default))
            .Returns(() => new HttpClient(handlerMock.Object));

        var subscriptionClient = new SubscriptionClient(
            new MemoryCache(new MemoryCacheOptions()),
            factoryMock.Object,
            new Mock<ILogger<SubscriptionClient>>().Object);

        EventHandler<PlaybackProgressEventArgs>? progressHandler = null;
        sessionManager
            .SetupAdd(s => s.PlaybackProgress += It.IsAny<EventHandler<PlaybackProgressEventArgs>>())
            .Callback<EventHandler<PlaybackProgressEventArgs>>(h => progressHandler = h);

        using var interceptor = new PlaybackInterceptor(
            sessionManager.Object,
            videoLibrary.Object,
            subscriptionClient,
            new Mock<ILogger<PlaybackInterceptor>>().Object,
            () => config);

        await interceptor.StartAsync(CancellationToken.None);

        var session = new SessionInfo(sessionManager.Object, new Mock<ILogger>().Object)
        {
            Id = "active-burst-session"
        };
        var args = new PlaybackProgressEventArgs
        {
            Session = session,
            Item = new Video { Id = Guid.NewGuid(), Name = "Movie", Path = "/media/movies/movie.mkv" },
            Users = new List<User> { new("activeuser", "Active", "User") { Id = Guid.NewGuid() } },
            ClientName = "Jellyfin Web",
            DeviceId = "web-device-1"
        };

        progressHandler.Should().NotBeNull();
        for (var i = 0; i < 5; i++)
        {
            progressHandler!(sessionManager.Object, args);
        }

        await Task.Delay(300);

        apiCalls.Should().Be(1);
    }

    [Fact]
    public async Task OnPlaybackProgress_ExpiredUserBurst_QueriesApiAndStopsOnlyOncePerCooldownWindow()
    {
        var sessionManager = new Mock<ISessionManager>();
        var videoLibrary = new Mock<IPrerollVideoLibraryService>();
        var config = new PluginConfiguration
        {
            ApiUrl = "http://test.com/api",
            CacheDurationMinutes = 0
        };

        var apiCalls = 0;
        var stopCount = 0;
        var handlerMock = new Mock<HttpMessageHandler>();
        handlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Returns(async (HttpRequestMessage _, CancellationToken _) =>
            {
                Interlocked.Increment(ref apiCalls);
                await Task.Delay(50);
                return new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent(JsonSerializer.Serialize(new SubscriptionStatus { Status = "expired" }))
                };
            });

        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock
            .Setup(f => f.CreateClient(NamedClient.Default))
            .Returns(() => new HttpClient(handlerMock.Object));

        var subscriptionClient = new SubscriptionClient(
            new MemoryCache(new MemoryCacheOptions()),
            factoryMock.Object,
            new Mock<ILogger<SubscriptionClient>>().Object);

        EventHandler<PlaybackProgressEventArgs>? progressHandler = null;
        sessionManager
            .SetupAdd(s => s.PlaybackProgress += It.IsAny<EventHandler<PlaybackProgressEventArgs>>())
            .Callback<EventHandler<PlaybackProgressEventArgs>>(h => progressHandler = h);
        sessionManager
            .Setup(s => s.SendPlaystateCommand(
                "expired-burst-session",
                "expired-burst-session",
                It.Is<PlaystateRequest>(r => r.Command == PlaystateCommand.Stop),
                It.IsAny<CancellationToken>()))
            .Callback(() => Interlocked.Increment(ref stopCount))
            .Returns(Task.CompletedTask);

        using var interceptor = new PlaybackInterceptor(
            sessionManager.Object,
            videoLibrary.Object,
            subscriptionClient,
            new Mock<ILogger<PlaybackInterceptor>>().Object,
            () => config);

        await interceptor.StartAsync(CancellationToken.None);

        var session = new SessionInfo(sessionManager.Object, new Mock<ILogger>().Object)
        {
            Id = "expired-burst-session"
        };
        var args = new PlaybackProgressEventArgs
        {
            Session = session,
            Item = new Video { Id = Guid.NewGuid(), Name = "Movie", Path = "/media/movies/movie.mkv" },
            Users = new List<User> { new("expireduser", "Expired", "User") { Id = Guid.NewGuid() } },
            ClientName = "Jellyfin Roku",
            DeviceId = "roku-device-burst"
        };

        progressHandler.Should().NotBeNull();
        for (var i = 0; i < 5; i++)
        {
            progressHandler!(sessionManager.Object, args);
        }

        await Task.Delay(300);

        apiCalls.Should().Be(1);
        stopCount.Should().Be(1);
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
