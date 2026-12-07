using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using EasyMovie.Plugin.Api;
using EasyMovie.Plugin.Configuration;
using EasyMovie.Plugin.Playback;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace EasyMovie.Plugin.Providers;

public sealed class SubscriptionIntroProvider : IIntroProvider
{
    private readonly SubscriptionClient _subscriptionClient;
    private readonly IPrerollVideoLibraryService _videoLibraryService;
    private readonly IPrerollMainItemWarmupService _mainItemWarmupService;
    private readonly ILogger<SubscriptionIntroProvider> _logger;

    public SubscriptionIntroProvider(
        SubscriptionClient subscriptionClient,
        IPrerollVideoLibraryService videoLibraryService,
        IPrerollMainItemWarmupService mainItemWarmupService,
        ILoggerFactory loggerFactory)
    {
        _subscriptionClient = subscriptionClient;
        _videoLibraryService = videoLibraryService;
        _mainItemWarmupService = mainItemWarmupService;
        _logger = loggerFactory.CreateLogger<SubscriptionIntroProvider>();
    }

    public string Name => "EasyMovie Subscription";

    public async Task<IEnumerable<IntroInfo>> GetIntros(BaseItem item, User user)
    {
        _logger.LogInformation("EasyMovie: GetIntros called for item {ItemName} by user {UserName}", item.Name, user.Username);

        var config = Plugin.Instance?.Configuration;
        if (config is null)
        {
            _logger.LogWarning("EasyMovie: Plugin configuration is null");
            return Enumerable.Empty<IntroInfo>();
        }

        if (_videoLibraryService.IsPluginVideo(item.Path, config))
        {
            return Enumerable.Empty<IntroInfo>();
        }

        var status = await _subscriptionClient.GetStatusAsync(user, config, default).ConfigureAwait(false);
        if (status.IsExpired)
        {
            return Enumerable.Empty<IntroInfo>();
        }

        var path = new PrerollVideoSelector().Select(status, config.Videos);
        if (string.IsNullOrWhiteSpace(path))
        {
            return Enumerable.Empty<IntroInfo>();
        }

        if (!File.Exists(path))
        {
            _logger.LogWarning("Intro video not found at {Path}", path);
            return Enumerable.Empty<IntroInfo>();
        }

        var libraryItem = _videoLibraryService.GetOrCreateLibraryItem(path);
        if (libraryItem is null)
        {
            _logger.LogWarning("Intro video is not indexed in Jellyfin library: {Path}", path);
            return Enumerable.Empty<IntroInfo>();
        }

        _mainItemWarmupService.TriggerWarmUp(item, user);

        _logger.LogInformation("Queued subscription intro ({Status}) for {Item}", status.Status, item.Name);
        return new[]
        {
            new IntroInfo
            {
                Path = libraryItem.Path,
                ItemId = libraryItem.Id
            }
        };
    }
}
