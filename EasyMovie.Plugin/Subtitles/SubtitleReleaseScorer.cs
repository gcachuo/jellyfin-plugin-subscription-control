using System;
using System.Text.RegularExpressions;
using EasyMovie.Plugin.Subtitles.Models;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Subtitles;

namespace EasyMovie.Plugin.Subtitles;

public sealed class SubtitleReleaseScorer
{
    private static readonly string[] Resolutions = ["2160p", "1080p", "720p", "480p"];
    private static readonly string[] Sources = ["web-dl", "webdl", "webrip", "bluray", "bdrip", "brrip", "hdtv", "remux"];
    private static readonly string[] Services = ["amzn", "nf", "netflix", "dsnp", "disney", "hmax", "max", "atvp", "hulu", "pcok"];
    private static readonly string[] Codecs = ["h.265", "h265", "x265", "hevc", "h.264", "h264", "x264", "av1"];

    private static readonly Regex SeasonEpisodeRegex = new(
        @"S(?<season>\d{1,2})[\s._-]*E(?<episode>\d{1,3})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public double Score(
        SubtitleCandidate candidate,
        SubtitleSearchRequest request,
        bool preferHumanOverAi = true)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(request);

        var target = BuildTargetString(request);
        var release = Normalize($"{candidate.ReleaseName} {candidate.DisplayName}");
        double score = 0;

        score += ScoreTokenGroup(target, release, Resolutions, 35);
        score += ScoreSourceGroup(target, release);
        score += ScoreTokenGroup(target, release, Services, 25);
        score += ScoreTokenGroup(target, release, Codecs, 10);

        if (request.ParentIndexNumber.HasValue && request.IndexNumber.HasValue)
        {
            var match = SeasonEpisodeRegex.Match(release);
            if (match.Success &&
                int.TryParse(match.Groups["season"].Value, out var season) &&
                int.TryParse(match.Groups["episode"].Value, out var episode))
            {
                if (season == request.ParentIndexNumber.Value && episode == request.IndexNumber.Value)
                {
                    score += 60;
                }
                else
                {
                    score -= 100;
                }
            }
        }

        if (preferHumanOverAi)
        {
            score += candidate.IsAiTranslated ? -30 : 50;
        }

        if (candidate.IsHearingImpaired)
        {
            score -= 5;
        }

        if (candidate.DownloadCount > 0)
        {
            score += Math.Min(10, Math.Log10(candidate.DownloadCount + 1) * 3);
        }

        return score;
    }

    private static double ScoreTokenGroup(string target, string release, string[] tokens, double weight)
    {
        foreach (var token in tokens)
        {
            if (ContainsToken(target, token) && ContainsToken(release, token))
            {
                return weight;
            }
        }

        return 0;
    }

    private static double ScoreSourceGroup(string target, string release)
    {
        var targetWebDl = ContainsToken(target, "web-dl") || ContainsToken(target, "webdl");
        var releaseWebDl = ContainsToken(release, "web-dl") || ContainsToken(release, "webdl");
        if (targetWebDl && releaseWebDl)
        {
            return 30;
        }

        return ScoreTokenGroup(target, release, Sources, 25);
    }

    private static bool ContainsToken(string haystack, string token)
    {
        return haystack.Contains(token, StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildTargetString(SubtitleSearchRequest request)
    {
        var parts = $"{request.MediaPath} {request.Name}";
        if (request.ParentIndexNumber.HasValue && request.IndexNumber.HasValue)
        {
            parts += $" S{request.ParentIndexNumber.Value:D2}E{request.IndexNumber.Value:D2}";
        }

        return Normalize(parts);
    }

    private static string Normalize(string value)
    {
        return (value ?? string.Empty).ToLowerInvariant();
    }
}
