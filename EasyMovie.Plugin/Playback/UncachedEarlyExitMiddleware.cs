using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EasyMovie.Plugin.Playback;

/// <summary>
/// ASP.NET middleware that intercepts <c>POST /Items/{id}/PlaybackInfo</c> responses
/// pointing to a <c>webdl-bridge</c> (<c>/bridge/r/</c>) URL. When the bridge is
/// still downloading in the background (<c>503</c> + <c>X-Bridge-Status: downloading</c>),
/// this middleware sends a friendly WebSocket <see cref="MessageCommand"/> toast/alert
/// and rewrites the response to <c>ErrorCode: NoCompatibleStream</c> so clients exit
/// early without playing a placeholder video or buffering indefinitely.
/// </summary>
public sealed class UncachedEarlyExitMiddleware
{
    public const string PreparingHeader = "EasyMovie";
    public const string PreparingMessage = "Preparando el video en segundo plano, intenta de nuevo en unos minutos";
    public const int PreparingTimeoutMs = 8000;

    private const string BridgeRouteMarker = "/bridge/r/";
    private const string BridgeStatusHeader = "X-Bridge-Status";
    private const string DownloadingStatusValue = "downloading";
    private const string ProbeUserAgent = "Lavf/EasyMovieCheck";

    private static readonly Regex DeviceIdHeaderRegex = new(
        @"DeviceId=""([^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HttpClient SharedHttpClient = CreateHttpClient(new HttpClientHandler
    {
        AllowAutoRedirect = false
    });

    private readonly RequestDelegate _next;
    private readonly ILogger<UncachedEarlyExitMiddleware> _logger;
    private readonly HttpClient _httpClient;

    public UncachedEarlyExitMiddleware(
        RequestDelegate next,
        ILogger<UncachedEarlyExitMiddleware> logger)
        : this(next, logger, httpMessageHandler: null)
    {
    }

    internal UncachedEarlyExitMiddleware(
        RequestDelegate next,
        ILogger<UncachedEarlyExitMiddleware> logger,
        HttpMessageHandler? httpMessageHandler)
    {
        _next = next;
        _logger = logger;
        _httpClient = httpMessageHandler is null
            ? SharedHttpClient
            : CreateHttpClient(httpMessageHandler);
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!TryMatchPlaybackInfoPost(context.Request, out var itemId))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var originalBody = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;

        try
        {
            await _next(context).ConfigureAwait(false);
        }
        catch
        {
            context.Response.Body = originalBody;
            throw;
        }

        var rawBytes = buffer.ToArray();
        var contentType = context.Response.ContentType ?? string.Empty;
        if (context.Response.StatusCode != StatusCodes.Status200OK
            || !contentType.Contains("application/json", StringComparison.OrdinalIgnoreCase)
            || rawBytes.Length == 0)
        {
            await WriteOriginalAsync(context, originalBody, rawBytes).ConfigureAwait(false);
            return;
        }

        if (!TryExtractBridgeInfo(rawBytes, out var bridgeUrl, out var playSessionId))
        {
            await WriteOriginalAsync(context, originalBody, rawBytes).ConfigureAwait(false);
            return;
        }

        var isDownloading = await IsBridgeDownloadingAsync(bridgeUrl, context.RequestAborted).ConfigureAwait(false);
        if (!isDownloading)
        {
            await WriteOriginalAsync(context, originalBody, rawBytes).ConfigureAwait(false);
            return;
        }

        await TrySendPreparingToastAsync(context, itemId).ConfigureAwait(false);

        var earlyExitPayload = BuildEarlyExitJson(playSessionId);
        context.Response.Body = originalBody;
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength = earlyExitPayload.Length;
        await originalBody.WriteAsync(earlyExitPayload, context.RequestAborted).ConfigureAwait(false);
    }

    private async Task<bool> IsBridgeDownloadingAsync(string bridgeUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, bridgeUrl);
            request.Headers.TryAddWithoutValidation("User-Agent", ProbeUserAgent);

            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (response.StatusCode != HttpStatusCode.ServiceUnavailable)
            {
                return false;
            }

            if (response.Headers.TryGetValues(BridgeStatusHeader, out var values))
            {
                return values.Any(v => string.Equals(v?.Trim(), DownloadingStatusValue, StringComparison.OrdinalIgnoreCase));
            }

            return false;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Bridge readiness check failed (fail-open) for {BridgeUrl}", bridgeUrl);
            return false;
        }
    }

    private async Task TrySendPreparingToastAsync(HttpContext context, Guid itemId)
    {
        var sessionManager = context.RequestServices.GetService<ISessionManager>();
        if (sessionManager is null)
        {
            return;
        }

        var deviceId = TryExtractDeviceId(context);
        if (string.IsNullOrEmpty(deviceId))
        {
            _logger.LogDebug("Uncached early exit for item {ItemId}: missing deviceId for toast notification", itemId);
            return;
        }

        try
        {
            var session = sessionManager.Sessions?.FirstOrDefault(s =>
                              string.Equals(s.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                          ?? sessionManager.GetSession(deviceId, string.Empty, string.Empty);

            if (session is null)
            {
                _logger.LogDebug("Uncached early exit for item {ItemId}: no active session for device={DeviceId}", itemId, deviceId);
                return;
            }

            await sessionManager
                .SendMessageCommand(
                    session.Id,
                    session.Id,
                    new MessageCommand
                    {
                        Header = PreparingHeader,
                        Text = PreparingMessage,
                        TimeoutMs = PreparingTimeoutMs
                    },
                    CancellationToken.None)
                .ConfigureAwait(false);

            _logger.LogInformation(
                "Sent preparing toast and early-exited PlaybackInfo for item {ItemId} (device={DeviceId})",
                itemId,
                deviceId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to send preparing toast for item {ItemId} (device={DeviceId})", itemId, deviceId);
        }
    }

    private static async Task WriteOriginalAsync(HttpContext context, Stream originalBody, byte[] rawBytes)
    {
        context.Response.Body = originalBody;
        context.Response.ContentLength = rawBytes.Length;
        if (rawBytes.Length > 0)
        {
            await originalBody.WriteAsync(rawBytes, context.RequestAborted).ConfigureAwait(false);
        }
    }

    private static bool TryMatchPlaybackInfoPost(HttpRequest request, out Guid itemId)
    {
        itemId = Guid.Empty;
        if (!HttpMethods.IsPost(request.Method))
        {
            return false;
        }

        var path = request.Path.Value;
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 3
            || !string.Equals(segments[0], "Items", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(segments[2], "PlaybackInfo", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return Guid.TryParse(segments[1], out itemId);
    }

    private static bool TryExtractBridgeInfo(byte[] jsonBytes, out string bridgeUrl, out string? playSessionId)
    {
        bridgeUrl = string.Empty;
        playSessionId = null;

        try
        {
            using var doc = JsonDocument.Parse(jsonBytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (root.TryGetProperty("PlaySessionId", out var psidProp) && psidProp.ValueKind == JsonValueKind.String)
            {
                playSessionId = psidProp.GetString();
            }

            if (!root.TryGetProperty("MediaSources", out var sourcesProp)
                || sourcesProp.ValueKind != JsonValueKind.Array
                || sourcesProp.GetArrayLength() == 0)
            {
                return false;
            }

            var firstSource = sourcesProp[0];
            if (firstSource.ValueKind != JsonValueKind.Object
                || !firstSource.TryGetProperty("Path", out var pathProp)
                || pathProp.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var path = pathProp.GetString();
            if (string.IsNullOrEmpty(path) || !path.Contains(BridgeRouteMarker, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            bridgeUrl = path;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static string TryExtractDeviceId(HttpContext context)
    {
        if (context.Request.Query.TryGetValue("deviceId", out var queryDeviceId))
        {
            var value = queryDeviceId.ToString();
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        var claim = context.User.FindFirst("Jellyfin-DeviceId")?.Value;
        if (!string.IsNullOrWhiteSpace(claim))
        {
            return claim;
        }

        foreach (var headerName in new[] { "Authorization", "X-Emby-Authorization" })
        {
            if (context.Request.Headers.TryGetValue(headerName, out var headerValues))
            {
                var raw = headerValues.ToString();
                var match = DeviceIdHeaderRegex.Match(raw);
                if (match.Success && !string.IsNullOrWhiteSpace(match.Groups[1].Value))
                {
                    return match.Groups[1].Value;
                }
            }
        }

        return string.Empty;
    }

    private static byte[] BuildEarlyExitJson(string? playSessionId)
    {
        var json = JsonSerializer.Serialize(new
        {
            MediaSources = Array.Empty<object>(),
            PlaySessionId = playSessionId,
            ErrorCode = "NoCompatibleStream"
        });
        return Encoding.UTF8.GetBytes(json);
    }

    private static HttpClient CreateHttpClient(HttpMessageHandler handler)
    {
        return new HttpClient(handler, disposeHandler: false)
        {
            Timeout = TimeSpan.FromSeconds(6)
        };
    }
}
