using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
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

public class SubdlSubtitleSourceTests
{
    [Fact]
    public async Task SearchAsync_UsesImdbIdEvenWithJapaneseNameAndDetectsAi()
    {
        Uri? capturedUri = null;
        var apiJson = """
        {
          "status": true,
          "subtitles": [
            {
              "release_name": "KINKI.2025.1080p.AMZN.WEB-DL.DDP5.1.H.264-Dreamingbleu",
              "name": "KINKI.zip",
              "lang": "Spanish",
              "author": "elniniodecristal",
              "url": "/subtitle/3547734-8469656.zip"
            },
            {
              "release_name": "About.a.Place.in.the.Kinki.Region.2025.1080p.AMZN.WEB-DL",
              "name": "kinki.es.srt",
              "lang": "Spanish",
              "author": "SUBDL AI",
              "url": "/subtitle/3918261-8846634.zip"
            }
          ]
        }
        """;

        var handler = new StubHttpMessageHandler(req =>
        {
            capturedUri = req.RequestUri;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(apiJson, Encoding.UTF8, "application/json")
            };
        });

        var source = CreateSource(handler, new PluginConfiguration
        {
            SubtitlesEnabled = true,
            SubdlApiKey = "test-subdl-key"
        });

        var request = new SubtitleSearchRequest
        {
            Name = "近畿地方のある場所について",
            Language = "spa",
            ContentType = VideoContentType.Movie,
            ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt34969899" }
        };

        var results = await source.SearchAsync(request, CancellationToken.None);

        capturedUri.Should().NotBeNull();
        capturedUri!.Query.Should().Contain("imdb_id=tt34969899");
        capturedUri.Query.Should().Contain("languages=ES");
        results.Should().HaveCount(2);
        results[0].IsAiTranslated.Should().BeFalse();
        results[1].IsAiTranslated.Should().BeTrue();
    }

    [Fact]
    public async Task DownloadAsync_HandlesRelativeRedirectAndExtractsSrtFromZip()
    {
        var zipBytes = CreateZipWithSrt("movie.es.srt", "1\n00:00:01,000 --> 00:00:03,000\nHola mundo\n");
        var step = 0;

        var handler = new StubHttpMessageHandler(req =>
        {
            step++;
            if (step == 1)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("/files/actual-sub.zip", UriKind.Relative);
                return redirect;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(zipBytes)
            };
        });

        var source = CreateSource(handler, new PluginConfiguration
        {
            SubtitlesEnabled = true,
            SubdlApiKey = "test-subdl-key"
        });

        var result = await source.DownloadAsync("/subtitle/123.zip|spa", CancellationToken.None);

        result.Should().NotBeNull();
        result!.Format.Should().Be("srt");
        result.Language.Should().Be("spa");
        using var reader = new StreamReader(result.Stream, Encoding.UTF8);
        var text = await reader.ReadToEndAsync();
        text.Should().Contain("Hola mundo");
        step.Should().Be(2);
    }

    [Fact]
    public async Task SearchAsync_ReturnsEmptyWhenApiKeyMissing()
    {
        var handler = new StubHttpMessageHandler(_ => throw new InvalidOperationException("Should not be called"));
        var source = CreateSource(handler, new PluginConfiguration
        {
            SubtitlesEnabled = true,
            SubdlApiKey = ""
        });

        source.IsEnabled.Should().BeFalse();
        var results = await source.SearchAsync(new SubtitleSearchRequest
        {
            Language = "spa",
            ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt34969899" }
        }, CancellationToken.None);

        results.Should().BeEmpty();
    }

    private static SubdlSubtitleSource CreateSource(HttpMessageHandler handler, PluginConfiguration cfg)
    {
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));
        var extractor = new SubtitleArchiveExtractor(NullLogger<SubtitleArchiveExtractor>.Instance, new HttpClient(handler, disposeHandler: false));

        return new SubdlSubtitleSource(
            factoryMock.Object,
            extractor,
            () => cfg,
            NullLogger<SubdlSubtitleSource>.Instance);
    }

    private static byte[] CreateZipWithSrt(string entryName, string content)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry(entryName);
            using var stream = entry.Open();
            var bytes = Encoding.UTF8.GetBytes(content);
            stream.Write(bytes, 0, bytes.Length);
        }

        return ms.ToArray();
    }

    internal sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
