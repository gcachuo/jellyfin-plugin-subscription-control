using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace EasyMovie.Plugin.Playback;

public sealed class PrerollMainItemWarmupService : IPrerollMainItemWarmupService
{
    private const int CooldownSeconds = 60;
    private const int WarmupTimeoutSeconds = 15;

    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly ILogger<PrerollMainItemWarmupService> _logger;
    private readonly ConcurrentDictionary<(Guid UserId, Guid ItemId), DateTime> _recentWarmups = new();

    public PrerollMainItemWarmupService(
        IMediaSourceManager mediaSourceManager,
        ILogger<PrerollMainItemWarmupService> logger)
    {
        _mediaSourceManager = mediaSourceManager;
        _logger = logger;
    }

    public bool TriggerWarmUp(BaseItem item, User user)
    {
        var key = (user.Id, item.Id);
        var now = DateTime.UtcNow;

        if (_recentWarmups.TryGetValue(key, out var lastRun) && (now - lastRun).TotalSeconds < CooldownSeconds)
        {
            return false;
        }

        _recentWarmups[key] = now;

        if (_recentWarmups.Count > 200)
        {
            foreach (var entry in _recentWarmups)
            {
                if ((now - entry.Value).TotalSeconds >= CooldownSeconds)
                {
                    _recentWarmups.TryRemove(entry.Key, out _);
                }
            }
        }

        _ = WarmUpAsync(item, user);
        return true;
    }

    internal async Task WarmUpAsync(BaseItem item, User user)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(WarmupTimeoutSeconds));
        try
        {
            await _mediaSourceManager
                .GetPlaybackMediaSources(item, user, allowMediaProbe: true, enablePathSubstitution: false, cts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Main item warmup timed out for {ItemId} (user {UserId})", item.Id, user.Id);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Main item warmup failed for {ItemId} (user {UserId})", item.Id, user.Id);
        }
    }
}
