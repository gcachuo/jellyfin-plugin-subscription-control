using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using EasyMovie.Plugin.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EasyMovie.Plugin.Playback;

/// <summary>
/// Hosted service that subscribes to <see cref="ISessionManager.PlaybackStart"/>
/// and <see cref="ISessionManager.PlaybackStopped"/> to detect short-stop
/// retry patterns and feed them into <see cref="RetryTracker"/>.
/// </summary>
public sealed class RetryDetectionService : IHostedService, IDisposable
{
    private readonly ISessionManager _sessionManager;
    private readonly RetryTracker _tracker;
    private readonly ILogger<RetryDetectionService> _logger;
    private readonly Func<PluginConfiguration?> _configProvider;
    private readonly IPrerollVideoLibraryService? _videoLibraryService;

    // Tracks the start time of the most recent playback per (userId, deviceId)
    // so we can compute the actual duration when PlaybackStopped fires.
    private readonly ConcurrentDictionary<(Guid UserId, string DeviceId), DateTime> _playbackStarts = new();

    // Threshold above which a playback session is considered "successful" and
    // clears the unstable flag.
    private const int SuccessThresholdSeconds = 30;

    public RetryDetectionService(
        ISessionManager sessionManager,
        RetryTracker tracker,
        ILogger<RetryDetectionService> logger,
        Func<PluginConfiguration?> configProvider,
        IPrerollVideoLibraryService? videoLibraryService = null)
    {
        _sessionManager = sessionManager;
        _tracker = tracker;
        _logger = logger;
        _configProvider = configProvider;
        _videoLibraryService = videoLibraryService;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStart += OnPlaybackStart;
        _sessionManager.PlaybackStopped += OnPlaybackStopped;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStart -= OnPlaybackStart;
        _sessionManager.PlaybackStopped -= OnPlaybackStopped;
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _sessionManager.PlaybackStart -= OnPlaybackStart;
        _sessionManager.PlaybackStopped -= OnPlaybackStopped;
    }

    private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e)
    {
        if (e.Item is null || e.Users.Count == 0)
        {
            return;
        }

        var user = e.Users[0];
        var deviceId = e.DeviceId ?? string.Empty;
        if (string.IsNullOrEmpty(deviceId))
        {
            return;
        }

        _playbackStarts[(user.Id, deviceId)] = DateTime.UtcNow;
    }

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        if (e.Item is null || e.Users.Count == 0)
        {
            return;
        }

        var user = e.Users[0];
        var deviceId = e.DeviceId ?? string.Empty;
        if (string.IsNullOrEmpty(deviceId))
        {
            return;
        }

        var key = (user.Id, deviceId);
        _playbackStarts.TryRemove(key, out var startedAt);

        var positionTicks = e.PlaybackPositionTicks ?? 0;
        var positionSeconds = positionTicks / TimeSpan.TicksPerSecond;

        var config = _configProvider();
        if (config is not null && _videoLibraryService is not null && _videoLibraryService.IsPluginVideo(e.Item.Path, config))
        {
            return;
        }
        var shortStopThreshold = config?.RetryShortStopThresholdSeconds ?? 10;

        if (positionSeconds < shortStopThreshold)
        {
            _logger.LogInformation(
                "Short stop detected: user={UserId} device={DeviceId} item={ItemName} position={PositionMs}ms",
                user.Id, deviceId, e.Item.Name, positionTicks / TimeSpan.TicksPerMillisecond);
            _tracker.RecordShortStop(user.Id, deviceId);
        }
        else if (positionSeconds >= SuccessThresholdSeconds)
        {
            // A successful session — clear any prior instability.
            _tracker.ClearUnstable(user.Id, deviceId);
        }
    }
}
