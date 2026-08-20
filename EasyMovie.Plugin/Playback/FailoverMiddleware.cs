using System;
using System.Threading.Tasks;
using MediaBrowser.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EasyMovie.Plugin.Playback;

/// <summary>
/// ASP.NET middleware that intercepts <see cref="FfmpegException"/> thrown
/// during HLS segment requests. When FFmpeg fails (e.g. CDN unreachable),
/// the exception is captured before the client receives a 500 response,
/// and a failover <c>PlayCommand</c> is sent via WebSocket to switch to
/// the next available MediaSource.
/// </summary>
public sealed class FailoverMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<FailoverMiddleware> _logger;

    public FailoverMiddleware(RequestDelegate next, ILogger<FailoverMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await _next(context).ConfigureAwait(false);
        }
        catch (FfmpegException ex) when (ShouldHandle(context))
        {
            await TryTriggerFailover(context, ex).ConfigureAwait(false);
            throw;
        }

        // Jellyfin's ExceptionMiddleware (inner) catches FfmpegException,
        // sets StatusCode=500, writes error body, and returns normally.
        // Our catch block above never fires. Detect the failure by checking
        // the response status code after _next returns.
        if (ShouldHandle(context) && context.Response.StatusCode >= 500)
        {
            await TryTriggerFailover(context, ffmpegException: null).ConfigureAwait(false);
        }
    }

    private async Task TryTriggerFailover(HttpContext context, FfmpegException? ffmpegException)
    {
        var (itemId, mediaSourceId, deviceId, playSessionId) = ExtractParams(context);
        if (itemId == Guid.Empty || string.IsNullOrEmpty(mediaSourceId) || string.IsNullOrEmpty(deviceId))
        {
            _logger.LogDebug("HLS failure but missing params: itemId={ItemId} mediaSourceId={MediaSourceId} deviceId={DeviceId}", itemId, mediaSourceId, deviceId);
            return;
        }

        // Resolve lazily from the request scope — the service may not be
        // available during early startup before the plugin is fully loaded.
        var failoverService = context.RequestServices.GetService<MediaSourceFailoverService>();
        if (failoverService is null)
        {
            return;
        }

        try
        {
            await failoverService
                .TriggerFailoverFromHlsErrorAsync(itemId, mediaSourceId, deviceId, playSessionId, ffmpegException)
                .ConfigureAwait(false);
        }
        catch (Exception failoverEx)
        {
            _logger.LogError(failoverEx, "Error triggering failover from HLS middleware for item {ItemId}", itemId);
        }
    }

    private static bool ShouldHandle(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        if (!path.StartsWith("/Videos/", StringComparison.OrdinalIgnoreCase)
            && !path.StartsWith("/Audio/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return path.Contains("/hls1/", StringComparison.OrdinalIgnoreCase)
            || path.Contains("live.m3u8", StringComparison.OrdinalIgnoreCase)
            || path.Contains("master.m3u8", StringComparison.OrdinalIgnoreCase);
    }

    private static (Guid ItemId, string MediaSourceId, string DeviceId, string PlaySessionId) ExtractParams(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var itemId = segments.Length >= 2 && Guid.TryParse(segments[1], out var id) ? id : Guid.Empty;

        var query = context.Request.Query;
        var mediaSourceId = query.TryGetValue("mediaSourceId", out var msid) ? msid.ToString() : string.Empty;
        var deviceId = query.TryGetValue("deviceId", out var did) ? did.ToString() : string.Empty;
        var playSessionId = query.TryGetValue("playSessionId", out var psid) ? psid.ToString() : string.Empty;

        return (itemId, mediaSourceId, deviceId, playSessionId);
    }
}
