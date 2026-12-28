using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EasyMovie.Plugin.Configuration;
using EasyMovie.Plugin.Subtitles;
using EasyMovie.Plugin.Subtitles.Models;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Subtitles;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;

namespace EasyMovie.Plugin.Providers;

public sealed class EasyMovieSubtitleProvider : ISubtitleProvider
{
    private readonly IReadOnlyList<ISubtitleSource> _sources;
    private readonly SubtitleReleaseScorer _scorer;
    private readonly Func<PluginConfiguration?> _configProvider;
    private readonly ILogger<EasyMovieSubtitleProvider> _logger;

    public EasyMovieSubtitleProvider(
        IEnumerable<ISubtitleSource> sources,
        SubtitleReleaseScorer scorer,
        Func<PluginConfiguration?> configProvider,
        ILogger<EasyMovieSubtitleProvider> logger)
    {
        _sources = (sources ?? throw new ArgumentNullException(nameof(sources))).ToList();
        _scorer = scorer ?? throw new ArgumentNullException(nameof(scorer));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string Name => "EasyMovie Subtitles";

    public IEnumerable<VideoContentType> SupportedMediaTypes =>
    [
        VideoContentType.Movie,
        VideoContentType.Episode
    ];

    public async Task<IEnumerable<RemoteSubtitleInfo>> Search(
        SubtitleSearchRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var cfg = _configProvider();
        if (cfg is null || !cfg.SubtitlesEnabled)
        {
            return [];
        }

        var activeSources = _sources.Where(s => s.IsEnabled).ToList();
        if (activeSources.Count == 0)
        {
            return [];
        }

        var tasks = activeSources.Select(source => SafeSearchAsync(source, request, cancellationToken));
        var batches = await Task.WhenAll(tasks).ConfigureAwait(false);

        var preferHuman = cfg.SubtitlesPreferHumanOverAi;
        var includeAiFallback = cfg.SubtitlesIncludeAiFallback;

        var candidates = batches
            .SelectMany(b => b)
            .Where(c => includeAiFallback || !c.IsAiTranslated)
            .Select(c =>
            {
                c.Score = _scorer.Score(c, request, preferHuman);
                return c;
            })
            .OrderByDescending(c => c.Score)
            .ThenByDescending(c => c.DownloadCount)
            .ToList();

        return candidates.Select(ToRemoteSubtitleInfo).ToList();
    }

    public async Task<SubtitleResponse> GetSubtitles(string id, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("Subtitle ID cannot be empty.", nameof(id));
        }

        var separatorIndex = id.IndexOf('|', StringComparison.Ordinal);
        if (separatorIndex <= 0 || separatorIndex >= id.Length - 1)
        {
            throw new ArgumentException("Invalid EasyMovie subtitle ID format.", nameof(id));
        }

        var sourceName = id[..separatorIndex];
        var encodedRef = id[(separatorIndex + 1)..];
        var source = _sources.FirstOrDefault(s =>
            string.Equals(s.Name, sourceName, StringComparison.OrdinalIgnoreCase));

        if (source is null)
        {
            throw new InvalidOperationException($"Unknown subtitle source '{sourceName}'.");
        }

        var externalRef = DecodeReference(encodedRef);
        var response = await source.DownloadAsync(externalRef, cancellationToken).ConfigureAwait(false);
        if (response is null)
        {
            throw new InvalidOperationException($"Failed to download subtitle from '{sourceName}'.");
        }

        return response;
    }

    private async Task<IReadOnlyList<SubtitleCandidate>> SafeSearchAsync(
        ISubtitleSource source,
        SubtitleSearchRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await source.SearchAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Subtitle source {Source} failed during search: {Error}", source.Name, ex.Message);
            return [];
        }
    }

    private RemoteSubtitleInfo ToRemoteSubtitleInfo(SubtitleCandidate candidate)
    {
        var aiTag = candidate.IsAiTranslated ? " [AI]" : string.Empty;
        return new RemoteSubtitleInfo
        {
            Id = $"{candidate.SourceName}|{EncodeReference(candidate.ExternalId)}",
            Name = $"{candidate.DisplayName}{aiTag} ({candidate.SourceName})",
            ProviderName = Name,
            Format = candidate.Format,
            Author = candidate.Author,
            DownloadCount = candidate.DownloadCount,
            CommunityRating = candidate.CommunityRating,
            HearingImpaired = candidate.IsHearingImpaired,
            AiTranslated = candidate.IsAiTranslated,
            ThreeLetterISOLanguageName = candidate.Language
        };
    }

    internal static string EncodeReference(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    internal static string DecodeReference(string encoded)
    {
        var normalized = encoded.Replace('-', '+').Replace('_', '/');
        var padding = normalized.Length % 4;
        if (padding > 0)
        {
            normalized = normalized.PadRight(normalized.Length + (4 - padding), '=');
        }

        return Encoding.UTF8.GetString(Convert.FromBase64String(normalized));
    }
}
