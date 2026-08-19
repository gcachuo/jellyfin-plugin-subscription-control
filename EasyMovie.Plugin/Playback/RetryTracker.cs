using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using EasyMovie.Plugin.Configuration;
using Microsoft.Extensions.Logging;

namespace EasyMovie.Plugin.Playback;

/// <summary>
/// Thread-safe tracker that records short playback stops and determines when a
/// (userId, deviceId) pair should be forced to transcode because DirectPlay is
/// unstable for that client.
/// </summary>
public sealed class RetryTracker
{
    private readonly ConcurrentDictionary<(Guid UserId, string DeviceId), List<DateTime>> _shortStops = new();
    private readonly ConcurrentDictionary<(Guid UserId, string DeviceId), DateTime> _unstableUntil = new();
    private readonly ILogger<RetryTracker> _logger;
    private readonly Func<PluginConfiguration?> _configProvider;

    public RetryTracker(ILogger<RetryTracker> logger, Func<PluginConfiguration?> configProvider)
    {
        _logger = logger;
        _configProvider = configProvider;
    }

    /// <summary>
    /// Records a short stop for the given session. If the configured threshold
    /// of short stops within the configured window is reached, the session is
    /// marked unstable for the cooldown period.
    /// </summary>
    public void RecordShortStop(Guid userId, string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return;
        }

        var config = _configProvider();
        var maxShortStops = config?.RetryMaxShortStops ?? 3;
        var windowSeconds = config?.RetryWindowSeconds ?? 300;
        var cooldownMinutes = config?.RetryCooldownMinutes ?? 30;
        var window = TimeSpan.FromSeconds(windowSeconds);
        var cooldown = TimeSpan.FromMinutes(cooldownMinutes);
        var now = DateTime.UtcNow;
        var key = (userId, deviceId);

        var stops = _shortStops.GetOrAdd(key, _ => new List<DateTime>());
        lock (stops)
        {
            stops.RemoveAll(ts => now - ts > window);
            stops.Add(now);
            var count = stops.Count;

            if (count >= maxShortStops)
            {
                _unstableUntil[key] = now + cooldown;
                _logger.LogWarning(
                    "Session marked unstable: user={UserId} device={DeviceId} shortStops={Count} within {Window}s. Transcode forced for {Cooldown}min",
                    userId, deviceId, count, windowSeconds, cooldownMinutes);
            }
            else
            {
                _logger.LogDebug(
                    "Short stop recorded: user={UserId} device={DeviceId} count={Count}/{Max}",
                    userId, deviceId, count, maxShortStops);
            }
        }
    }

    /// <summary>
    /// Returns true when the session is currently marked as unstable and
    /// playback should be forced to transcode.
    /// </summary>
    public bool IsUnstable(Guid userId, string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return false;
        }

        var key = (userId, deviceId);
        if (_unstableUntil.TryGetValue(key, out var until))
        {
            if (DateTime.UtcNow < until)
            {
                return true;
            }

            _unstableUntil.TryRemove(key, out _);
        }

        return false;
    }

    /// <summary>
    /// Clears the unstable flag for the given session. Called when a playback
    /// session lasts long enough to consider DirectPlay stable again.
    /// </summary>
    public void ClearUnstable(Guid userId, string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return;
        }

        var key = (userId, deviceId);
        if (_unstableUntil.TryRemove(key, out _))
        {
            _logger.LogInformation(
                "Session stability restored: user={UserId} device={DeviceId}",
                userId, deviceId);
        }

        if (_shortStops.TryRemove(key, out _))
        {
            // also clear the short-stop history so a fresh start doesn't
            // immediately re-trigger.
        }
    }

    /// <summary>
    /// Returns the number of short stops currently recorded for the session
    /// within the active window. Intended for tests and observability.
    /// </summary>
    public int GetShortStopsCount(Guid userId, string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return 0;
        }

        var key = (userId, deviceId);
        if (!_shortStops.TryGetValue(key, out var stops))
        {
            return 0;
        }

        var config = _configProvider();
        var windowSeconds = config?.RetryWindowSeconds ?? 300;
        var now = DateTime.UtcNow;
        lock (stops)
        {
            return stops.Count(ts => now - ts <= TimeSpan.FromSeconds(windowSeconds));
        }
    }

    /// <summary>
    /// Returns the UTC timestamp until which the session is marked unstable,
    /// or null when the session is stable. Intended for tests.
    /// </summary>
    public DateTime? GetUnstableUntil(Guid userId, string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return null;
        }

        var key = (userId, deviceId);
        return _unstableUntil.TryGetValue(key, out var until) ? until : null;
    }
}
