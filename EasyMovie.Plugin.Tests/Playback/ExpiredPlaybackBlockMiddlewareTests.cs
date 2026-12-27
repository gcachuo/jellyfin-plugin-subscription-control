using System;
using System.Collections.Generic;
using System.IO;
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
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Moq;
using Moq.Protected;
using Xunit;

namespace EasyMovie.Plugin.Tests.Playback;

public class ExpiredPlaybackBlockMiddlewareTests : IDisposable
{
    private readonly string _tempExpiredFile;

    public ExpiredPlaybackBlockMiddlewareTests()
    {
        _tempExpiredFile = Path.Combine(Path.GetTempPath(), $"easymovie-expired-{Guid.NewGuid():N}.mp4");
        File.WriteAllBytes(_tempExpiredFile, Array.Empty<byte>());
    }

    public void Dispose()
    {
        if (File.Exists(_tempExpiredFile))
        {
            File.Delete(_tempExpiredFile);
        }
    }

    [Fact]
    public async Task PlaybackInfo_ExpiredUserWithExpiredVideo_RewritesPathAndRemovesMediaSourceId()
    {
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var expiredId = Guid.NewGuid();
        var config = new PluginConfiguration
        {
            ApiUrl = "http://test.com/api",
            CacheDurationMinutes = 0,
            Videos = new PluginConfiguration.VideoPaths { Expired = _tempExpiredFile }
        };

        var videoLibrary = new Mock<IPrerollVideoLibraryService>();
        videoLibrary.Setup(v => v.IsPluginVideo(It.IsAny<string>(), config)).Returns(false);
        videoLibrary.Setup(v => v.GetOrCreateLibraryItem(_tempExpiredFile))
            .Returns(new Video { Id = expiredId, Path = _tempExpiredFile });

        var context = CreateContext(
            $"/Items/{movieId:N}/PlaybackInfo",
            new Dictionary<string, StringValues>
            {
                ["userId"] = userId.ToString("N"),
                ["mediaSourceId"] = "abc"
            },
            userId,
            movieId,
            "/media/movies/movie.mkv",
            "expired",
            config,
            videoLibrary.Object);

        var nextCalled = false;
        var middleware = new ExpiredPlaybackBlockMiddleware(
            ctx =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            new Mock<ILogger<ExpiredPlaybackBlockMiddleware>>().Object);

        await middleware.InvokeAsync(context);

        nextCalled.Should().BeTrue();
        context.Request.Path.Value.Should().Be($"/Items/{expiredId:N}/PlaybackInfo");
        context.Request.Query.ContainsKey("mediaSourceId").Should().BeFalse();
        context.Request.Query["userId"].ToString().Should().Be(userId.ToString("N"));
    }

    [Fact]
    public async Task PlaybackInfo_ExpiredUserWithoutExpiredVideo_Returns403()
    {
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var config = new PluginConfiguration
        {
            ApiUrl = "http://test.com/api",
            CacheDurationMinutes = 0,
            Videos = new PluginConfiguration.VideoPaths { Expired = string.Empty }
        };

        var videoLibrary = new Mock<IPrerollVideoLibraryService>();
        videoLibrary.Setup(v => v.IsPluginVideo(It.IsAny<string>(), config)).Returns(false);

        var context = CreateContext(
            $"/Items/{movieId:N}/PlaybackInfo",
            new Dictionary<string, StringValues> { ["userId"] = userId.ToString("N") },
            userId,
            movieId,
            "/media/movies/movie.mkv",
            "expired",
            config,
            videoLibrary.Object);

        var nextCalled = false;
        var middleware = new ExpiredPlaybackBlockMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            new Mock<ILogger<ExpiredPlaybackBlockMiddleware>>().Object);

        await middleware.InvokeAsync(context);

        nextCalled.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        ReadResponseBody(context).Should().Contain("Subscription expired");
    }

    [Fact]
    public async Task VideoStream_ExpiredUser_Returns403()
    {
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var config = new PluginConfiguration
        {
            ApiUrl = "http://test.com/api",
            CacheDurationMinutes = 0,
            Videos = new PluginConfiguration.VideoPaths { Expired = _tempExpiredFile }
        };

        var videoLibrary = new Mock<IPrerollVideoLibraryService>();
        videoLibrary.Setup(v => v.IsPluginVideo(It.IsAny<string>(), config)).Returns(false);

        var context = CreateContext(
            $"/Videos/{movieId:N}/master.m3u8",
            new Dictionary<string, StringValues> { ["userId"] = userId.ToString("N") },
            userId,
            movieId,
            "/media/movies/movie.mkv",
            "expired",
            config,
            videoLibrary.Object);

        var nextCalled = false;
        var middleware = new ExpiredPlaybackBlockMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            new Mock<ILogger<ExpiredPlaybackBlockMiddleware>>().Object);

        await middleware.InvokeAsync(context);

        nextCalled.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        ReadResponseBody(context).Should().Contain("Subscription expired");
    }

    [Fact]
    public async Task PlaybackInfo_ExpiredUserPlayingPluginVideo_PassesThrough()
    {
        var userId = Guid.NewGuid();
        var expiredId = Guid.NewGuid();
        var config = new PluginConfiguration
        {
            ApiUrl = "http://test.com/api",
            CacheDurationMinutes = 0,
            Videos = new PluginConfiguration.VideoPaths { Expired = _tempExpiredFile }
        };

        var videoLibrary = new Mock<IPrerollVideoLibraryService>();
        videoLibrary.Setup(v => v.IsPluginVideo(_tempExpiredFile, config)).Returns(true);

        var context = CreateContext(
            $"/Items/{expiredId:N}/PlaybackInfo",
            new Dictionary<string, StringValues> { ["userId"] = userId.ToString("N") },
            userId,
            expiredId,
            _tempExpiredFile,
            "expired",
            config,
            videoLibrary.Object);

        var nextCalled = false;
        var middleware = new ExpiredPlaybackBlockMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            new Mock<ILogger<ExpiredPlaybackBlockMiddleware>>().Object);

        await middleware.InvokeAsync(context);

        nextCalled.Should().BeTrue();
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Request.Path.Value.Should().Be($"/Items/{expiredId:N}/PlaybackInfo");
    }

    [Fact]
    public async Task PlaybackInfo_ActiveUser_PassesThroughWithoutRewrite()
    {
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var originalPath = $"/Items/{movieId:N}/PlaybackInfo";
        var config = new PluginConfiguration
        {
            ApiUrl = "http://test.com/api",
            CacheDurationMinutes = 0,
            Videos = new PluginConfiguration.VideoPaths { Expired = _tempExpiredFile }
        };

        var videoLibrary = new Mock<IPrerollVideoLibraryService>();
        videoLibrary.Setup(v => v.IsPluginVideo(It.IsAny<string>(), config)).Returns(false);

        var context = CreateContext(
            originalPath,
            new Dictionary<string, StringValues>
            {
                ["userId"] = userId.ToString("N"),
                ["mediaSourceId"] = "abc"
            },
            userId,
            movieId,
            "/media/movies/movie.mkv",
            "active",
            config,
            videoLibrary.Object);

        var nextCalled = false;
        var middleware = new ExpiredPlaybackBlockMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            new Mock<ILogger<ExpiredPlaybackBlockMiddleware>>().Object);

        await middleware.InvokeAsync(context);

        nextCalled.Should().BeTrue();
        context.Request.Path.Value.Should().Be(originalPath);
        context.Request.Query["mediaSourceId"].ToString().Should().Be("abc");
    }

    [Fact]
    public async Task PlaybackInfo_MissingUserId_PassesThrough()
    {
        var movieId = Guid.NewGuid();
        var originalPath = $"/Items/{movieId:N}/PlaybackInfo";
        var context = new DefaultHttpContext();
        context.Request.Path = originalPath;
        context.Response.Body = new MemoryStream();
        context.RequestServices = new ServiceCollection().BuildServiceProvider();

        var nextCalled = false;
        var middleware = new ExpiredPlaybackBlockMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            new Mock<ILogger<ExpiredPlaybackBlockMiddleware>>().Object);

        await middleware.InvokeAsync(context);

        nextCalled.Should().BeTrue();
        context.Request.Path.Value.Should().Be(originalPath);
    }

    private static DefaultHttpContext CreateContext(
        string path,
        Dictionary<string, StringValues> queryParams,
        Guid userId,
        Guid itemId,
        string itemPath,
        string subscriptionStatus,
        PluginConfiguration config,
        IPrerollVideoLibraryService videoLibrary)
    {
        var user = new User("tuzmerob@gmail.com", "Tuzmerob", "User") { Id = userId };
        var userManager = new Mock<IUserManager>();
        userManager.Setup(u => u.GetUserById(userId)).Returns(user);

        var libraryManager = new Mock<ILibraryManager>();
        libraryManager.Setup(l => l.GetItemById(itemId))
            .Returns(new Video { Id = itemId, Path = itemPath });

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
                Content = new StringContent(JsonSerializer.Serialize(new SubscriptionStatus { Status = subscriptionStatus }))
            });

        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock
            .Setup(f => f.CreateClient(NamedClient.Default))
            .Returns(() => new HttpClient(handlerMock.Object));

        var subscriptionClient = new SubscriptionClient(
            new MemoryCache(new MemoryCacheOptions()),
            factoryMock.Object,
            new Mock<ILogger<SubscriptionClient>>().Object);

        var services = new ServiceCollection();
        services.AddSingleton<Func<PluginConfiguration?>>(() => config);
        services.AddSingleton(userManager.Object);
        services.AddSingleton(libraryManager.Object);
        services.AddSingleton(videoLibrary);
        services.AddSingleton(subscriptionClient);

        var context = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider()
        };
        context.Request.Path = path;
        context.Request.Query = new QueryCollection(queryParams);
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static string ReadResponseBody(HttpContext context)
    {
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        using var reader = new StreamReader(context.Response.Body);
        return reader.ReadToEnd();
    }
}
