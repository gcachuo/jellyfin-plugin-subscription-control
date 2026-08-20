using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EasyMovie.Plugin.Configuration;
using EasyMovie.Plugin.Playback;
using FluentAssertions;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Common;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace EasyMovie.Plugin.Tests.Playback;

public class FailoverMiddlewareTests
{
    private static readonly Guid ItemId = Guid.NewGuid();
    private const string DeviceId = "test-device";
    private const string MediaSourceId = "source-1";
    private const string PlaySessionId = "play-session-1";

    private readonly Mock<ISessionManager> _sessionManager = new();
    private readonly Mock<IMediaSourceManager> _mediaSourceManager = new();
    private readonly Mock<ILibraryManager> _libraryManager = new();
    private readonly Mock<IUserManager> _userManager = new();
    private readonly Mock<ITranscodeManager> _transcodeManager = new();
    private readonly ILogger<MediaSourceFailoverService> _serviceLogger = new Mock<ILogger<MediaSourceFailoverService>>().Object;
    private readonly ILogger<FailoverMiddleware> _middlewareLogger = new Mock<ILogger<FailoverMiddleware>>().Object;
    private readonly PluginConfiguration _config = new()
    {
        CdnFailoverEnabled = true,
        CdnFailoverDetectFfmpegErrors = true,
        CdnFailoverShortStopThresholdSeconds = 10,
        CdnFailoverMaxAttempts = 3,
        CdnFailoverCooldownMinutes = 60
    };

    private MediaSourceFailoverService CreateService()
    {
        return new MediaSourceFailoverService(
            _sessionManager.Object,
            _mediaSourceManager.Object,
            _libraryManager.Object,
            _userManager.Object,
            _transcodeManager.Object,
            _serviceLogger,
            () => _config);
    }

    private DefaultHttpContext CreateContext(string path, MediaSourceFailoverService? service = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.Method = "GET";
        var query = new QueryCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
        {
            ["mediaSourceId"] = MediaSourceId,
            ["deviceId"] = DeviceId,
            ["playSessionId"] = PlaySessionId
        });
        context.Request.Query = query;

        var services = new ServiceCollection();
        if (service is not null)
        {
            services.AddSingleton(service);
        }
        context.RequestServices = services.BuildServiceProvider();

        return context;
    }

    private void SetupFailoverEnvironment()
    {
        _mediaSourceManager
            .Setup(m => m.GetPlaybackMediaSources(It.IsAny<BaseItem>(), It.IsAny<User>(), false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MediaSourceInfo>
            {
                new() { Id = "source-1", Name = "source-1" },
                new() { Id = "source-2", Name = "source-2" }
            });

        var sessionInfo = new SessionInfo(_sessionManager.Object, new Mock<ILogger<SessionInfo>>().Object)
        {
            Id = "session-1",
            DeviceId = DeviceId,
            UserId = Guid.NewGuid()
        };
        _sessionManager.Setup(s => s.Sessions).Returns(new List<SessionInfo> { sessionInfo });
        _sessionManager.Setup(s => s.GetSession(DeviceId, It.IsAny<string>(), It.IsAny<string>())).Returns(sessionInfo);

        var item = new Video { Id = ItemId, Name = "Test" };
        _libraryManager.Setup(l => l.GetItemById(ItemId)).Returns(item);
        var user = new User("test", "Test", "User") { Id = sessionInfo.UserId };
        _userManager.Setup(u => u.GetUserById(sessionInfo.UserId)).Returns(user);
    }

    /// <summary>
    /// Simulates Jellyfin's ExceptionMiddleware: catches FfmpegException,
    /// sets StatusCode=500, and returns normally (does not re-throw).
    /// </summary>
    private static RequestDelegate SimulateExceptionMiddleware(RequestDelegate inner)
    {
        return async ctx =>
        {
            try
            {
                await inner(ctx);
            }
            catch (FfmpegException)
            {
                ctx.Response.StatusCode = 500;
            }
        };
    }

    [Fact]
    public async Task HlsSegmentRequest_Returns500_TriggersFailover()
    {
        // This is the primary scenario: ExceptionMiddleware swallows the
        // FfmpegException and returns 500. Our middleware detects it via
        // the status code.
        SetupFailoverEnvironment();
        var service = CreateService();
        var path = $"/Videos/{ItemId}/hls1/playlist/0.ts";
        var context = CreateContext(path, service);

        // Inner delegate throws FfmpegException, ExceptionMiddleware catches it
        var throwingDelegate = new RequestDelegate(_ => throw new FfmpegException("FFmpeg exited with code 183"));
        var middleware = new FailoverMiddleware(SimulateExceptionMiddleware(throwingDelegate), _middlewareLogger);

        await middleware.InvokeAsync(context);

        context.Response.StatusCode.Should().Be(500);
        _sessionManager.Verify(
            s => s.SendPlayCommand("session-1", "session-1", It.Is<MediaBrowser.Model.Session.PlayRequest>(r => r.MediaSourceId == "source-2"), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task HlsSegmentRequest_Returns200_DoesNotTriggerFailover()
    {
        SetupFailoverEnvironment();
        var service = CreateService();
        var path = $"/Videos/{ItemId}/hls1/playlist/0.ts";
        var context = CreateContext(path, service);

        var middleware = new FailoverMiddleware(_ => Task.CompletedTask, _middlewareLogger);

        await middleware.InvokeAsync(context);

        context.Response.StatusCode.Should().Be(200);
        _sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MediaBrowser.Model.Session.PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task FfmpegException_ReThrown_WhenResponseHasStarted_TriggersFailover()
    {
        // Edge case: ExceptionMiddleware re-throws when Response.HasStarted.
        // Our catch block should still handle it.
        SetupFailoverEnvironment();
        var service = CreateService();
        var path = $"/Videos/{ItemId}/hls1/playlist/0.ts";
        var context = CreateContext(path, service);

        var middleware = new FailoverMiddleware(_ => throw new FfmpegException("FFmpeg exited with code 183"), _middlewareLogger);

        await Assert.ThrowsAsync<FfmpegException>(() => middleware.InvokeAsync(context));

        _sessionManager.Verify(
            s => s.SendPlayCommand("session-1", "session-1", It.Is<MediaBrowser.Model.Session.PlayRequest>(r => r.MediaSourceId == "source-2"), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task HlsSegmentRequest_Returns500_OnNonHlsPath_DoesNotTriggerFailover()
    {
        var service = CreateService();
        var path = $"/Users/{ItemId}/Items";
        var context = CreateContext(path, service);

        var throwingDelegate = new RequestDelegate(_ => throw new FfmpegException("FFmpeg exited with code 183"));
        var middleware = new FailoverMiddleware(SimulateExceptionMiddleware(throwingDelegate), _middlewareLogger);

        await middleware.InvokeAsync(context);

        _sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MediaBrowser.Model.Session.PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task NonFfmpegException_OnHlsPath_PassesThrough()
    {
        var service = CreateService();
        var path = $"/Videos/{ItemId}/hls1/playlist/0.ts";
        var context = CreateContext(path, service);

        var middleware = new FailoverMiddleware(_ => throw new InvalidOperationException("Not an FFmpeg error"), _middlewareLogger);

        await Assert.ThrowsAsync<InvalidOperationException>(() => middleware.InvokeAsync(context));

        _sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MediaBrowser.Model.Session.PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task HlsSegmentRequest_Returns500_OnLiveM3u8_TriggersFailover()
    {
        SetupFailoverEnvironment();
        var service = CreateService();
        var path = $"/Videos/{ItemId}/live.m3u8";
        var context = CreateContext(path, service);

        var throwingDelegate = new RequestDelegate(_ => throw new FfmpegException("FFmpeg exited with code 183"));
        var middleware = new FailoverMiddleware(SimulateExceptionMiddleware(throwingDelegate), _middlewareLogger);

        await middleware.InvokeAsync(context);

        _sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MediaBrowser.Model.Session.PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task HlsSegmentRequest_Returns500_OnMasterM3u8_TriggersFailover()
    {
        SetupFailoverEnvironment();
        var service = CreateService();
        var path = $"/Videos/{ItemId}/master.m3u8";
        var context = CreateContext(path, service);

        var throwingDelegate = new RequestDelegate(_ => throw new FfmpegException("FFmpeg exited with code 1"));
        var middleware = new FailoverMiddleware(SimulateExceptionMiddleware(throwingDelegate), _middlewareLogger);

        await middleware.InvokeAsync(context);

        _sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MediaBrowser.Model.Session.PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task HlsSegmentRequest_Returns500_WithoutServiceInScope_DoesNotCrash()
    {
        // No service registered in RequestServices — middleware should not crash
        var path = $"/Videos/{ItemId}/hls1/playlist/0.ts";
        var context = CreateContext(path, service: null);

        var throwingDelegate = new RequestDelegate(_ => throw new FfmpegException("FFmpeg exited with code 183"));
        var middleware = new FailoverMiddleware(SimulateExceptionMiddleware(throwingDelegate), _middlewareLogger);

        await middleware.InvokeAsync(context);

        context.Response.StatusCode.Should().Be(500);
        _sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MediaBrowser.Model.Session.PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
