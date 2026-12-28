using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EasyMovie.Plugin.Configuration;
using EasyMovie.Plugin.Subtitles;
using FluentAssertions;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Subtitles;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace EasyMovie.Plugin.Tests.Subtitles;

public class OpenSubtitlesSubtitleSourceTests
{
    [Fact]
    public async Task SearchAsync_LogsInCachesJwtUsesVipBaseUrlAndMapsAiFlag()
    {
        var loginCalls = 0;
        Uri? searchUri = null;
        string? searchAuth = null;

        var handler = new SubdlSubtitleSourceTests.StubHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.OrdinalIgnoreCase))
            {
                loginCalls++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"token":"jwt-vip-token","base_url":"vip-api.opensubtitles.com"}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            if (req.RequestUri.AbsolutePath.EndsWith("/subtitles", StringComparison.OrdinalIgnoreCase))
            {
                searchUri = req.RequestUri;
                searchAuth = req.Headers.Authorization?.ToString();
                var json = """
                {
                  "data": [
                    {
                      "attributes": {
                        "release": "KINKI.2025.1080p.AMZN.WEB-DL",
                        "download_count": 42,
                        "ratings": 9.5,
                        "hearing_impaired": false,
                        "ai_translated": false,
                        "machine_translated": false,
                        "uploader": { "name": "translator" },
                        "files": [{ "file_id": 98765, "file_name": "kinki.es.srt" }]
                      }
                    },
                    {
                      "attributes": {
                        "release": "KINKI.2025.1080p.WEB-DL",
                        "download_count": 10,
                        "ai_translated": true,
                        "files": [{ "file_id": 98766, "file_name": "kinki.ai.srt" }]
                      }
                    }
                  ]
                }
                """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var source = CreateSource(handler, new PluginConfiguration
        {
            SubtitlesEnabled = true,
            OpenSubtitlesEnabled = true,
            OpenSubtitlesApiKey = "os-api-key",
            OpenSubtitlesUsername = "user",
            OpenSubtitlesPassword = "pw"
        });

        var request = new SubtitleSearchRequest
        {
            Name = "近畿地方のある場所について",
            Language = "spa",
            ContentType = VideoContentType.Movie,
            ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt34969899" }
        };

        var first = await source.SearchAsync(request, CancellationToken.None);
        var second = await source.SearchAsync(request, CancellationToken.None);

        loginCalls.Should().Be(1);
        searchUri!.Host.Should().Be("vip-api.opensubtitles.com");
        searchUri.Query.Should().Contain("imdb_id=34969899");
        searchAuth.Should().Be("Bearer jwt-vip-token");
        first.Should().HaveCount(2);
        first[0].IsAiTranslated.Should().BeFalse();
        first[1].IsAiTranslated.Should().BeTrue();
        second.Should().HaveCount(2);
    }

    [Fact]
    public async Task SearchAsync_RefreshesTokenOn401()
    {
        var loginCalls = 0;
        var searchCalls = 0;

        var handler = new SubdlSubtitleSourceTests.StubHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.OrdinalIgnoreCase))
            {
                loginCalls++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$"""{"token":"token-{{loginCalls}}","base_url":"api.opensubtitles.com"}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            searchCalls++;
            if (searchCalls == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[]}""", Encoding.UTF8, "application/json")
            };
        });

        var source = CreateSource(handler, new PluginConfiguration
        {
            SubtitlesEnabled = true,
            OpenSubtitlesEnabled = true,
            OpenSubtitlesApiKey = "os-api-key",
            OpenSubtitlesUsername = "user",
            OpenSubtitlesPassword = "pw"
        });

        await source.SearchAsync(new SubtitleSearchRequest
        {
            Language = "spa",
            ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "1400499" }
        }, CancellationToken.None);

        loginCalls.Should().Be(2);
        searchCalls.Should().Be(2);
    }

    [Fact]
    public async Task DownloadAsync_PostsFileIdAndDownloadsSrt()
    {
        var handler = new SubdlSubtitleSourceTests.StubHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/download", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"link":"https://cdn.opensubtitles.com/sub/98765.srt"}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            if (req.RequestUri.Host == "cdn.opensubtitles.com")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("1\n00:00:01,000 --> 00:00:02,000\nSubtitulo VIP\n", Encoding.UTF8, "text/plain")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var source = CreateSource(handler, new PluginConfiguration
        {
            SubtitlesEnabled = true,
            OpenSubtitlesEnabled = true,
            OpenSubtitlesApiKey = "os-api-key"
        });

        var result = await source.DownloadAsync("98765|spa", CancellationToken.None);

        result.Should().NotBeNull();
        result!.Format.Should().Be("srt");
        using var reader = new StreamReader(result.Stream, Encoding.UTF8);
        (await reader.ReadToEndAsync()).Should().Contain("Subtitulo VIP");
    }

    private static OpenSubtitlesSubtitleSource CreateSource(HttpMessageHandler handler, PluginConfiguration cfg)
    {
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));
        var extractor = new SubtitleArchiveExtractor(NullLogger<SubtitleArchiveExtractor>.Instance, new HttpClient(handler, disposeHandler: false));

        return new OpenSubtitlesSubtitleSource(
            factoryMock.Object,
            extractor,
            () => cfg,
            NullLogger<OpenSubtitlesSubtitleSource>.Instance);
    }
}
