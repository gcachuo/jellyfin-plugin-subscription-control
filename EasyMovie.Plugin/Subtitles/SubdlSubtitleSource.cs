using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using EasyMovie.Plugin.Configuration;
using EasyMovie.Plugin.Subtitles.Models;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Subtitles;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace EasyMovie.Plugin.Subtitles;

public sealed class SubdlSubtitleSource : ISubtitleSource
{
    public const string SourceId = "subdl";
    private const string ApiBaseUrl = "https://api.subdl.com/api/v1/subtitles";
    private const string DownloadBaseUrl = "https://dl.subdl.com";

    private static readonly Dictionary<string, string> LanguageMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["spa"] = "ES",
        ["es"] = "ES",
        ["eng"] = "EN",
        ["en"] = "EN",
        ["fre"] = "FR",
        ["fra"] = "FR",
        ["fr"] = "FR",
        ["por"] = "PT",
        ["pt"] = "PT",
        ["jpn"] = "JA",
        ["ja"] = "JA",
        ["ita"] = "IT",
        ["it"] = "IT",
        ["ger"] = "DE",
        ["deu"] = "DE",
        ["de"] = "DE"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly SubtitleArchiveExtractor _extractor;
    private readonly Func<PluginConfiguration?> _configProvider;
    private readonly ILogger<SubdlSubtitleSource> _logger;

    public SubdlSubtitleSource(
        IHttpClientFactory httpClientFactory,
        SubtitleArchiveExtractor extractor,
        Func<PluginConfiguration?> configProvider,
        ILogger<SubdlSubtitleSource> logger)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _extractor = extractor ?? throw new ArgumentNullException(nameof(extractor));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string Name => SourceId;

    public bool IsEnabled
    {
        get
        {
            var cfg = _configProvider();
            return cfg is { SubtitlesEnabled: true } && !string.IsNullOrWhiteSpace(cfg.SubdlApiKey);
        }
    }

    public async Task<IReadOnlyList<SubtitleCandidate>> SearchAsync(
        SubtitleSearchRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var cfg = _configProvider();
        if (cfg is null || !cfg.SubtitlesEnabled || string.IsNullOrWhiteSpace(cfg.SubdlApiKey))
        {
            return [];
        }

        var lang = MapLanguage(request.Language);
        if (lang is null)
        {
            return [];
        }

        var query = BuildQuery(cfg.SubdlApiKey, request, lang);
        if (query is null)
        {
            _logger.LogDebug("SubDL search skipped: no IMDb or TMDB ID available for {Name}", request.Name);
            return [];
        }

        try
        {
            var client = _httpClientFactory.CreateClient("EasyMovie.Subtitles");
            client.Timeout = TimeSpan.FromSeconds(15);

            var requestUri = new Uri($"{ApiBaseUrl}?{query}");
            using var response = await client.GetAsync(requestUri, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("SubDL API returned HTTP {Status} for {Path}", (int)response.StatusCode, ApiBaseUrl);
                return [];
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var parsed = JsonSerializer.Deserialize<SubdlApiResponse>(json, JsonOptions);
            if (parsed is not { Status: true, Subtitles.Count: > 0 })
            {
                return [];
            }

            var results = new List<SubtitleCandidate>(parsed.Subtitles.Count);
            foreach (var sub in parsed.Subtitles)
            {
                if (string.IsNullOrWhiteSpace(sub.Url))
                {
                    continue;
                }

                var release = string.IsNullOrWhiteSpace(sub.ReleaseName) ? sub.Name ?? string.Empty : sub.ReleaseName;
                var author = sub.Author ?? string.Empty;
                var isAi = IsAiTranslation(author, release);
                var payload = $"{sub.Url}|{request.Language}";

                results.Add(new SubtitleCandidate
                {
                    SourceName = SourceId,
                    ExternalId = payload,
                    DisplayName = string.IsNullOrWhiteSpace(sub.Name) ? release : sub.Name,
                    ReleaseName = release,
                    Language = request.Language,
                    Author = author,
                    DownloadUrl = sub.Url,
                    IsAiTranslated = isAi,
                    IsHearingImpaired = sub.HearingImpaired,
                    Format = "srt"
                });
            }

            return results;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning("SubDL search failed for {Name}: {Error}", request.Name, ex.Message);
            return [];
        }
    }

    public async Task<SubtitleResponse?> DownloadAsync(string externalReference, CancellationToken cancellationToken)
    {
        var cfg = _configProvider();
        if (cfg is null || string.IsNullOrWhiteSpace(cfg.SubdlApiKey))
        {
            return null;
        }

        var parts = externalReference.Split('|', 2);
        var rawUrl = parts[0];
        var language = parts.Length > 1 ? parts[1] : "spa";

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return null;
        }

        var uri = BuildDownloadUri(rawUrl, cfg.SubdlApiKey);
        return await _extractor.DownloadAndExtractAsync(uri, language, null, cancellationToken).ConfigureAwait(false);
    }

    internal static Uri BuildDownloadUri(string rawUrl, string apiKey)
    {
        var fullUrl = rawUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                      rawUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? rawUrl
            : $"{DownloadBaseUrl}{(rawUrl.StartsWith('/') ? rawUrl : "/" + rawUrl)}";

        if (!fullUrl.Contains("api_key=", StringComparison.OrdinalIgnoreCase))
        {
            var separator = fullUrl.Contains('?', StringComparison.Ordinal) ? '&' : '?';
            fullUrl = $"{fullUrl}{separator}api_key={Uri.EscapeDataString(apiKey)}";
        }

        return new Uri(fullUrl);
    }

    internal static string? MapLanguage(string? jellyfinLanguage)
    {
        if (string.IsNullOrWhiteSpace(jellyfinLanguage))
        {
            return null;
        }

        return LanguageMap.TryGetValue(jellyfinLanguage.Trim(), out var mapped)
            ? mapped
            : jellyfinLanguage.Trim().Length == 2
                ? jellyfinLanguage.Trim().ToUpperInvariant()
                : null;
    }

    private static string? BuildQuery(string apiKey, SubtitleSearchRequest request, string subdlLanguage)
    {
        var parameters = new List<string>
        {
            $"api_key={Uri.EscapeDataString(apiKey)}",
            $"languages={Uri.EscapeDataString(subdlLanguage)}"
        };

        var imdbId = request.GetProviderId(MetadataProvider.Imdb);
        var tmdbId = request.GetProviderId(MetadataProvider.Tmdb);

        if (!string.IsNullOrWhiteSpace(imdbId))
        {
            parameters.Add($"imdb_id={Uri.EscapeDataString(imdbId.Trim())}");
        }
        else if (!string.IsNullOrWhiteSpace(tmdbId))
        {
            parameters.Add($"tmdb_id={Uri.EscapeDataString(tmdbId.Trim())}");
        }
        else
        {
            return null;
        }

        if (request.ContentType == VideoContentType.Episode)
        {
            parameters.Add("type=tv");
            if (request.ParentIndexNumber.HasValue)
            {
                parameters.Add($"season_number={request.ParentIndexNumber.Value}");
            }

            if (request.IndexNumber.HasValue)
            {
                parameters.Add($"episode_number={request.IndexNumber.Value}");
            }
        }
        else
        {
            parameters.Add("type=movie");
        }

        return string.Join('&', parameters);
    }

    private static bool IsAiTranslation(string author, string releaseName)
    {
        return author.Contains("SUBDL AI", StringComparison.OrdinalIgnoreCase) ||
               author.Contains("AI translated", StringComparison.OrdinalIgnoreCase) ||
               releaseName.Contains("SUBDL AI", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class SubdlApiResponse
    {
        public bool Status { get; set; }
        public List<SubdlSubtitleItem> Subtitles { get; set; } = [];
    }

    private sealed class SubdlSubtitleItem
    {
        [JsonPropertyName("release_name")]
        public string? ReleaseName { get; set; }

        public string? Name { get; set; }

        public string? Lang { get; set; }

        public string? Author { get; set; }

        public string? Url { get; set; }

        [JsonPropertyName("hi")]
        public bool HearingImpaired { get; set; }
    }
}
