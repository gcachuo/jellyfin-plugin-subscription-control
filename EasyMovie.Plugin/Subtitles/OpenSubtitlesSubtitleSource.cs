using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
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

public sealed class OpenSubtitlesSubtitleSource : ISubtitleSource
{
    public const string SourceId = "opensubtitles";
    private const string DefaultApiHost = "https://api.opensubtitles.com";
    private const string UserAgentValue = "EasyMovie.Plugin/1.0";

    private static readonly Dictionary<string, string> LanguageMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["spa"] = "es",
        ["es"] = "es",
        ["eng"] = "en",
        ["en"] = "en",
        ["fre"] = "fr",
        ["fra"] = "fr",
        ["fr"] = "fr",
        ["por"] = "pt-pt",
        ["pob"] = "pt-br",
        ["pt"] = "pt-pt",
        ["jpn"] = "ja",
        ["ja"] = "ja",
        ["ita"] = "it",
        ["it"] = "it",
        ["ger"] = "de",
        ["deu"] = "de",
        ["de"] = "de"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly SubtitleArchiveExtractor _extractor;
    private readonly Func<PluginConfiguration?> _configProvider;
    private readonly ILogger<OpenSubtitlesSubtitleSource> _logger;
    private readonly SemaphoreSlim _authLock = new(1, 1);

    private string? _cachedToken;
    private string _apiBaseHost = DefaultApiHost;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public OpenSubtitlesSubtitleSource(
        IHttpClientFactory httpClientFactory,
        SubtitleArchiveExtractor extractor,
        Func<PluginConfiguration?> configProvider,
        ILogger<OpenSubtitlesSubtitleSource> logger)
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
            return cfg is { SubtitlesEnabled: true, OpenSubtitlesEnabled: true } &&
                   !string.IsNullOrWhiteSpace(cfg.OpenSubtitlesApiKey);
        }
    }

    public async Task<IReadOnlyList<SubtitleCandidate>> SearchAsync(
        SubtitleSearchRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var cfg = _configProvider();
        if (cfg is null || !cfg.SubtitlesEnabled || !cfg.OpenSubtitlesEnabled ||
            string.IsNullOrWhiteSpace(cfg.OpenSubtitlesApiKey))
        {
            return [];
        }

        var lang = MapLanguage(request.Language);
        if (lang is null)
        {
            return [];
        }

        var query = BuildSearchQuery(request, lang);
        if (query is null)
        {
            return [];
        }

        try
        {
            var client = CreateClient();
            var token = await EnsureTokenAsync(client, cfg, forceRefresh: false, cancellationToken)
                .ConfigureAwait(false);

            var searchUri = new Uri($"{_apiBaseHost}/api/v1/subtitles?{query}");
            using var msg = BuildRequest(HttpMethod.Get, searchUri, cfg.OpenSubtitlesApiKey, token);
            using var response = await client.SendAsync(msg, cancellationToken).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.Unauthorized && HasCredentials(cfg))
            {
                token = await EnsureTokenAsync(client, cfg, forceRefresh: true, cancellationToken)
                    .ConfigureAwait(false);
                using var retryMsg = BuildRequest(HttpMethod.Get, searchUri, cfg.OpenSubtitlesApiKey, token);
                using var retryResponse = await client.SendAsync(retryMsg, cancellationToken).ConfigureAwait(false);
                return await ParseSearchResponseAsync(retryResponse, request.Language, cancellationToken)
                    .ConfigureAwait(false);
            }

            return await ParseSearchResponseAsync(response, request.Language, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning("OpenSubtitles search failed for {Name}: {Error}", request.Name, ex.Message);
            return [];
        }
    }

    public async Task<SubtitleResponse?> DownloadAsync(string externalReference, CancellationToken cancellationToken)
    {
        var cfg = _configProvider();
        if (cfg is null || string.IsNullOrWhiteSpace(cfg.OpenSubtitlesApiKey))
        {
            return null;
        }

        var parts = externalReference.Split('|', 2);
        if (!int.TryParse(parts[0], out var fileId) || fileId <= 0)
        {
            return null;
        }

        var language = parts.Length > 1 ? parts[1] : "spa";

        try
        {
            var client = CreateClient();
            var token = await EnsureTokenAsync(client, cfg, forceRefresh: false, cancellationToken)
                .ConfigureAwait(false);

            var link = await RequestDownloadLinkAsync(client, cfg.OpenSubtitlesApiKey, token, fileId, cancellationToken)
                .ConfigureAwait(false);

            if (link is null && HasCredentials(cfg))
            {
                token = await EnsureTokenAsync(client, cfg, forceRefresh: true, cancellationToken)
                    .ConfigureAwait(false);
                link = await RequestDownloadLinkAsync(client, cfg.OpenSubtitlesApiKey, token, fileId, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (link is null || !Uri.TryCreate(link, UriKind.Absolute, out var downloadUri))
            {
                return null;
            }

            return await _extractor.DownloadAndExtractAsync(downloadUri, language, null, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning("OpenSubtitles download failed for file_id={FileId}: {Error}", fileId, ex.Message);
            return null;
        }
    }

    private async Task<string?> RequestDownloadLinkAsync(
        HttpClient client,
        string apiKey,
        string? token,
        int fileId,
        CancellationToken cancellationToken)
    {
        var uri = new Uri($"{_apiBaseHost}/api/v1/download");
        using var msg = BuildRequest(HttpMethod.Post, uri, apiKey, token);
        msg.Content = new StringContent(
            JsonSerializer.Serialize(new { file_id = fileId }),
            Encoding.UTF8,
            "application/json");

        using var response = await client.SendAsync(msg, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("OpenSubtitles download endpoint returned HTTP {Status} for file_id={FileId}", (int)response.StatusCode, fileId);
            return null;
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var parsed = JsonSerializer.Deserialize<OpenSubtitlesDownloadResponse>(json, JsonOptions);
        return parsed?.Link;
    }

    private async Task<string?> EnsureTokenAsync(
        HttpClient client,
        PluginConfiguration cfg,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        if (!HasCredentials(cfg))
        {
            return null;
        }

        if (!forceRefresh && _cachedToken is not null && DateTimeOffset.UtcNow < _tokenExpiresAt)
        {
            return _cachedToken;
        }

        await _authLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && _cachedToken is not null && DateTimeOffset.UtcNow < _tokenExpiresAt)
            {
                return _cachedToken;
            }

            var loginUri = new Uri($"{DefaultApiHost}/api/v1/login");
            using var msg = BuildRequest(HttpMethod.Post, loginUri, cfg.OpenSubtitlesApiKey, token: null);
            msg.Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    username = cfg.OpenSubtitlesUsername,
                    password = cfg.OpenSubtitlesPassword
                }),
                Encoding.UTF8,
                "application/json");

            using var response = await client.SendAsync(msg, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("OpenSubtitles login returned HTTP {Status}", (int)response.StatusCode);
                _cachedToken = null;
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var parsed = JsonSerializer.Deserialize<OpenSubtitlesLoginResponse>(json, JsonOptions);
            if (parsed is null || string.IsNullOrWhiteSpace(parsed.Token))
            {
                return null;
            }

            _cachedToken = parsed.Token;
            _tokenExpiresAt = DateTimeOffset.UtcNow.AddHours(12);

            if (!string.IsNullOrWhiteSpace(parsed.BaseUrl))
            {
                var host = parsed.BaseUrl.Trim();
                _apiBaseHost = host.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? host.TrimEnd('/')
                    : $"https://{host.TrimEnd('/')}";
            }

            return _cachedToken;
        }
        finally
        {
            _authLock.Release();
        }
    }

    private async Task<IReadOnlyList<SubtitleCandidate>> ParseSearchResponseAsync(
        HttpResponseMessage response,
        string requestedLanguage,
        CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("OpenSubtitles API returned HTTP {Status}", (int)response.StatusCode);
            return [];
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var parsed = JsonSerializer.Deserialize<OpenSubtitlesSearchResponse>(json, JsonOptions);
        if (parsed?.Data is null || parsed.Data.Count == 0)
        {
            return [];
        }

        var results = new List<SubtitleCandidate>(parsed.Data.Count);
        foreach (var item in parsed.Data)
        {
            var attrs = item.Attributes;
            if (attrs?.Files is null || attrs.Files.Count == 0)
            {
                continue;
            }

            var file = attrs.Files[0];
            if (file.FileId <= 0)
            {
                continue;
            }

            var release = attrs.Release ?? file.FileName ?? string.Empty;
            results.Add(new SubtitleCandidate
            {
                SourceName = SourceId,
                ExternalId = $"{file.FileId}|{requestedLanguage}",
                DisplayName = string.IsNullOrWhiteSpace(file.FileName) ? release : file.FileName,
                ReleaseName = release,
                Language = requestedLanguage,
                Author = attrs.Uploader?.Name ?? string.Empty,
                IsAiTranslated = attrs.AiTranslated || attrs.MachineTranslated,
                IsHearingImpaired = attrs.HearingImpaired,
                DownloadCount = attrs.DownloadCount,
                CommunityRating = attrs.Ratings,
                Format = "srt"
            });
        }

        return results;
    }

    private HttpClient CreateClient()
    {
        var client = _httpClientFactory.CreateClient("EasyMovie.Subtitles");
        client.Timeout = TimeSpan.FromSeconds(15);
        return client;
    }

    private static HttpRequestMessage BuildRequest(HttpMethod method, Uri uri, string apiKey, string? token)
    {
        var msg = new HttpRequestMessage(method, uri);
        msg.Headers.Add("Api-Key", apiKey);
        msg.Headers.TryAddWithoutValidation("User-Agent", UserAgentValue);
        if (!string.IsNullOrWhiteSpace(token))
        {
            msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return msg;
    }

    private static bool HasCredentials(PluginConfiguration cfg) =>
        !string.IsNullOrWhiteSpace(cfg.OpenSubtitlesUsername) &&
        !string.IsNullOrWhiteSpace(cfg.OpenSubtitlesPassword);

    internal static string? MapLanguage(string? jellyfinLanguage)
    {
        if (string.IsNullOrWhiteSpace(jellyfinLanguage))
        {
            return null;
        }

        return LanguageMap.TryGetValue(jellyfinLanguage.Trim(), out var mapped)
            ? mapped
            : jellyfinLanguage.Trim().Length == 2
                ? jellyfinLanguage.Trim().ToLowerInvariant()
                : null;
    }

    private static string? BuildSearchQuery(SubtitleSearchRequest request, string osLanguage)
    {
        var parameters = new List<string>
        {
            $"languages={Uri.EscapeDataString(osLanguage)}"
        };

        var imdbRaw = request.GetProviderId(MetadataProvider.Imdb);
        var tmdbRaw = request.GetProviderId(MetadataProvider.Tmdb);

        if (!string.IsNullOrWhiteSpace(imdbRaw))
        {
            var numericImdb = imdbRaw.Trim().TrimStart('t', 'T');
            if (int.TryParse(numericImdb, out var imdbNumber))
            {
                parameters.Add($"imdb_id={imdbNumber}");
            }
        }
        else if (!string.IsNullOrWhiteSpace(tmdbRaw))
        {
            parameters.Add($"tmdb_id={Uri.EscapeDataString(tmdbRaw.Trim())}");
        }

        if (parameters.Count == 1)
        {
            return null;
        }

        if (request.ContentType == VideoContentType.Episode)
        {
            parameters.Add("type=episode");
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

    private sealed class OpenSubtitlesLoginResponse
    {
        public string? Token { get; set; }

        [JsonPropertyName("base_url")]
        public string? BaseUrl { get; set; }
    }

    private sealed class OpenSubtitlesDownloadResponse
    {
        public string? Link { get; set; }
    }

    private sealed class OpenSubtitlesSearchResponse
    {
        public List<OpenSubtitlesDataItem>? Data { get; set; }
    }

    private sealed class OpenSubtitlesDataItem
    {
        public OpenSubtitlesAttributes? Attributes { get; set; }
    }

    private sealed class OpenSubtitlesAttributes
    {
        public string? Release { get; set; }

        [JsonPropertyName("download_count")]
        public int DownloadCount { get; set; }

        public float? Ratings { get; set; }

        [JsonPropertyName("hearing_impaired")]
        public bool HearingImpaired { get; set; }

        [JsonPropertyName("ai_translated")]
        public bool AiTranslated { get; set; }

        [JsonPropertyName("machine_translated")]
        public bool MachineTranslated { get; set; }

        public OpenSubtitlesUploader? Uploader { get; set; }

        public List<OpenSubtitlesFile>? Files { get; set; }
    }

    private sealed class OpenSubtitlesUploader
    {
        public string? Name { get; set; }
    }

    private sealed class OpenSubtitlesFile
    {
        [JsonPropertyName("file_id")]
        public int FileId { get; set; }

        [JsonPropertyName("file_name")]
        public string? FileName { get; set; }
    }
}
