using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using EasyMovie.Plugin.Configuration;
using EasyMovie.Plugin.Playback;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace EasyMovie.Plugin.Api;

[ApiController]
[Route("EasyMoviePreroll")]
public sealed class EasyMoviePrerollController : ControllerBase
{
    private readonly SubscriptionClient _subscriptionClient;
    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IPrerollConfigurationProvider _configurationProvider;
    private readonly IPrerollVideoLibraryService _videoLibraryService;
    private readonly IPrerollMainItemWarmupService _mainItemWarmupService;
    private readonly ILogger<EasyMoviePrerollController> _logger;

    public EasyMoviePrerollController(
        SubscriptionClient subscriptionClient,
        IUserManager userManager,
        ILibraryManager libraryManager,
        IPrerollConfigurationProvider configurationProvider,
        IPrerollVideoLibraryService videoLibraryService,
        IPrerollMainItemWarmupService mainItemWarmupService,
        ILogger<EasyMoviePrerollController> logger)
    {
        _subscriptionClient = subscriptionClient;
        _userManager = userManager;
        _libraryManager = libraryManager;
        _configurationProvider = configurationProvider;
        _videoLibraryService = videoLibraryService;
        _mainItemWarmupService = mainItemWarmupService;
        _logger = logger;
    }

    [AllowAnonymous]
    [HttpGet("overlay.js")]
    public IActionResult GetOverlayScript([FromQuery] string? v = null)
    {
        using var stream = typeof(EasyMoviePrerollController).Assembly
            .GetManifestResourceStream("EasyMovie.Plugin.Web.overlay.js");
        if (stream is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = string.IsNullOrWhiteSpace(v)
            ? "no-cache"
            : "public, max-age=86400";

        using var reader = new StreamReader(stream);
        return Content(reader.ReadToEnd(), "application/javascript");
    }

    [Authorize]
    [HttpGet("Decision")]
    public async Task<ActionResult<PrerollDecisionDto>> GetDecision(
        [FromQuery] Guid itemId,
        CancellationToken cancellationToken)
    {
        var userIdValue = User.FindFirst("Jellyfin-UserId")?.Value;
        if (!Guid.TryParse(userIdValue, out var userId))
        {
            return Unauthorized();
        }

        var user = _userManager.GetUserById(userId);
        var config = _configurationProvider.GetConfiguration();
        var item = _libraryManager.GetItemById(itemId);
        if (user is null || config is null || item is null)
        {
            _logger.LogInformation("Decision: none (user={User}, config={Config}, item={Item}) for {ItemId}", user?.Username, config is not null ? "ok" : "null", item?.Name, itemId);
            return Ok(PrerollDecisionDto.None);
        }

        if (_videoLibraryService.IsPluginVideo(item.Path, config))
        {
            _logger.LogInformation("Decision: none (plugin video) for {ItemId}", itemId);
            return Ok(PrerollDecisionDto.None);
        }

        var decision = await BuildOverlayDecisionAsync(user, config, cancellationToken).ConfigureAwait(false);
        if (decision.Strategy == "overlay")
        {
            _mainItemWarmupService.TriggerWarmUp(item, user);
        }

        _logger.LogInformation("Decision: {Strategy} for {ItemId}, user={User}, introItemId={IntroItemId}", decision.Strategy, itemId, user.Username, decision.IntroItemId);
        return Ok(decision);
    }

    [Authorize]
    [HttpGet("Preload")]
    public async Task<ActionResult<PrerollDecisionDto>> GetPreload(CancellationToken cancellationToken)
    {
        var userIdValue = User.FindFirst("Jellyfin-UserId")?.Value;
        if (!Guid.TryParse(userIdValue, out var userId))
        {
            return Unauthorized();
        }

        var user = _userManager.GetUserById(userId);
        var config = _configurationProvider.GetConfiguration();
        if (user is null || config is null)
        {
            return Ok(PrerollDecisionDto.None);
        }

        var decision = await BuildOverlayDecisionAsync(user, config, cancellationToken).ConfigureAwait(false);
        return Ok(decision);
    }

    [Authorize]
    [HttpPost("WarmupMain")]
    public IActionResult WarmupMain([FromQuery] Guid itemId)
    {
        var userIdValue = User.FindFirst("Jellyfin-UserId")?.Value;
        if (!Guid.TryParse(userIdValue, out var userId))
        {
            return Unauthorized();
        }

        var user = _userManager.GetUserById(userId);
        var config = _configurationProvider.GetConfiguration();
        var item = _libraryManager.GetItemById(itemId);
        if (user is null || config is null || item is null || _videoLibraryService.IsPluginVideo(item.Path, config))
        {
            return NoContent();
        }

        _mainItemWarmupService.TriggerWarmUp(item, user);
        return NoContent();
    }

    private async Task<PrerollDecisionDto> BuildOverlayDecisionAsync(
        User user,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        var status = await _subscriptionClient.GetStatusAsync(user, config, cancellationToken).ConfigureAwait(false);
        if (status.IsExpired)
        {
            return PrerollDecisionDto.None;
        }

        var path = new PrerollVideoSelector().Select(status, config.Videos);
        var introItem = string.IsNullOrWhiteSpace(path)
            ? null
            : _videoLibraryService.GetOrCreateLibraryItem(path);

        if (introItem is null)
        {
            return PrerollDecisionDto.None;
        }

        var ttlSeconds = Math.Max(0, config.CacheDurationMinutes) * 60;
        var pluginVideoIds = _videoLibraryService.GetIndexedPluginVideoIds(config);
        return new PrerollDecisionDto("overlay", introItem.Id, ttlSeconds, pluginVideoIds);
    }

    public sealed record PrerollDecisionDto(
        string Strategy,
        Guid? IntroItemId,
        int CacheTtlSeconds = 0,
        IReadOnlyList<Guid>? PluginVideoIds = null)
    {
        public static PrerollDecisionDto None { get; } = new("none", null, 0, Array.Empty<Guid>());
    }
}
