using EasyMovie.Plugin.Api;
using EasyMovie.Plugin.Configuration;
using EasyMovie.Plugin.Playback;
using EasyMovie.Plugin.Providers;
using EasyMovie.Plugin.Services;
using EasyMovie.Plugin.Subtitles;
using EasyMovie.Plugin.Tasks;
using EasyMovie.Plugin.Web;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Subtitles;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace EasyMovie.Plugin;

public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost serverApplicationHost)
    {
        Console.WriteLine("EasyMovie: Registering plugin services");
        services.AddMemoryCache();
        services.AddHttpContextAccessor();
        services.AddSingleton<PluginConfiguration>(provider => Plugin.Instance?.Configuration!);
        services.AddSingleton<Func<PluginConfiguration?>>(provider => () => provider.GetService<PluginConfiguration>());
        services.AddSingleton<SubscriptionClient>();
        services.AddSingleton<UserPolicyService>();
        services.AddSingleton<IPrerollConfigurationProvider, PrerollConfigurationProvider>();
        services.AddSingleton<PrerollVideoLibraryService>();
        services.AddSingleton<IPrerollVideoLibraryService>(sp => sp.GetRequiredService<PrerollVideoLibraryService>());
        services.AddHostedService<PrerollVideoLibraryService>(sp => sp.GetRequiredService<PrerollVideoLibraryService>());
        services.AddSingleton<IPrerollMainItemWarmupService, PrerollMainItemWarmupService>();
        services.AddSingleton<IIntroProvider, SubscriptionIntroProvider>();
        services.AddSingleton<SubtitleReleaseScorer>();
        services.AddSingleton<SubtitleArchiveExtractor>();
        services.AddSingleton<ISubtitleSource, SubdlSubtitleSource>();
        services.AddSingleton<ISubtitleSource, OpenSubtitlesSubtitleSource>();
        services.AddSingleton<ISubtitleProvider, EasyMovieSubtitleProvider>();
        services.AddSingleton<MediaBrowser.Model.Tasks.IScheduledTask, SubscriptionCacheResetTask>();
        services.AddSingleton<MediaBrowser.Model.Tasks.IScheduledTask, AutoEnableExpiredUsersTask>();
        services.AddSingleton<MediaBrowser.Model.Tasks.IScheduledTask, LibraryAccessSyncTask>();
        services.AddSingleton<MediaBrowser.Model.Tasks.IScheduledTask, FixEndDateTask>();
        services.AddSingleton<RetryTracker>();
        services.AddHostedService<RetryDetectionService>();
        services.AddHostedService<PlaybackInterceptor>();
        services.AddSingleton<MediaSourceFailoverService>();
        services.AddHostedService<MediaSourceFailoverService>(sp => sp.GetRequiredService<MediaSourceFailoverService>());
        services.AddHostedService<JavaScriptInjectorRegistrationService>();
        services.AddTransient<IStartupFilter, FailoverStartupFilter>();
        Console.WriteLine("EasyMovie: Plugin services registered successfully");
    }
}
