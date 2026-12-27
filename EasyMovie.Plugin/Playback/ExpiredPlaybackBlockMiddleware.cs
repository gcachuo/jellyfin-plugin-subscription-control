using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using EasyMovie.Plugin.Api;
using EasyMovie.Plugin.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EasyMovie.Plugin.Playback;

/// <summary>
/// ASP.NET middleware that enforces expired subscription blocking server-side
/// so clients that ignore WebSocket remote commands (e.g. Jellyfin Roku) cannot
/// bypass playback restrictions.
/// </summary>
public sealed class ExpiredPlaybackBlockMiddleware
{
    private const string ExpiredJsonBody = "{\"error\":\"Subscription expired\"}";

    private readonly RequestDelegate _next;
    private readonly ILogger<ExpiredPlaybackBlockMiddleware> _logger;

    public ExpiredPlaybackBlockMiddleware(
        RequestDelegate next,
        ILogger<ExpiredPlaybackBlockMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!TryMatchPlaybackRoute(context.Request.Path.Value, out var itemId, out var isPlaybackInfo))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        if (!TryExtractUserId(context, out var userId))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var services = context.RequestServices;
        var configProvider = services.GetService<Func<PluginConfiguration?>>();
        var config = configProvider?.Invoke() ?? Plugin.Instance?.Configuration;
        var userManager = services.GetService<IUserManager>();
        var libraryManager = services.GetService<ILibraryManager>();
        var videoLibrary = services.GetService<IPrerollVideoLibraryService>();
        var subscriptionClient = services.GetService<SubscriptionClient>();

        if (config is null
            || userManager is null
            || libraryManager is null
            || videoLibrary is null
            || subscriptionClient is null)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var item = libraryManager.GetItemById(itemId);
        if (item is null || videoLibrary.IsPluginVideo(item.Path, config))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var user = userManager.GetUserById(userId);
        if (user is null)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var status = await subscriptionClient
            .GetStatusAsync(user, config, context.RequestAborted)
            .ConfigureAwait(false);

        if (!status.IsExpired)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        if (isPlaybackInfo && TryResolveExpiredItem(config, videoLibrary, out var expiredItemId))
        {
            context.Request.Path = new PathString($"/Items/{expiredItemId:N}/PlaybackInfo");
            context.Request.QueryString = RemoveQueryParam(context.Request.Query, "mediaSourceId");

            _logger.LogWarning(
                "Redirecting expired user {User} ({UserId}) PlaybackInfo for item {ItemId} to expired video {ExpiredItemId}",
                user.Username,
                user.Id,
                itemId,
                expiredItemId);

            await _next(context).ConfigureAwait(false);
            return;
        }

        _logger.LogWarning(
            "Blocking expired user {User} ({UserId}) from {Path}",
            user.Username,
            user.Id,
            context.Request.Path.Value);

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(ExpiredJsonBody, context.RequestAborted).ConfigureAwait(false);
    }

    private static bool TryMatchPlaybackRoute(string? path, out Guid itemId, out bool isPlaybackInfo)
    {
        itemId = Guid.Empty;
        isPlaybackInfo = false;

        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 3)
        {
            return false;
        }

        if (!Guid.TryParse(segments[1], out itemId))
        {
            return false;
        }

        if (string.Equals(segments[0], "Items", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[2], "PlaybackInfo", StringComparison.OrdinalIgnoreCase)
            && segments.Length == 3)
        {
            isPlaybackInfo = true;
            return true;
        }

        if (string.Equals(segments[0], "Videos", StringComparison.OrdinalIgnoreCase))
        {
            var segment2 = segments[2];
            if (segment2.StartsWith("stream", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segment2, "master.m3u8", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segment2, "main.m3u8", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segment2, "live.m3u8", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segment2, "hls1", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        itemId = Guid.Empty;
        return false;
    }

    private static bool TryExtractUserId(HttpContext context, out Guid userId)
    {
        if (context.Request.Query.TryGetValue("userId", out var queryUserId)
            && Guid.TryParse(queryUserId.ToString(), out userId))
        {
            return true;
        }

        var claim = context.User.FindFirst("Jellyfin-UserId")?.Value;
        if (!string.IsNullOrWhiteSpace(claim) && Guid.TryParse(claim, out userId))
        {
            return true;
        }

        userId = Guid.Empty;
        return false;
    }

    private static bool TryResolveExpiredItem(
        PluginConfiguration config,
        IPrerollVideoLibraryService videoLibrary,
        out Guid expiredItemId)
    {
        expiredItemId = Guid.Empty;
        var expiredPath = config.Videos.Expired;
        if (string.IsNullOrWhiteSpace(expiredPath) || !File.Exists(expiredPath))
        {
            return false;
        }

        var expiredItem = videoLibrary.GetOrCreateLibraryItem(expiredPath);
        if (expiredItem is null)
        {
            return false;
        }

        expiredItemId = expiredItem.Id;
        return true;
    }

    private static QueryString RemoveQueryParam(IQueryCollection query, string paramName)
    {
        var items = new List<KeyValuePair<string, string?>>();
        foreach (var kvp in query)
        {
            if (string.Equals(kvp.Key, paramName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var value in kvp.Value)
            {
                items.Add(new KeyValuePair<string, string?>(kvp.Key, value));
            }
        }

        return QueryString.Create(items);
    }
}
