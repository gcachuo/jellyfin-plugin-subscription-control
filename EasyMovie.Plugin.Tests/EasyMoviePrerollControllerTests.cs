using System;
using System.Net.Http;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using EasyMovie.Plugin.Api;
using EasyMovie.Plugin.Configuration;
using EasyMovie.Plugin.Models;
using EasyMovie.Plugin.Playback;
using FluentAssertions;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace EasyMovie.Plugin.Tests;

public class EasyMoviePrerollControllerTests
{
    [Fact]
    public async Task GetDecision_MissingUserClaim_ReturnsUnauthorized()
    {
        var controller = CreateController(new PluginConfiguration());

        var result = await controller.GetDecision(Guid.NewGuid(), CancellationToken.None);

        result.Result.Should().BeOfType<UnauthorizedResult>();
    }

    [Fact]
    public async Task GetDecision_MissingItem_ReturnsNone()
    {
        var userId = Guid.NewGuid();
        var userManager = new Mock<IUserManager>();
        userManager.Setup(manager => manager.GetUserById(userId)).Returns(new User("test", "Test", "User"));
        var controller = CreateController(
            new PluginConfiguration(),
            userManager,
            new Mock<ILibraryManager>(),
            CreateUser(userId));

        var result = await controller.GetDecision(Guid.NewGuid(), CancellationToken.None);

        var decision = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<EasyMoviePrerollController.PrerollDecisionDto>().Subject;
        decision.Strategy.Should().Be("none");
    }

    [Fact]
    public async Task GetDecision_PluginVideo_ReturnsNoneWithoutSubscriptionRequest()
    {
        var userId = Guid.NewGuid();
        var userManager = new Mock<IUserManager>();
        userManager.Setup(manager => manager.GetUserById(userId)).Returns(new User("test", "Test", "User"));
        var libraryManager = new Mock<ILibraryManager>();
        libraryManager.Setup(manager => manager.GetItemById(It.IsAny<Guid>()))
            .Returns(new Video { Id = Guid.NewGuid(), Path = "/media/intro.mp4" });
        var controller = CreateController(
            new PluginConfiguration { Videos = new PluginConfiguration.VideoPaths { Active = "/media/intro.mp4" } },
            userManager,
            libraryManager,
            CreateUser(userId));

        var result = await controller.GetDecision(Guid.NewGuid(), CancellationToken.None);

        var decision = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<EasyMoviePrerollController.PrerollDecisionDto>().Subject;
        decision.Strategy.Should().Be("none");
    }

    [Fact]
    public void GetOverlayScript_WithVersionQuery_SetsLongCacheControl()
    {
        var controller = CreateController(new PluginConfiguration());

        var result = controller.GetOverlayScript("1.0.14.0");

        result.Should().BeOfType<ContentResult>();
        controller.Response.Headers.CacheControl.ToString().Should().Be("public, max-age=86400");
    }

    [Fact]
    public void GetOverlayScript_WithoutVersionQuery_SetsNoCache()
    {
        var controller = CreateController(new PluginConfiguration());

        var result = controller.GetOverlayScript();

        result.Should().BeOfType<ContentResult>();
        controller.Response.Headers.CacheControl.ToString().Should().Be("no-cache");
    }

    [Fact]
    public async Task GetPreload_MissingUserClaim_ReturnsUnauthorized()
    {
        var controller = CreateController(new PluginConfiguration());

        var result = await controller.GetPreload(CancellationToken.None);

        result.Result.Should().BeOfType<UnauthorizedResult>();
    }

    [Fact]
    public async Task GetPreload_ValidUserAndVideo_ReturnsOverlayWithTtlAndPluginVideoIds()
    {
        var user = new User("test", "Test", "User");
        var userId = user.Id;
        var userManager = new Mock<IUserManager>();
        userManager.Setup(manager => manager.GetUserById(userId)).Returns(user);

        var introVideo = new Video { Id = Guid.NewGuid(), Path = "/media/active.mp4" };
        var libraryManager = new Mock<ILibraryManager>();
        libraryManager.Setup(m => m.FindByPath("/media/active.mp4", false)).Returns(introVideo);

        var config = new PluginConfiguration
        {
            ApiUrl = "https://example.test/api",
            CacheDurationMinutes = 5,
            ExpiringThresholdDays = 7,
            TrialMaxDurationDays = 14,
            Videos = new PluginConfiguration.VideoPaths { Active = "/media/active.mp4" }
        };

        var cache = new MemoryCache(new MemoryCacheOptions());
        var cacheKey = $"subscription:{userId:N}:{config.ExpiringThresholdDays}:{config.TrialMaxDurationDays}";
        cache.Set(cacheKey, new SubscriptionStatus { Status = "active" });

        var subscriptionClient = new SubscriptionClient(
            cache,
            new Mock<IHttpClientFactory>().Object,
            new Mock<ILogger<SubscriptionClient>>().Object);

        var controller = CreateController(
            config,
            userManager,
            libraryManager,
            CreateUser(userId),
            subscriptionClient: subscriptionClient);

        var result = await controller.GetPreload(CancellationToken.None);

        var decision = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<EasyMoviePrerollController.PrerollDecisionDto>().Subject;
        decision.Strategy.Should().Be("overlay");
        decision.IntroItemId.Should().Be(introVideo.Id);
        decision.CacheTtlSeconds.Should().Be(300);
        decision.PluginVideoIds.Should().Contain(introVideo.Id);
    }

    [Fact]
    public void WarmupMain_PluginVideo_DoesNotTriggerWarmup()
    {
        var userId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var userManager = new Mock<IUserManager>();
        userManager.Setup(m => m.GetUserById(userId)).Returns(new User("test", "Test", "User"));

        var libraryManager = new Mock<ILibraryManager>();
        libraryManager.Setup(m => m.GetItemById(itemId)).Returns(new Video { Id = itemId, Path = "/media/active.mp4" });

        var warmupService = new Mock<IPrerollMainItemWarmupService>();
        var controller = CreateController(
            new PluginConfiguration { Videos = new PluginConfiguration.VideoPaths { Active = "/media/active.mp4" } },
            userManager,
            libraryManager,
            CreateUser(userId),
            warmupService: warmupService);

        var result = controller.WarmupMain(itemId);

        result.Should().BeOfType<NoContentResult>();
        warmupService.Verify(w => w.TriggerWarmUp(It.IsAny<BaseItem>(), It.IsAny<User>()), Times.Never);
    }

    [Fact]
    public void WarmupMain_RegularItem_TriggersWarmupAndReturnsNoContent()
    {
        var user = new User("test", "Test", "User");
        var userId = user.Id;
        var item = new Video { Id = Guid.NewGuid(), Path = "/movies/matrix.mkv" };

        var userManager = new Mock<IUserManager>();
        userManager.Setup(m => m.GetUserById(userId)).Returns(user);

        var libraryManager = new Mock<ILibraryManager>();
        libraryManager.Setup(m => m.GetItemById(item.Id)).Returns(item);

        var warmupService = new Mock<IPrerollMainItemWarmupService>();
        var controller = CreateController(
            new PluginConfiguration { Videos = new PluginConfiguration.VideoPaths { Active = "/media/active.mp4" } },
            userManager,
            libraryManager,
            CreateUser(userId),
            warmupService: warmupService);

        var result = controller.WarmupMain(item.Id);

        result.Should().BeOfType<NoContentResult>();
        warmupService.Verify(w => w.TriggerWarmUp(item, user), Times.Once);
    }

    private static EasyMoviePrerollController CreateController(
        PluginConfiguration configuration,
        Mock<IUserManager>? userManager = null,
        Mock<ILibraryManager>? libraryManager = null,
        ClaimsPrincipal? user = null,
        Mock<IPrerollMainItemWarmupService>? warmupService = null,
        SubscriptionClient? subscriptionClient = null)
    {
        var libMock = libraryManager ?? new Mock<ILibraryManager>();
        var configurationProvider = new Mock<IPrerollConfigurationProvider>();
        configurationProvider.Setup(provider => provider.GetConfiguration()).Returns(configuration);

        var videoLibraryService = new PrerollVideoLibraryService(
            libMock.Object,
            configurationProvider.Object,
            new Mock<ILogger<PrerollVideoLibraryService>>().Object);

        return new EasyMoviePrerollController(
            subscriptionClient!,
            userManager?.Object ?? new Mock<IUserManager>().Object,
            libMock.Object,
            configurationProvider.Object,
            videoLibraryService,
            warmupService?.Object ?? new Mock<IPrerollMainItemWarmupService>().Object,
            new Mock<ILogger<EasyMoviePrerollController>>().Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user ?? new ClaimsPrincipal() } }
        };
    }

    private static ClaimsPrincipal CreateUser(Guid userId)
    {
        return new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("Jellyfin-UserId", userId.ToString())
        ], "test"));
    }
}
