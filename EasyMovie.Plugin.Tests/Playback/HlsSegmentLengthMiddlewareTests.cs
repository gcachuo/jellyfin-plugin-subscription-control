using System;
using System.Threading.Tasks;
using EasyMovie.Plugin.Playback;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace EasyMovie.Plugin.Tests.Playback;

public class HlsSegmentLengthMiddlewareTests
{
    private static HttpContext CreateContext(string path, string queryString, string container = "hls")
    {
        var itemId = Guid.Parse("46385d90-d9a0-9316-a2b7-ca6401c11a09");
        var item = new Episode
        {
            Id = itemId,
            Name = "Episodio 8",
            Container = container
        };

        var libraryManager = new Mock<ILibraryManager>();
        libraryManager.Setup(m => m.GetItemById(itemId)).Returns(item);

        var services = new ServiceCollection();
        services.AddSingleton(libraryManager.Object);

        var ctx = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider()
        };
        ctx.Request.Path = path;
        ctx.Request.QueryString = new QueryString(queryString);
        return ctx;
    }

    [Fact]
    public async Task MasterPlaylist_HlsSource_WithoutSegmentLength_Adds12()
    {
        var ctx = CreateContext("/Videos/46385d90-d9a0-9316-a2b7-ca6401c11a09/master.m3u8", "?mediaSourceId=abc");
        var mw = new HlsSegmentLengthMiddleware(_ => Task.CompletedTask, NullLogger<HlsSegmentLengthMiddleware>.Instance);

        await mw.InvokeAsync(ctx);

        Assert.Equal("12", ctx.Request.Query["segmentLength"].ToString());
        Assert.Equal("abc", ctx.Request.Query["mediaSourceId"].ToString());
    }

    [Fact]
    public async Task MainPlaylist_HlsSource_WithoutSegmentLength_Adds12()
    {
        var ctx = CreateContext("/Videos/46385d90-d9a0-9316-a2b7-ca6401c11a09/main.m3u8", "?mediaSourceId=abc");
        var mw = new HlsSegmentLengthMiddleware(_ => Task.CompletedTask, NullLogger<HlsSegmentLengthMiddleware>.Instance);

        await mw.InvokeAsync(ctx);

        Assert.Equal("12", ctx.Request.Query["segmentLength"].ToString());
    }

    [Fact]
    public async Task Playlist_HlsSource_WithSegmentLength6_ReplacesWith12()
    {
        var ctx = CreateContext("/Videos/46385d90-d9a0-9316-a2b7-ca6401c11a09/main.m3u8", "?segmentLength=6&mediaSourceId=abc");
        var mw = new HlsSegmentLengthMiddleware(_ => Task.CompletedTask, NullLogger<HlsSegmentLengthMiddleware>.Instance);

        await mw.InvokeAsync(ctx);

        Assert.Equal("12", ctx.Request.Query["segmentLength"].ToString());
        Assert.Equal("abc", ctx.Request.Query["mediaSourceId"].ToString());
    }

    [Fact]
    public async Task Playlist_HlsSource_WithSegmentLength16_Preserves16()
    {
        var ctx = CreateContext("/Videos/46385d90-d9a0-9316-a2b7-ca6401c11a09/main.m3u8", "?segmentLength=16");
        var mw = new HlsSegmentLengthMiddleware(_ => Task.CompletedTask, NullLogger<HlsSegmentLengthMiddleware>.Instance);

        await mw.InvokeAsync(ctx);

        Assert.Equal("16", ctx.Request.Query["segmentLength"].ToString());
    }

    [Fact]
    public async Task Playlist_AllowVideoStreamCopyFalse_IsUnchanged()
    {
        var ctx = CreateContext("/Videos/46385d90-d9a0-9316-a2b7-ca6401c11a09/main.m3u8", "?allowVideoStreamCopy=false&segmentLength=3");
        var mw = new HlsSegmentLengthMiddleware(_ => Task.CompletedTask, NullLogger<HlsSegmentLengthMiddleware>.Instance);

        await mw.InvokeAsync(ctx);

        Assert.Equal("3", ctx.Request.Query["segmentLength"].ToString());
    }

    [Theory]
    [InlineData("/Videos/46385d90-d9a0-9316-a2b7-ca6401c11a09/main.m3u8", "mkv")]
    [InlineData("/Videos/46385d90-d9a0-9316-a2b7-ca6401c11a09/main.m3u8", "mp4")]
    [InlineData("/Videos/46385d90-d9a0-9316-a2b7-ca6401c11a09/hls1/main/0.ts", "hls")]
    public async Task NonHlsOrNonPlaylist_IsUnchanged(string path, string container)
    {
        var ctx = CreateContext(path, "?segmentLength=6", container);
        var mw = new HlsSegmentLengthMiddleware(_ => Task.CompletedTask, NullLogger<HlsSegmentLengthMiddleware>.Instance);

        await mw.InvokeAsync(ctx);

        Assert.Equal("6", ctx.Request.Query["segmentLength"].ToString());
    }
}
