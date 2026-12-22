using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EasyMovie.Plugin.Playback;

/// <summary>
/// ASP.NET middleware that aligns HLS stream-copy <c>segmentLength</c> to 12 seconds
/// for <c>master.m3u8</c>/<c>main.m3u8</c> requests targeting HLS sources.
/// Prevents Jellyfin's default 6s virtual playlist from desynchronizing against
/// upstream HLS sources with 12s keyframes (e.g. voe.sx).
/// </summary>
public sealed class HlsSegmentLengthMiddleware
{
    internal const int TargetSegmentLength = 12;

    private readonly RequestDelegate _next;
    private readonly ILogger<HlsSegmentLengthMiddleware> _logger;

    public HlsSegmentLengthMiddleware(RequestDelegate next, ILogger<HlsSegmentLengthMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public Task InvokeAsync(HttpContext context)
    {
        if (ShouldRewrite(context, out var newQueryString))
        {
            _logger.LogDebug(
                "Aligning HLS segmentLength to {SegmentLength}s for {Path}",
                TargetSegmentLength,
                context.Request.Path.Value);
            context.Request.QueryString = newQueryString;
        }

        return _next(context);
    }

    private static bool ShouldRewrite(HttpContext context, out QueryString newQueryString)
    {
        newQueryString = context.Request.QueryString;

        var itemId = ExtractPlaylistItemId(context.Request.Path.Value);
        if (itemId == Guid.Empty)
        {
            return false;
        }

        var query = context.Request.Query;
        if (query.TryGetValue("allowVideoStreamCopy", out var allowCopy)
            && string.Equals(allowCopy.ToString(), "false", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (query.TryGetValue("segmentLength", out var existingLen)
            && int.TryParse(existingLen.ToString(), out var parsedLen)
            && parsedLen >= TargetSegmentLength)
        {
            return false;
        }

        var mediaSourceId = query.TryGetValue("mediaSourceId", out var msid)
            ? msid.ToString()
            : string.Empty;

        if (!IsHlsSource(context.RequestServices, itemId, mediaSourceId))
        {
            return false;
        }

        var items = new List<KeyValuePair<string, string?>>();
        var replaced = false;
        foreach (var kvp in query)
        {
            if (string.Equals(kvp.Key, "segmentLength", StringComparison.OrdinalIgnoreCase))
            {
                if (!replaced)
                {
                    items.Add(new KeyValuePair<string, string?>("segmentLength", TargetSegmentLength.ToString()));
                    replaced = true;
                }

                continue;
            }

            foreach (var val in kvp.Value)
            {
                items.Add(new KeyValuePair<string, string?>(kvp.Key, val));
            }
        }

        if (!replaced)
        {
            items.Add(new KeyValuePair<string, string?>("segmentLength", TargetSegmentLength.ToString()));
        }

        newQueryString = QueryString.Create(items);
        return true;
    }

    internal static Guid ExtractPlaylistItemId(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return Guid.Empty;
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 3)
        {
            return Guid.Empty;
        }

        if (!string.Equals(segments[0], "Videos", StringComparison.OrdinalIgnoreCase))
        {
            return Guid.Empty;
        }

        if (!string.Equals(segments[2], "master.m3u8", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(segments[2], "main.m3u8", StringComparison.OrdinalIgnoreCase))
        {
            return Guid.Empty;
        }

        return Guid.TryParse(segments[1], out var itemId) ? itemId : Guid.Empty;
    }

    private static bool IsHlsSource(IServiceProvider services, Guid itemId, string mediaSourceId)
    {
        var libraryManager = services.GetService<ILibraryManager>();
        var item = libraryManager?.GetItemById(itemId);
        if (item is null)
        {
            return false;
        }

        if (string.Equals(item.Container, "hls", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var mediaSourceManager = services.GetService<IMediaSourceManager>();
        if (mediaSourceManager is null)
        {
            return false;
        }

        var sources = mediaSourceManager.GetStaticMediaSources(item, enablePathSubstitution: false, user: null);
        if (sources is null || sources.Count == 0)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(mediaSourceId))
        {
            var matched = sources.FirstOrDefault(s =>
                string.Equals(s.Id, mediaSourceId, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
            {
                return string.Equals(matched.Container, "hls", StringComparison.OrdinalIgnoreCase);
            }
        }

        return sources.Any(s => string.Equals(s.Container, "hls", StringComparison.OrdinalIgnoreCase));
    }
}
