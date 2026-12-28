using System;
using System.Linq;
using System.Net.Http;
using EasyMovie.Plugin.Configuration;
using EasyMovie.Plugin.Playback;
using EasyMovie.Plugin.Providers;
using EasyMovie.Plugin.Subtitles;
using FluentAssertions;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller.Subtitles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace EasyMovie.Plugin.Tests;

public class PluginServiceRegistratorTests
{
    [Fact]
    public void RegisterServices_RegistersPrerollVideoLibraryServiceAsSharedSingletonAndHostedService()
    {
        var provider = BuildServiceProvider();

        var concrete = provider.GetRequiredService<PrerollVideoLibraryService>();
        var iface = provider.GetRequiredService<IPrerollVideoLibraryService>();
        var hosted = provider.GetServices<IHostedService>().OfType<PrerollVideoLibraryService>().Single();

        ReferenceEquals(concrete, iface).Should().BeTrue();
        ReferenceEquals(concrete, hosted).Should().BeTrue();
    }

    [Fact]
    public void RegisterServices_ResolvesSubscriptionIntroProviderAndPlaybackInterceptor()
    {
        var provider = BuildServiceProvider();

        var introProvider = provider.GetServices<IIntroProvider>().OfType<SubscriptionIntroProvider>().SingleOrDefault();
        var playbackInterceptor = provider.GetServices<IHostedService>().OfType<PlaybackInterceptor>().SingleOrDefault();
        var warmupService = provider.GetService<IPrerollMainItemWarmupService>();

        introProvider.Should().NotBeNull();
        playbackInterceptor.Should().NotBeNull();
        warmupService.Should().NotBeNull();
    }

    [Fact]
    public void RegisterServices_ResolvesSubtitleProviderAndSources()
    {
        var provider = BuildServiceProvider();

        var subtitleProvider = provider.GetServices<ISubtitleProvider>()
            .OfType<EasyMovieSubtitleProvider>()
            .SingleOrDefault();
        var sources = provider.GetServices<ISubtitleSource>().ToList();

        subtitleProvider.Should().NotBeNull();
        sources.OfType<SubdlSubtitleSource>().Should().ContainSingle();
        sources.OfType<OpenSubtitlesSubtitleSource>().Should().ContainSingle();
    }

    [Fact]
    public void RegisterServices_ConfigProviderReturnsLivePluginInstance()
    {
        var provider = BuildServiceProvider();

        var configProvider = provider.GetRequiredService<Func<PluginConfiguration?>>();
        var resolved = configProvider();

        ReferenceEquals(resolved, Plugin.Instance?.Configuration).Should().BeTrue();
    }

    private static ServiceProvider BuildServiceProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new Mock<ILibraryManager>().Object);
        services.AddSingleton(new Mock<IUserManager>().Object);
        services.AddSingleton(new Mock<ISessionManager>().Object);
        services.AddSingleton(new Mock<IMediaSourceManager>().Object);
        services.AddSingleton(new Mock<ITranscodeManager>().Object);
        services.AddSingleton(new Mock<IHttpClientFactory>().Object);

        var registrator = new PluginServiceRegistrator();
        registrator.RegisterServices(services, new Mock<IServerApplicationHost>().Object);

        return services.BuildServiceProvider();
    }
}
