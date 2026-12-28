using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using EasyMovie.Plugin.Playback;
using FluentAssertions;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace EasyMovie.Plugin.Tests.Playback;

public class UncachedEarlyExitMiddlewareTests
{
    private static readonly Guid ItemId = Guid.NewGuid();
    private const string BridgeUrl = "http://localhost:4001/bridge/r/token123";
    private const string PlaySessionId = "ps-123";

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;
        public int CallCount { get; private set; }

        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return _handler(request, cancellationToken);
        }
    }

    private static DefaultHttpContext CreateContext(
        ISessionManager sessionManager,
        string? queryDeviceId = null,
        string? authHeader = null,
        string? claimDeviceId = null)
    {
        var services = new ServiceCollection()
            .AddSingleton(sessionManager)
            .BuildServiceProvider();

        var ctx = new DefaultHttpContext
        {
            RequestServices = services
        };
        ctx.Request.Method = HttpMethods.Post;
        ctx.Request.Path = $"/Items/{ItemId:D}/PlaybackInfo";
        if (!string.IsNullOrEmpty(queryDeviceId))
        {
            ctx.Request.QueryString = new QueryString($"?deviceId={Uri.EscapeDataString(queryDeviceId)}");
        }
        if (!string.IsNullOrEmpty(authHeader))
        {
            ctx.Request.Headers["Authorization"] = authHeader;
        }
        if (!string.IsNullOrEmpty(claimDeviceId))
        {
            ctx.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("Jellyfin-DeviceId", claimDeviceId)
            }, "Test"));
        }

        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    private static string BuildPlaybackInfoJson(string sourcePath)
    {
        return JsonSerializer.Serialize(new
        {
            MediaSources = new[] { new { Id = "ms-1", Path = sourcePath } },
            PlaySessionId
        });
    }

    private static RequestDelegate NextReturningJson(string json)
    {
        return async ctx =>
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            ctx.Response.ContentLength = bytes.Length;
            await ctx.Response.Body.WriteAsync(bytes, ctx.RequestAborted);
        };
    }

    private static string ReadResponseBody(HttpContext ctx)
    {
        ctx.Response.Body.Position = 0;
        using var reader = new StreamReader(ctx.Response.Body, Encoding.UTF8, leaveOpen: true);
        return reader.ReadToEnd();
    }

    [Fact]
    public async Task BridgeDownloading503_WithQueryDeviceId_EarlyExitsAndSendsToast()
    {
        var sessionManager = new Mock<ISessionManager>();
        var session = new SessionInfo(sessionManager.Object, new Mock<ILogger<SessionInfo>>().Object)
        {
            Id = "sess-1",
            DeviceId = "dev-query"
        };
        sessionManager.Setup(s => s.Sessions).Returns(new List<SessionInfo> { session });

        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            resp.Headers.Add("X-Bridge-Status", "downloading");
            return Task.FromResult(resp);
        });

        var middleware = new UncachedEarlyExitMiddleware(
            NextReturningJson(BuildPlaybackInfoJson(BridgeUrl)),
            new Mock<ILogger<UncachedEarlyExitMiddleware>>().Object,
            handler);

        var ctx = CreateContext(sessionManager.Object, queryDeviceId: "dev-query");
        await middleware.InvokeAsync(ctx);

        var body = ReadResponseBody(ctx);
        var bytes = Encoding.UTF8.GetBytes(body);
        ctx.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        ctx.Response.ContentType.Should().Be("application/json; charset=utf-8");
        ctx.Response.ContentLength.Should().Be(bytes.Length);

        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("ErrorCode").GetString().Should().Be("NoCompatibleStream");
        doc.RootElement.GetProperty("MediaSources").GetArrayLength().Should().Be(0);
        doc.RootElement.GetProperty("PlaySessionId").GetString().Should().Be(PlaySessionId);

        sessionManager.Verify(
            s => s.SendMessageCommand(
                "sess-1",
                "sess-1",
                It.Is<MessageCommand>(m =>
                    m.Header == UncachedEarlyExitMiddleware.PreparingHeader
                    && m.Text == UncachedEarlyExitMiddleware.PreparingMessage),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task BridgeDownloading503_WithAuthorizationHeaderDeviceId_SendsToast()
    {
        var sessionManager = new Mock<ISessionManager>();
        var session = new SessionInfo(sessionManager.Object, new Mock<ILogger<SessionInfo>>().Object)
        {
            Id = "sess-header",
            DeviceId = "dev-header"
        };
        sessionManager.Setup(s => s.Sessions).Returns(new List<SessionInfo> { session });

        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            resp.Headers.Add("X-Bridge-Status", "downloading");
            return Task.FromResult(resp);
        });

        var middleware = new UncachedEarlyExitMiddleware(
            NextReturningJson(BuildPlaybackInfoJson(BridgeUrl)),
            new Mock<ILogger<UncachedEarlyExitMiddleware>>().Object,
            handler);

        var ctx = CreateContext(
            sessionManager.Object,
            authHeader: "MediaBrowser Client=\"Jellyfin Web\", DeviceId=\"dev-header\"");
        await middleware.InvokeAsync(ctx);

        sessionManager.Verify(
            s => s.SendMessageCommand(
                "sess-header",
                "sess-header",
                It.Is<MessageCommand>(m => m.Text == UncachedEarlyExitMiddleware.PreparingMessage),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task BridgeDownloading503_WithClaimDeviceId_SendsToast()
    {
        var sessionManager = new Mock<ISessionManager>();
        var session = new SessionInfo(sessionManager.Object, new Mock<ILogger<SessionInfo>>().Object)
        {
            Id = "sess-claim",
            DeviceId = "dev-claim"
        };
        sessionManager.Setup(s => s.Sessions).Returns(new List<SessionInfo> { session });

        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            resp.Headers.Add("X-Bridge-Status", "downloading");
            return Task.FromResult(resp);
        });

        var middleware = new UncachedEarlyExitMiddleware(
            NextReturningJson(BuildPlaybackInfoJson(BridgeUrl)),
            new Mock<ILogger<UncachedEarlyExitMiddleware>>().Object,
            handler);

        var ctx = CreateContext(sessionManager.Object, claimDeviceId: "dev-claim");
        await middleware.InvokeAsync(ctx);

        sessionManager.Verify(
            s => s.SendMessageCommand(
                "sess-claim",
                "sess-claim",
                It.Is<MessageCommand>(m => m.Text == UncachedEarlyExitMiddleware.PreparingMessage),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task BridgeReady302Or200_LeavesPlaybackInfoIntact()
    {
        var sessionManager = new Mock<ISessionManager>();
        var originalJson = BuildPlaybackInfoJson(BridgeUrl);
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found)));

        var middleware = new UncachedEarlyExitMiddleware(
            NextReturningJson(originalJson),
            new Mock<ILogger<UncachedEarlyExitMiddleware>>().Object,
            handler);

        var ctx = CreateContext(sessionManager.Object, queryDeviceId: "dev-1");
        await middleware.InvokeAsync(ctx);

        ReadResponseBody(ctx).Should().Be(originalJson);
        sessionManager.Verify(
            s => s.SendMessageCommand(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<MessageCommand>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task BridgeCheckTimeout_FailsOpenWithOriginalResponse()
    {
        var sessionManager = new Mock<ISessionManager>();
        var originalJson = BuildPlaybackInfoJson(BridgeUrl);
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new TaskCanceledException("Simulated timeout"));

        var middleware = new UncachedEarlyExitMiddleware(
            NextReturningJson(originalJson),
            new Mock<ILogger<UncachedEarlyExitMiddleware>>().Object,
            handler);

        var ctx = CreateContext(sessionManager.Object, queryDeviceId: "dev-1");
        await middleware.InvokeAsync(ctx);

        ReadResponseBody(ctx).Should().Be(originalJson);
        sessionManager.Verify(
            s => s.SendMessageCommand(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<MessageCommand>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task NonBridgeMediaSource_SkipsHttpCheck()
    {
        var sessionManager = new Mock<ISessionManager>();
        var originalJson = BuildPlaybackInfoJson("/media/Movies/local.mkv");
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));

        var middleware = new UncachedEarlyExitMiddleware(
            NextReturningJson(originalJson),
            new Mock<ILogger<UncachedEarlyExitMiddleware>>().Object,
            handler);

        var ctx = CreateContext(sessionManager.Object, queryDeviceId: "dev-1");
        await middleware.InvokeAsync(ctx);

        handler.CallCount.Should().Be(0);
        ReadResponseBody(ctx).Should().Be(originalJson);
    }
}
