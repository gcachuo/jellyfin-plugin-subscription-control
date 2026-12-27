using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using EasyMovie.Plugin.Api;
using EasyMovie.Plugin.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EasyMovie.Plugin.Playback;

public sealed class PlaybackInterceptor : IHostedService, IDisposable
{
    private static readonly TimeSpan ProgressCheckCooldown = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ProgressEnforcementCooldown = TimeSpan.FromSeconds(10);

    private readonly ISessionManager _sessionManager;
    private readonly IPrerollVideoLibraryService _videoLibraryService;
    private readonly SubscriptionClient _subscriptionClient;
    private readonly ILogger<PlaybackInterceptor> _logger;
    private readonly Func<PluginConfiguration?> _configProvider;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastProgressCheckBySession = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastEnforcementBySession = new();

    public PlaybackInterceptor(
        ISessionManager sessionManager,
        IPrerollVideoLibraryService videoLibraryService,
        SubscriptionClient subscriptionClient,
        ILogger<PlaybackInterceptor> logger,
        Func<PluginConfiguration?>? configProvider = null)
    {
        _sessionManager = sessionManager;
        _videoLibraryService = videoLibraryService;
        _subscriptionClient = subscriptionClient;
        _logger = logger;
        _configProvider = configProvider ?? (() => Plugin.Instance?.Configuration);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStart += OnPlaybackStart;
        _sessionManager.PlaybackProgress += OnPlaybackProgress;
        _sessionManager.PlaybackStopped += OnPlaybackStopped;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStart -= OnPlaybackStart;
        _sessionManager.PlaybackProgress -= OnPlaybackProgress;
        _sessionManager.PlaybackStopped -= OnPlaybackStopped;
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _sessionManager.PlaybackStart -= OnPlaybackStart;
        _sessionManager.PlaybackProgress -= OnPlaybackProgress;
        _sessionManager.PlaybackStopped -= OnPlaybackStopped;
    }

    private async void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e)
    {
        try
        {
            await EnforceExpiredUserAsync(e, sendExpiredVideo: true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error in OnPlaybackStart for client {ClientName}", e.ClientName);
        }
    }

    private async void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs e)
    {
        try
        {
            await EnforceExpiredUserAsync(e, sendExpiredVideo: false).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error in OnPlaybackProgress for client {ClientName}", e.ClientName);
        }
    }

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        if (TryGetSessionId(e, out var sessionId))
        {
            _lastProgressCheckBySession.TryRemove(sessionId, out _);
            _lastEnforcementBySession.TryRemove(sessionId, out _);
        }
    }

    private async Task EnforceExpiredUserAsync(PlaybackProgressEventArgs e, bool sendExpiredVideo)
    {
        if (e.Item is null || e.Users.Count == 0)
        {
            return;
        }

        var config = _configProvider();
        if (config is null)
        {
            return;
        }

        if (_videoLibraryService.IsPluginVideo(e.Item.Path, config))
        {
            return;
        }

        if (!TryGetSessionId(e, out var sessionId))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (!sendExpiredVideo)
        {
            if (_lastProgressCheckBySession.TryGetValue(sessionId, out var lastChecked)
                && now - lastChecked < ProgressCheckCooldown)
            {
                return;
            }

            _lastProgressCheckBySession[sessionId] = now;

            if (_lastEnforcementBySession.TryGetValue(sessionId, out var lastEnforced)
                && now - lastEnforced < ProgressEnforcementCooldown)
            {
                return;
            }
        }

        var user = e.Users[0];
        var status = await _subscriptionClient.GetStatusAsync(user, config, CancellationToken.None).ConfigureAwait(false);
        if (!status.IsExpired)
        {
            return;
        }

        _lastEnforcementBySession[sessionId] = now;
        _logger.LogWarning(
            "Enforcing expired subscription stop for user {User} on client {ClientName} (session {SessionId}, sendExpiredVideo={SendExpiredVideo})",
            user.Username,
            e.ClientName,
            sessionId,
            sendExpiredVideo);

        if (!sendExpiredVideo)
        {
            await StopPlaybackAsync(sessionId).ConfigureAwait(false);
            return;
        }

        var expiredPath = config.Videos.Expired;
        if (string.IsNullOrWhiteSpace(expiredPath) || !File.Exists(expiredPath))
        {
            _logger.LogWarning("Expired video path not configured or missing. Stopping playback only.");
            await StopPlaybackAsync(sessionId).ConfigureAwait(false);
            return;
        }

        var expiredItem = _videoLibraryService.GetOrCreateLibraryItem(expiredPath);
        if (expiredItem is null)
        {
            _logger.LogWarning("Expired video is not indexed in Jellyfin library: {Path}", expiredPath);
            await StopPlaybackAsync(sessionId).ConfigureAwait(false);
            return;
        }

        try
        {
            await StopPlaybackAsync(sessionId).ConfigureAwait(false);

            var playRequest = new PlayRequest
            {
                ItemIds = new[] { expiredItem.Id },
                PlayCommand = PlayCommand.PlayNow,
                StartPositionTicks = 0,
                ControllingUserId = user.Id
            };

            await _sessionManager.SendPlayCommand(sessionId, sessionId, playRequest, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to replace playback with expired video for session {SessionId}", sessionId);
        }
    }

    private async Task StopPlaybackAsync(string sessionId)
    {
        try
        {
            var request = new PlaystateRequest
            {
                Command = PlaystateCommand.Stop
            };
            await _sessionManager.SendPlaystateCommand(sessionId, sessionId, request, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to stop playback for expired user in session {SessionId}", sessionId);
        }
    }

    private bool TryGetSessionId(PlaybackProgressEventArgs e, out string sessionId)
    {
        if (!string.IsNullOrWhiteSpace(e.Session?.Id))
        {
            sessionId = e.Session.Id;
            return true;
        }

        var deviceId = e.DeviceId ?? string.Empty;
        var clientName = e.ClientName ?? string.Empty;
        var session = _sessionManager.GetSession(deviceId, clientName, string.Empty);
        if (!string.IsNullOrWhiteSpace(session?.Id))
        {
            sessionId = session.Id;
            return true;
        }

        _logger.LogWarning(
            "Unable to resolve session ID for client {ClientName} and device {DeviceId}",
            clientName,
            deviceId);
        sessionId = string.Empty;
        return false;
    }
}
