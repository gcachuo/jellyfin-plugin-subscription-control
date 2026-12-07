using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using EasyMovie.Plugin.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EasyMovie.Plugin.Playback;

public sealed class PrerollVideoLibraryService : IPrerollVideoLibraryService, IHostedService
{
    private readonly ILibraryManager _libraryManager;
    private readonly IPrerollConfigurationProvider _configurationProvider;
    private readonly ILogger<PrerollVideoLibraryService> _logger;
    private readonly ConcurrentDictionary<string, Guid> _itemIdCache = new(StringComparer.OrdinalIgnoreCase);

    public PrerollVideoLibraryService(
        ILibraryManager libraryManager,
        IPrerollConfigurationProvider configurationProvider,
        ILogger<PrerollVideoLibraryService> logger)
    {
        _libraryManager = libraryManager;
        _configurationProvider = configurationProvider;
        _logger = logger;
    }

    public bool IsPluginVideo(string? path, PluginConfiguration config)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return string.Equals(path, config.Videos.Active, StringComparison.OrdinalIgnoreCase)
            || string.Equals(path, config.Videos.Expiring, StringComparison.OrdinalIgnoreCase)
            || string.Equals(path, config.Videos.Expired, StringComparison.OrdinalIgnoreCase)
            || string.Equals(path, config.Videos.Courtesy, StringComparison.OrdinalIgnoreCase)
            || string.Equals(path, config.Videos.Trial, StringComparison.OrdinalIgnoreCase);
    }

    public BaseItem? GetOrCreateLibraryItem(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (_itemIdCache.TryGetValue(path, out var cachedId))
        {
            var cachedItem = _libraryManager.GetItemById(cachedId);
            if (cachedItem is not null)
            {
                return cachedItem;
            }

            _itemIdCache.TryRemove(path, out _);
        }

        var existing = _libraryManager.FindByPath(path, isFolder: false);
        if (existing is not null)
        {
            _itemIdCache[path] = existing.Id;
            return existing;
        }

        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var video = new Video
            {
                Id = Guid.NewGuid(),
                Path = path,
                Name = Path.GetFileNameWithoutExtension(path),
                ProviderIds = new Dictionary<string, string>
                {
                    { "easymovie.preroll", path }
                }
            };

            _libraryManager.CreateItem(video, null);
            _itemIdCache[path] = video.Id;
            _logger.LogInformation("Indexed preroll video in Jellyfin library: {Path}", path);
            return video;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to index preroll video in Jellyfin library: {Path}", path);
            return null;
        }
    }

    public IReadOnlyList<Guid> GetIndexedPluginVideoIds(PluginConfiguration config)
    {
        var ids = new List<Guid>();
        var seen = new HashSet<Guid>();

        foreach (var path in GetConfiguredPaths(config))
        {
            var item = GetOrCreateLibraryItem(path);
            if (item is not null && seen.Add(item.Id))
            {
                ids.Add(item.Id);
            }
        }

        return ids;
    }

    public void WarmUp(PluginConfiguration config)
    {
        foreach (var path in GetConfiguredPaths(config))
        {
            GetOrCreateLibraryItem(path);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var config = _configurationProvider.GetConfiguration();
            if (config is not null)
            {
                WarmUp(config);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to warm up preroll video library items on startup");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static IReadOnlyList<string> GetConfiguredPaths(PluginConfiguration config)
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string?[] candidates =
        [
            config.Videos.Active,
            config.Videos.Expiring,
            config.Videos.Expired,
            config.Videos.Courtesy,
            config.Videos.Trial
        ];

        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && seen.Add(candidate))
            {
                paths.Add(candidate);
            }
        }

        return paths;
    }
}
