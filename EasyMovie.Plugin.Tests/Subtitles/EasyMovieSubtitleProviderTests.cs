using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EasyMovie.Plugin.Configuration;
using EasyMovie.Plugin.Providers;
using EasyMovie.Plugin.Subtitles;
using EasyMovie.Plugin.Subtitles.Models;
using FluentAssertions;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Subtitles;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace EasyMovie.Plugin.Tests.Subtitles;

public class EasyMovieSubtitleProviderTests
{
    [Fact]
    public async Task Search_QueriesSourcesInParallelToleratesFailureAndOrdersByScore()
    {
        var failingSource = new Mock<ISubtitleSource>();
        failingSource.SetupGet(s => s.Name).Returns("broken");
        failingSource.SetupGet(s => s.IsEnabled).Returns(true);
        failingSource.Setup(s => s.SearchAsync(It.IsAny<SubtitleSearchRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Boom"));

        var subdl = new Mock<ISubtitleSource>();
        subdl.SetupGet(s => s.Name).Returns("subdl");
        subdl.SetupGet(s => s.IsEnabled).Returns(true);
        subdl.Setup(s => s.SearchAsync(It.IsAny<SubtitleSearchRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new SubtitleCandidate
                {
                    SourceName = "subdl",
                    ExternalId = "/subtitle/1.zip|spa",
                    DisplayName = "AI Sub",
                    ReleaseName = "Movie.2025.1080p.WEB-DL",
                    Language = "spa",
                    IsAiTranslated = true
                }
            ]);

        var os = new Mock<ISubtitleSource>();
        os.SetupGet(s => s.Name).Returns("opensubtitles");
        os.SetupGet(s => s.IsEnabled).Returns(true);
        os.Setup(s => s.SearchAsync(It.IsAny<SubtitleSearchRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new SubtitleCandidate
                {
                    SourceName = "opensubtitles",
                    ExternalId = "42|spa",
                    DisplayName = "Human Sub",
                    ReleaseName = "Movie.2025.1080p.AMZN.WEB-DL",
                    Language = "spa",
                    IsAiTranslated = false
                }
            ]);

        var provider = new EasyMovieSubtitleProvider(
            [failingSource.Object, subdl.Object, os.Object],
            new SubtitleReleaseScorer(),
            () => new PluginConfiguration
            {
                SubtitlesEnabled = true,
                SubtitlesPreferHumanOverAi = true,
                SubtitlesIncludeAiFallback = true
            },
            NullLogger<EasyMovieSubtitleProvider>.Instance);

        var results = (await provider.Search(new SubtitleSearchRequest
        {
            Name = "Movie",
            MediaPath = "/media/Movie.2025.1080p.AMZN.WEB-DL.mkv",
            Language = "spa"
        }, CancellationToken.None)).ToList();

        results.Should().HaveCount(2);
        results[0].Name.Should().Contain("Human Sub");
        results[0].Id.Should().StartWith("opensubtitles|");
        results[1].Name.Should().Contain("[AI]");
        results[1].Id.Should().StartWith("subdl|");
    }

    [Fact]
    public async Task GetSubtitles_RoutesToMatchingSource()
    {
        var os = new Mock<ISubtitleSource>();
        os.SetupGet(s => s.Name).Returns("opensubtitles");
        os.Setup(s => s.DownloadAsync("42|spa", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubtitleResponse
            {
                Format = "srt",
                Language = "spa",
                Stream = new MemoryStream(Encoding.UTF8.GetBytes("ok"))
            });

        var provider = new EasyMovieSubtitleProvider(
            [os.Object],
            new SubtitleReleaseScorer(),
            () => new PluginConfiguration { SubtitlesEnabled = true },
            NullLogger<EasyMovieSubtitleProvider>.Instance);

        var encodedId = $"opensubtitles|{EasyMovieSubtitleProvider.EncodeReference("42|spa")}";
        var response = await provider.GetSubtitles(encodedId, CancellationToken.None);

        response.Should().NotBeNull();
        response.Format.Should().Be("srt");
        os.Verify(s => s.DownloadAsync("42|spa", It.IsAny<CancellationToken>()), Times.Once);
    }
}
