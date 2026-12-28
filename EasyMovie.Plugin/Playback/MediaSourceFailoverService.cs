using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyMovie.Plugin.Configuration;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Common;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EasyMovie.Plugin.Playback;

/// <summary>
/// Hosted service that detects playback failures (FFmpeg exit errors on
/// transcodes, or short stops on DirectPlay/DirectStream) and automatically
/// retries playback with the next available MediaSource for the same item.
/// </summary>
public sealed class MediaSourceFailoverService : IHostedService, IDisposable
{
    private readonly ISessionManager _sessionManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly ITranscodeManager _transcodeManager;
    private readonly ILogger<MediaSourceFailoverService> _logger;
    private readonly Func<PluginConfiguration?> _configProvider;
    private readonly IPrerollVideoLibraryService? _videoLibraryService;

    // MediaSources known to have failed for a given (itemId, mediaSourceId).
    // Used to skip them when selecting the next source. Entries expire after
    // the configured cooldown so that transient failures can be retried later.
    private readonly ConcurrentDictionary<(Guid ItemId, string MediaSourceId), DateTime> _failedSources = new();

    // Number of failover attempts already performed for a given
    // (userId, deviceId, itemId) within the current session. Reset when a
    // playback session lasts long enough to be considered successful.
    private readonly ConcurrentDictionary<(Guid UserId, string DeviceId, Guid ItemId), int> _failoverAttempts = new();

    // Tracks the start time of the most recent playback per
    // (userId, deviceId, itemId) so we can compute the actual duration when
    // PlaybackStopped fires.
    private readonly ConcurrentDictionary<(Guid UserId, string DeviceId, Guid ItemId), DateTime> _playbackStarts = new();

    // Caches the most recent FFmpeg failure detected via PlaybackProgress for
    // a given session. When PlaybackStopped fires, we check this cache to
    // confirm the stop was caused by an FFmpeg error (vs a user-initiated
    // stop). Entries are short-lived: consumed on PlaybackStopped or cleared
    // on successful progress.
    private readonly ConcurrentDictionary<(Guid UserId, string DeviceId, Guid ItemId), (int ExitCode, DateTime At)> _ffmpegFailures = new();

    // Sessions that have already triggered a proactive failover from
    // PlaybackProgress, to avoid duplicate failovers before PlaybackStopped
    // clears the state.
    private readonly ConcurrentDictionary<(Guid UserId, string DeviceId, Guid ItemId), bool> _proactiveFailoverTriggered = new();

    private const int SuccessThresholdSeconds = 30;

    // FFmpeg exit codes that represent normal termination (user stop or
    // graceful shutdown) and should NOT trigger a failover.
    private const int FfmpegSuccessExitCode = 0;
    private const int FfmpegSigkillExitCode = 137; // 128 + SIGKILL(9) — Jellyfin kills FFmpeg on user stop
    private const int FfmpegSigtermExitCode = 143; // 128 + SIGTERM(15) — graceful termination

    public MediaSourceFailoverService(
        ISessionManager sessionManager,
        IMediaSourceManager mediaSourceManager,
        ILibraryManager libraryManager,
        IUserManager userManager,
        ITranscodeManager transcodeManager,
        ILogger<MediaSourceFailoverService> logger,
        Func<PluginConfiguration?> configProvider,
        IPrerollVideoLibraryService? videoLibraryService = null)
    {
        _sessionManager = sessionManager;
        _mediaSourceManager = mediaSourceManager;
        _libraryManager = libraryManager;
        _userManager = userManager;
        _transcodeManager = transcodeManager;
        _logger = logger;
        _configProvider = configProvider;
        _videoLibraryService = videoLibraryService;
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

        var key = (user.Id, deviceId, e.Item.Id);
        _playbackStarts[key] = DateTime.UtcNow;
        _proactiveFailoverTriggered.TryRemove(key, out _);
    }

    private async void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs e)
    {
        try
        {
            await HandlePlaybackProgressAsync(e).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error in MediaSourceFailoverService.OnPlaybackProgress");
        }
    }

    private async Task HandlePlaybackProgressAsync(PlaybackProgressEventArgs e)
    {
        if (e.Item is null || e.Users.Count == 0)
        {
            return;
        }

        var config = _configProvider();
        if (config is null || !config.CdnFailoverEnabled || !config.CdnFailoverDetectFfmpegErrors)
        {
            return;
        }

        if (_videoLibraryService is not null && _videoLibraryService.IsPluginVideo(e.Item.Path, config))
        {
            return;
        }

        var user = e.Users[0];
        var deviceId = e.DeviceId ?? string.Empty;
        if (string.IsNullOrEmpty(deviceId))
        {
            return;
        }

        var playSessionId = e.PlaySessionId ?? string.Empty;
        if (string.IsNullOrEmpty(playSessionId))
        {
            return;
        }

        var sessionKey = (user.Id, deviceId, e.Item.Id);

        // Already triggered a proactive failover for this session — wait for
        // PlaybackStopped to clear state before considering another.
        if (_proactiveFailoverTriggered.ContainsKey(sessionKey))
        {
            return;
        }

        TranscodingJob? job;
        try
        {
            job = _transcodeManager.GetTranscodingJob(playSessionId);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to query transcoding job for playSession={PlaySessionId}", playSessionId);
            return;
        }

        if (job is null || !job.HasExited || !IsFfmpegFailureExitCode(job.ExitCode))
        {
            return;
        }

        var exitCode = job.ExitCode;
        _ffmpegFailures[sessionKey] = (exitCode, DateTime.UtcNow);
        _logger.LogInformation(
            "FFmpeg failure detected on progress: user={UserId} device={DeviceId} item={ItemName} mediaSource={MediaSourceId} exitCode={ExitCode}",
            user.Id, deviceId, e.Item.Name, e.MediaSourceId, exitCode);

        // Trigger failover proactively — don't wait for PlaybackStopped,
        // because the transcoding job may be cleaned up by then.
        _proactiveFailoverTriggered[sessionKey] = true;
        await TriggerFailoverAsync(e.Item, user, deviceId, e.MediaSourceId ?? string.Empty).ConfigureAwait(false);
    }

    private async void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        try
        {
            await HandlePlaybackStoppedAsync(e).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error in MediaSourceFailoverService.OnPlaybackStopped");
        }
    }

    private async Task HandlePlaybackStoppedAsync(PlaybackStopEventArgs e)
    {
        if (e.Item is null || e.Users.Count == 0)
        {
            return;
        }

        var config = _configProvider();
        if (config is null || !config.CdnFailoverEnabled)
        {
            return;
        }

        if (_videoLibraryService is not null && _videoLibraryService.IsPluginVideo(e.Item.Path, config))
        {
            return;
        }

        var user = e.Users[0];
        var deviceId = e.DeviceId ?? string.Empty;
        if (string.IsNullOrEmpty(deviceId))
        {
            return;
        }

        var sessionKey = (user.Id, deviceId, e.Item.Id);
        _playbackStarts.TryRemove(sessionKey, out _);

        // If a proactive failover was already triggered from PlaybackProgress,
        // don't trigger another one from PlaybackStopped. The proactive
        // failover already sent the PlayCommand; this stop event is just the
        // client acknowledging the failed playback.
        if (_proactiveFailoverTriggered.TryRemove(sessionKey, out _))
        {
            _ffmpegFailures.TryRemove(sessionKey, out _);
            return;
        }

        var positionTicks = e.PlaybackPositionTicks ?? 0;
        var positionSeconds = positionTicks / TimeSpan.TicksPerSecond;

        // Successful playback — clear failover state for this session.
        if (positionSeconds >= SuccessThresholdSeconds)
        {
            ClearSessionState(sessionKey);
            return;
        }

        // Check for a cached FFmpeg failure detected during PlaybackProgress.
        // This confirms the stop was caused by an FFmpeg error (e.g. CDN
        // timeout) rather than a user-initiated stop.
        var hasFfmpegFailure = _ffmpegFailures.TryRemove(sessionKey, out var ffmpegFailure);

        // If FFmpeg detection is disabled or no failure was cached, fall back
        // to short-stop detection (covers DirectPlay/DirectStream failures
        // where no transcoding job exists).
        if (!hasFfmpegFailure)
        {
            var threshold = config.CdnFailoverShortStopThresholdSeconds;
            if (positionSeconds >= threshold)
            {
                return;
            }
        }

        // Record the failed MediaSource.
        var failedMediaSourceId = e.MediaSourceId ?? string.Empty;
        if (!string.IsNullOrEmpty(failedMediaSourceId))
        {
            var cooldown = TimeSpan.FromMinutes(config.CdnFailoverCooldownMinutes);
            _failedSources[(e.Item.Id, failedMediaSourceId)] = DateTime.UtcNow + cooldown;
            if (hasFfmpegFailure)
            {
                _logger.LogInformation(
                    "FFmpeg failure stop recorded: user={UserId} device={DeviceId} item={ItemName} mediaSource={MediaSourceId} exitCode={ExitCode} position={PositionMs}ms",
                    user.Id, deviceId, e.Item.Name, failedMediaSourceId, ffmpegFailure.ExitCode, positionTicks / TimeSpan.TicksPerMillisecond);
            }
            else
            {
                _logger.LogInformation(
                    "Short stop recorded for failover: user={UserId} device={DeviceId} item={ItemName} mediaSource={MediaSourceId} position={PositionMs}ms",
                    user.Id, deviceId, e.Item.Name, failedMediaSourceId, positionTicks / TimeSpan.TicksPerMillisecond);
            }
        }

        // Check failover attempt budget.
        var maxAttempts = config.CdnFailoverMaxAttempts;
        var attempts = _failoverAttempts.AddOrUpdate(sessionKey, 1, (_, c) => c + 1);
        if (attempts > maxAttempts)
        {
            _logger.LogWarning(
                "Failover budget exhausted for item {ItemName}: attempts={Attempts} max={Max}. Stopping failover.",
                e.Item.Name, attempts, maxAttempts);
            await StopPlaybackOnBudgetExhaustedAsync(deviceId, e.Item.Name).ConfigureAwait(false);
            return;
        }

        await TryFailoverAsync(e, user, deviceId, failedMediaSourceId).ConfigureAwait(false);
    }

    /// <summary>
    /// Internal entry point for unit tests to invoke the PlaybackStopped
    /// handler directly without requiring a real ISessionManager event.
    /// </summary>
    internal Task HandlePlaybackStoppedForTestAsync(PlaybackStopEventArgs e) => HandlePlaybackStoppedAsync(e);

    /// <summary>
    /// Internal entry point for unit tests to invoke the PlaybackProgress
    /// handler directly.
    /// </summary>
    internal Task HandlePlaybackProgressForTestAsync(PlaybackProgressEventArgs e) => HandlePlaybackProgressAsync(e);

    /// <summary>
    /// Called by <see cref="FailoverMiddleware"/> when an HLS segment
    /// request fails. This handles the case where FFmpeg fails before the
    /// client ever starts playback (so <c>PlaybackStart</c> never fires).
    /// </summary>
    /// <param name="ffmpegException">
    /// The captured <see cref="FfmpegException"/>, or <c>null</c> when the
    /// failure was detected via HTTP 500 (Jellyfin's
    /// <c>ExceptionMiddleware</c> swallows the exception and sets
    /// <c>StatusCode=500</c>).
    /// </param>
    internal async Task TriggerFailoverFromHlsErrorAsync(Guid itemId, string mediaSourceId, string deviceId, string playSessionId, FfmpegException? ffmpegException)
    {
        var config = _configProvider();
        if (config is null || !config.CdnFailoverEnabled)
        {
            return;
        }

        // When we have the exception, parse the exit code and validate it.
        // When we only have a 500 status code, skip this check — we already
        // know the transcode failed.
        int? exitCode = null;
        if (ffmpegException is not null)
        {
            exitCode = ParseExitCode(ffmpegException.Message);
            if (exitCode is null || !IsFfmpegFailureExitCode(exitCode.Value))
            {
                return;
            }
        }

        var item = _libraryManager.GetItemById(itemId);
        if (item is null)
        {
            _logger.LogDebug("HLS failover: item {ItemId} not found", itemId);
            return;
        }

        // Find the active session by deviceId to get the user.
        var session = FindActiveSessionByDeviceId(deviceId);
        if (session is null)
        {
            _logger.LogWarning("HLS failover: no active session for device={DeviceId}", deviceId);
            return;
        }

        var userId = session.UserId;
        if (userId == Guid.Empty)
        {
            _logger.LogWarning("HLS failover: session has no user for device={DeviceId}", deviceId);
            return;
        }

        var user = _userManager.GetUserById(userId);
        if (user is null)
        {
            _logger.LogWarning("HLS failover: user {UserId} not found", userId);
            return;
        }

        var sessionKey = (userId, deviceId, itemId);
        if (_proactiveFailoverTriggered.ContainsKey(sessionKey))
        {
            _logger.LogDebug("HLS failover: already triggered for item={ItemName} device={DeviceId}", item.Name, deviceId);
            return;
        }

        if (exitCode is not null)
        {
            _logger.LogInformation(
                "FFmpeg failure detected by HLS middleware: item={ItemName} mediaSource={MediaSourceId} exitCode={ExitCode}",
                item.Name, mediaSourceId, exitCode);
        }
        else
        {
            _logger.LogInformation(
                "HLS segment request failed (HTTP 500): item={ItemName} mediaSource={MediaSourceId}",
                item.Name, mediaSourceId);
        }

        _proactiveFailoverTriggered[sessionKey] = true;
        await TriggerFailoverAsync(item, user, deviceId, mediaSourceId).ConfigureAwait(false);
    }

    private static int? ParseExitCode(string message)
    {
        // FfmpegException message format: "FFmpeg exited with code 146"
        const string prefix = "FFmpeg exited with code ";
        if (message.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var codePart = message.Substring(prefix.Length).Trim();
            if (int.TryParse(codePart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code))
            {
                return code;
            }
        }

        return null;
    }

    private async Task TriggerFailoverAsync(BaseItem item, User user, string deviceId, string failedMediaSourceId)
    {
        var config = _configProvider();
        if (config is null)
        {
            return;
        }

        var sessionKey = (user.Id, deviceId, item.Id);
        var maxAttempts = config.CdnFailoverMaxAttempts;
        var attempts = _failoverAttempts.AddOrUpdate(sessionKey, 1, (_, c) => c + 1);
        if (attempts > maxAttempts)
        {
            _logger.LogWarning(
                "Failover budget exhausted for item {ItemName}: attempts={Attempts} max={Max}. Stopping failover.",
                item.Name, attempts, maxAttempts);
            await StopPlaybackOnBudgetExhaustedAsync(deviceId, item.Name).ConfigureAwait(false);
            return;
        }

        if (!string.IsNullOrEmpty(failedMediaSourceId))
        {
            var cooldown = TimeSpan.FromMinutes(config.CdnFailoverCooldownMinutes);
            _failedSources[(item.Id, failedMediaSourceId)] = DateTime.UtcNow + cooldown;
        }

        await TryFailoverAsync(item, user, deviceId, failedMediaSourceId).ConfigureAwait(false);
    }

    private async Task TryFailoverAsync(PlaybackStopEventArgs e, User user, string deviceId, string failedMediaSourceId)
        => await TryFailoverAsync(e.Item, user, deviceId, failedMediaSourceId).ConfigureAwait(false);

    private async Task TryFailoverAsync(BaseItem item, User user, string deviceId, string failedMediaSourceId)
    {
        IReadOnlyList<MediaSourceInfo> mediaSources;
        try
        {
            mediaSources = await _mediaSourceManager
                .GetPlaybackMediaSources(item, user, allowMediaProbe: false, enablePathSubstitution: false, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve MediaSources for failover on item {ItemName}", item.Name);
            return;
        }

        if (mediaSources.Count <= 1)
        {
            _logger.LogDebug(
                "No alternative MediaSources available for item {ItemName} (count={Count})",
                item.Name, mediaSources.Count);
            return;
        }

        var now = DateTime.UtcNow;
        var next = mediaSources.FirstOrDefault(ms =>
            !string.Equals(ms.Id, failedMediaSourceId, StringComparison.OrdinalIgnoreCase)
            && !IsFailedSource(item.Id, ms.Id, now));

        if (next is null)
        {
            _logger.LogWarning(
                "All MediaSources for item {ItemName} have failed. No failover target available.",
                item.Name);
            return;
        }

        _logger.LogInformation(
            "Failover: switching from {FailedSourceId} to {NewSourceId} for item {ItemName} (attempt {Attempt})",
            failedMediaSourceId, next.Id, item.Name, _failoverAttempts.GetValueOrDefault((user.Id, deviceId, item.Id)));

        try
        {
            var session = FindActiveSessionByDeviceId(deviceId);
            if (session is null)
            {
                _logger.LogWarning("Could not find active session for failover (device={DeviceId})", deviceId);
                return;
            }

            var playRequest = new PlayRequest
            {
                ItemIds = new[] { item.Id },
                PlayCommand = PlayCommand.PlayNow,
                StartPositionTicks = 0,
                ControllingUserId = user.Id,
                MediaSourceId = next.Id
            };

            await _sessionManager
                .SendPlayCommand(session.Id, session.Id, playRequest, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send failover PlayCommand for item {ItemName}", item.Name);
        }
    }

    private async Task StopPlaybackOnBudgetExhaustedAsync(string deviceId, string itemName)
    {
        try
        {
            var session = FindActiveSessionByDeviceId(deviceId);
            if (session is null)
            {
                _logger.LogWarning("Could not find active session to stop playback (device={DeviceId}, item={ItemName})", deviceId, itemName);
                return;
            }

            try
            {
                await _sessionManager
                    .SendMessageCommand(
                        session.Id,
                        session.Id,
                        new MessageCommand
                        {
                            Header = "EasyMovie",
                            Text = "Este video no está disponible en este momento. Intenta de nuevo en unos minutos.",
                            TimeoutMs = 8000
                        },
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception msgEx)
            {
                _logger.LogWarning(msgEx, "Failed to send failover exhausted message for item {ItemName}", itemName);
            }

            var request = new PlaystateRequest
            {
                Command = PlaystateCommand.Stop
            };
            await _sessionManager
                .SendPlaystateCommand(session.Id, session.Id, request, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send Stop command after failover budget exhausted for item {ItemName}", itemName);
        }
    }

    private SessionInfo? FindActiveSessionByDeviceId(string deviceId)
    {
        return _sessionManager.Sessions.FirstOrDefault(s =>
                   string.Equals(s.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
               ?? _sessionManager.GetSession(deviceId, string.Empty, string.Empty);
    }

    private static bool IsFfmpegFailureExitCode(int exitCode)
    {
        return exitCode != FfmpegSuccessExitCode
            && exitCode != FfmpegSigkillExitCode
            && exitCode != FfmpegSigtermExitCode;
    }

    private bool IsFailedSource(Guid itemId, string mediaSourceId, DateTime now)
    {
        if (string.IsNullOrEmpty(mediaSourceId))
        {
            return false;
        }

        if (_failedSources.TryGetValue((itemId, mediaSourceId), out var expiresAt))
        {
            if (now < expiresAt)
            {
                return true;
            }

            _failedSources.TryRemove((itemId, mediaSourceId), out _);
        }

        return false;
    }

    private void ClearSessionState((Guid UserId, string DeviceId, Guid ItemId) key)
    {
        _failoverAttempts.TryRemove(key, out _);
        _ffmpegFailures.TryRemove(key, out _);
        _proactiveFailoverTriggered.TryRemove(key, out _);
    }

    /// <summary>
    /// Returns the number of failover attempts currently recorded for the
    /// given session. Intended for tests and observability.
    /// </summary>
    public int GetFailoverAttempts(Guid userId, string deviceId, Guid itemId)
    {
        return _failoverAttempts.TryGetValue((userId, deviceId, itemId), out var count) ? count : 0;
    }

    /// <summary>
    /// Returns true when the given MediaSource is currently marked as failed
    /// for the given item. Intended for tests.
    /// </summary>
    public bool IsSourceMarkedFailed(Guid itemId, string mediaSourceId)
    {
        return IsFailedSource(itemId, mediaSourceId, DateTime.UtcNow);
    }

    /// <summary>
    /// Returns true when a proactive failover has been triggered for the
    /// given session via PlaybackProgress. Intended for tests.
    /// </summary>
    public bool IsProactiveFailoverTriggered(Guid userId, string deviceId, Guid itemId)
    {
        return _proactiveFailoverTriggered.ContainsKey((userId, deviceId, itemId));
    }
}
