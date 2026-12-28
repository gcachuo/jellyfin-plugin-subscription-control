using EasyMovie.Plugin.Subtitles;
using EasyMovie.Plugin.Subtitles.Models;
using FluentAssertions;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Subtitles;
using Xunit;

namespace EasyMovie.Plugin.Tests.Subtitles;

public class SubtitleReleaseScorerTests
{
    private readonly SubtitleReleaseScorer _scorer = new();

    [Fact]
    public void Score_PrefersExactWebDlMatchAndHumanOverAi()
    {
        var request = new SubtitleSearchRequest
        {
            Name = "About a Place in the Kinki Region",
            MediaPath = "/media/Movies/About.a.Place.in.the.Kinki.Region.2025.1080p.AMZN.WEB-DL.H.264.mkv",
            ContentType = VideoContentType.Movie,
            Language = "spa"
        };

        var exactHuman = new SubtitleCandidate
        {
            ReleaseName = "KINKI.2025.1080p.AMZN.WEB-DL.DDP5.1.H.264-Dreamingbleu",
            IsAiTranslated = false
        };
        var exactAi = new SubtitleCandidate
        {
            ReleaseName = "About.a.Place.in.the.Kinki.Region.2025.1080p.AMZN.WEB-DL.DDP5.1.H.264-Dreamingbleu",
            IsAiTranslated = true
        };
        var wrongSource = new SubtitleCandidate
        {
            ReleaseName = "KINKI.2025.720p.BluRay.x265",
            IsAiTranslated = false
        };

        var humanScore = _scorer.Score(exactHuman, request, preferHumanOverAi: true);
        var aiScore = _scorer.Score(exactAi, request, preferHumanOverAi: true);
        var wrongScore = _scorer.Score(wrongSource, request, preferHumanOverAi: true);

        humanScore.Should().BeGreaterThan(aiScore);
        humanScore.Should().BeGreaterThan(wrongScore);
    }

    [Fact]
    public void Score_MatchesEpisodeAndPenalizesWrongEpisode()
    {
        var request = new SubtitleSearchRequest
        {
            Name = "Show",
            MediaPath = "/media/Series/Show.S02E05.1080p.WEB-DL.mkv",
            ContentType = VideoContentType.Episode,
            ParentIndexNumber = 2,
            IndexNumber = 5,
            Language = "spa"
        };

        var rightEp = new SubtitleCandidate { ReleaseName = "Show.S02E05.1080p.WEB-DL" };
        var wrongEp = new SubtitleCandidate { ReleaseName = "Show.S02E06.1080p.WEB-DL" };

        _scorer.Score(rightEp, request).Should().BeGreaterThan(_scorer.Score(wrongEp, request));
    }
}
