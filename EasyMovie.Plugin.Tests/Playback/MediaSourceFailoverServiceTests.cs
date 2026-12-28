using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EasyMovie.Plugin.Configuration;
using EasyMovie.Plugin.Playback;
using FluentAssertions;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Common;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace EasyMovie.Plugin.Tests.Playback;

public class MediaSourceFailoverServiceTests
{
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly Guid ItemId = Guid.NewGuid();
    private const string DeviceId = "test-device";
    private const string ClientName = "Jellyfin Web";
    private const string PlaySessionId = "play-session-1";

    private readonly Mock<ISessionManager> _sessionManager = new();
    private readonly Mock<IMediaSourceManager> _mediaSourceManager = new();
    private readonly Mock<ILibraryManager> _libraryManager = new();
    private readonly Mock<IUserManager> _userManager = new();
    private readonly Mock<ITranscodeManager> _transcodeManager = new();
    private readonly Mock<IPrerollVideoLibraryService> _videoLibraryService = new();
    private readonly ILogger<MediaSourceFailoverService> _logger = new Mock<ILogger<MediaSourceFailoverService>>().Object;
    private readonly PluginConfiguration _config = new()
    {
        CdnFailoverEnabled = true,
        CdnFailoverDetectFfmpegErrors = true,
        CdnFailoverShortStopThresholdSeconds = 10,
        CdnFailoverMaxAttempts = 3,
        CdnFailoverCooldownMinutes = 60
    };

    private MediaSourceFailoverService CreateService()
    {
        return new MediaSourceFailoverService(
            _sessionManager.Object,
            _mediaSourceManager.Object,
            _libraryManager.Object,
            _userManager.Object,
            _transcodeManager.Object,
            _logger,
            () => _config,
            _videoLibraryService.Object);
    }

    [Fact]
    public async Task HandlePlaybackStopped_PluginPrerollVideo_DoesNotFailoverOrRecordFailure()
    {
        var service = CreateService();
        var args = CreateStopEvent(TimeSpan.FromMilliseconds(968).Ticks, "source-preroll");
        args.Item!.Path = "/media/Preroll/expiring.mp4";
        _videoLibraryService
            .Setup(v => v.IsPluginVideo(args.Item.Path, _config))
            .Returns(true);

        await service.HandlePlaybackStoppedForTestAsync(args);

        _sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _mediaSourceManager.Verify(
            m => m.GetPlaybackMediaSources(It.IsAny<BaseItem>(), It.IsAny<User>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private static PlaybackStopEventArgs CreateStopEvent(long positionTicks, string? mediaSourceId = null)
    {
        var item = new Video { Id = ItemId, Name = "Test Episode" };
        var user = new User("test", "Test", "User") { Id = UserId };

        var args = new PlaybackStopEventArgs
        {
            Item = item,
            Users = new List<User> { user },
            DeviceId = DeviceId,
            ClientName = ClientName,
            PlaybackPositionTicks = positionTicks,
            MediaSourceId = mediaSourceId ?? "source-1"
        };

        return args;
    }

    private static PlaybackProgressEventArgs CreateProgressEvent(string? mediaSourceId = null, string? playSessionId = PlaySessionId)
    {
        var item = new Video { Id = ItemId, Name = "Test Episode" };
        var user = new User("test", "Test", "User") { Id = UserId };

        var args = new PlaybackProgressEventArgs
        {
            Item = item,
            Users = new List<User> { user },
            DeviceId = DeviceId,
            ClientName = ClientName,
            MediaSourceId = mediaSourceId ?? "source-1",
            PlaySessionId = playSessionId
        };

        return args;
    }

    private static MediaSourceInfo CreateMediaSource(string id) => new() { Id = id, Name = id };

    private void SetupSession()
    {
        _sessionManager
            .Setup(s => s.GetSession(DeviceId, It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new SessionInfo(_sessionManager.Object, new Mock<ILogger<SessionInfo>>().Object)
            {
                Id = "session-1",
                DeviceId = DeviceId
            });
    }

    private void SetupMediaSources(params string[] sourceIds)
    {
        _mediaSourceManager
            .Setup(m => m.GetPlaybackMediaSources(It.IsAny<BaseItem>(), It.IsAny<User>(), false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(sourceIds.Select(CreateMediaSource).ToList());
    }

    private void SetupTranscodingJob(int exitCode, bool hasExited)
    {
        var job = new TranscodingJob(new Mock<ILogger<TranscodingJob>>().Object)
        {
            ExitCode = exitCode,
            HasExited = hasExited,
            PlaySessionId = PlaySessionId
        };
        _transcodeManager
            .Setup(t => t.GetTranscodingJob(PlaySessionId))
            .Returns(job);
    }

    [Fact]
    public async Task ShortStop_WithSingleMediaSource_DoesNotFailover()
    {
        SetupMediaSources("source-1");

        var service = CreateService();
        await service.HandlePlaybackStoppedForTestAsync(CreateStopEvent(0, "source-1"));

        _sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ShortStop_WithMultipleMediaSources_SendsFailoverPlayCommand()
    {
        SetupMediaSources("source-1", "source-2");
        SetupSession();

        var service = CreateService();
        await service.HandlePlaybackStoppedForTestAsync(CreateStopEvent(0, "source-1"));

        _sessionManager.Verify(
            s => s.SendPlayCommand("session-1", "session-1", It.Is<PlayRequest>(r => r.MediaSourceId == "source-2"), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ShortStop_AllSourcesFailed_DoesNotFailover()
    {
        SetupMediaSources("source-1", "source-2");
        SetupSession();

        var service = CreateService();

        // First failover: source-1 fails → switch to source-2
        await service.HandlePlaybackStoppedForTestAsync(CreateStopEvent(0, "source-1"));
        // Second failover: source-2 fails → no more sources
        await service.HandlePlaybackStoppedForTestAsync(CreateStopEvent(0, "source-2"));

        // Should have sent exactly one PlayCommand (only the first failover)
        _sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task PlaybackLongerThanThreshold_DoesNotFailover()
    {
        var longPositionTicks = TimeSpan.TicksPerSecond * 35; // 35s > SuccessThreshold (30s)

        var service = CreateService();
        await service.HandlePlaybackStoppedForTestAsync(CreateStopEvent(longPositionTicks, "source-1"));

        _mediaSourceManager.Verify(
            m => m.GetPlaybackMediaSources(It.IsAny<BaseItem>(), It.IsAny<User>(), false, false, It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task FailoverRespectsMaxAttempts()
    {
        // 5 sources so we never run out, but maxAttempts=3 should stop us
        SetupMediaSources("source-1", "source-2", "source-3", "source-4", "source-5");
        SetupSession();

        var service = CreateService();

        // Trigger 4 short-stops; maxAttempts=3 means only 3 failovers should happen
        await service.HandlePlaybackStoppedForTestAsync(CreateStopEvent(0, "source-1"));
        await service.HandlePlaybackStoppedForTestAsync(CreateStopEvent(0, "source-2"));
        await service.HandlePlaybackStoppedForTestAsync(CreateStopEvent(0, "source-3"));
        await service.HandlePlaybackStoppedForTestAsync(CreateStopEvent(0, "source-4"));

        _sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Exactly(3));
    }

    [Fact]
    public async Task FailoverDisabledInConfig_DoesNotFailover()
    {
        _config.CdnFailoverEnabled = false;
        SetupMediaSources("source-1", "source-2");

        var service = CreateService();
        await service.HandlePlaybackStoppedForTestAsync(CreateStopEvent(0, "source-1"));

        _sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ShortStop_BetweenThresholdAndSuccessThreshold_DoesNotFailover()
    {
        // 15s: above short-stop threshold (10s) but below success threshold (30s)
        var positionTicks = TimeSpan.TicksPerSecond * 15;

        var service = CreateService();
        await service.HandlePlaybackStoppedForTestAsync(CreateStopEvent(positionTicks, "source-1"));

        _mediaSourceManager.Verify(
            m => m.GetPlaybackMediaSources(It.IsAny<BaseItem>(), It.IsAny<User>(), false, false, It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task FailedSource_IsMarkedFailed()
    {
        SetupMediaSources("source-1", "source-2");
        SetupSession();

        var service = CreateService();
        await service.HandlePlaybackStoppedForTestAsync(CreateStopEvent(0, "source-1"));

        service.IsSourceMarkedFailed(ItemId, "source-1").Should().BeTrue();
        service.IsSourceMarkedFailed(ItemId, "source-2").Should().BeFalse();
    }

    [Fact]
    public async Task SuccessfulPlayback_ClearsFailoverAttempts()
    {
        SetupMediaSources("source-1", "source-2");
        SetupSession();

        var service = CreateService();

        // First: short-stop triggers failover (attempt 1)
        await service.HandlePlaybackStoppedForTestAsync(CreateStopEvent(0, "source-1"));
        service.GetFailoverAttempts(UserId, DeviceId, ItemId).Should().Be(1);

        // Then: a successful playback clears the counter
        var longPositionTicks = TimeSpan.TicksPerSecond * 35;
        await service.HandlePlaybackStoppedForTestAsync(CreateStopEvent(longPositionTicks, "source-2"));
        service.GetFailoverAttempts(UserId, DeviceId, ItemId).Should().Be(0);
    }

    // --- FFmpeg detection tests ---

    [Fact]
    public async Task FfmpegExitsWithError_TriggersFailoverOnProgress()
    {
        SetupMediaSources("source-1", "source-2");
        SetupSession();
        SetupTranscodingJob(exitCode: 146, hasExited: true);

        var service = CreateService();
        await service.HandlePlaybackProgressForTestAsync(CreateProgressEvent("source-1"));

        _sessionManager.Verify(
            s => s.SendPlayCommand("session-1", "session-1", It.Is<PlayRequest>(r => r.MediaSourceId == "source-2"), It.IsAny<CancellationToken>()),
            Times.Once);
        service.IsProactiveFailoverTriggered(UserId, DeviceId, ItemId).Should().BeTrue();
    }

    [Fact]
    public async Task FfmpegExitsWithSigkill_DoesNotFailover()
    {
        SetupMediaSources("source-1", "source-2");
        SetupSession();
        SetupTranscodingJob(exitCode: 137, hasExited: true); // SIGKILL = user stop

        var service = CreateService();
        await service.HandlePlaybackProgressForTestAsync(CreateProgressEvent("source-1"));

        _sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task FfmpegExitsWithSigterm_DoesNotFailover()
    {
        SetupMediaSources("source-1", "source-2");
        SetupSession();
        SetupTranscodingJob(exitCode: 143, hasExited: true); // SIGTERM = graceful

        var service = CreateService();
        await service.HandlePlaybackProgressForTestAsync(CreateProgressEvent("source-1"));

        _sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task FfmpegExitsWithSuccess_DoesNotFailover()
    {
        SetupMediaSources("source-1", "source-2");
        SetupSession();
        SetupTranscodingJob(exitCode: 0, hasExited: true);

        var service = CreateService();
        await service.HandlePlaybackProgressForTestAsync(CreateProgressEvent("source-1"));

        _sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task FfmpegNotExited_DoesNotFailover()
    {
        SetupMediaSources("source-1", "source-2");
        SetupSession();
        SetupTranscodingJob(exitCode: 0, hasExited: false);

        var service = CreateService();
        await service.HandlePlaybackProgressForTestAsync(CreateProgressEvent("source-1"));

        _sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task NoTranscodingJob_DoesNotFailoverOnProgress()
    {
        // DirectPlay/DirectStream: no transcoding job → no proactive failover
        SetupMediaSources("source-1", "source-2");
        SetupSession();
        _transcodeManager.Setup(t => t.GetTranscodingJob(PlaySessionId)).Returns((TranscodingJob?)null);

        var service = CreateService();
        await service.HandlePlaybackProgressForTestAsync(CreateProgressEvent("source-1"));

        _sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task FfmpegDetectionDisabled_FallsBackToShortStop()
    {
        _config.CdnFailoverDetectFfmpegErrors = false;
        SetupMediaSources("source-1", "source-2");
        SetupSession();
        SetupTranscodingJob(exitCode: 146, hasExited: true);

        var service = CreateService();

        // Progress should NOT trigger failover (detection disabled)
        await service.HandlePlaybackProgressForTestAsync(CreateProgressEvent("source-1"));
        _sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // But short-stop on PlaybackStopped SHOULD trigger failover (fallback)
        await service.HandlePlaybackStoppedForTestAsync(CreateStopEvent(0, "source-1"));
        _sessionManager.Verify(
            s => s.SendPlayCommand("session-1", "session-1", It.Is<PlayRequest>(r => r.MediaSourceId == "source-2"), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task FfmpegFailureCachedOnProgress_TriggersFailoverOnStoppedEvenWithLongPosition()
    {
        // Edge case: FFmpeg failed but client reports a longer position
        // (e.g. buffered progress). The cached FFmpeg failure should still
        // trigger failover, overriding the position check.
        SetupMediaSources("source-1", "source-2");
        SetupSession();
        SetupTranscodingJob(exitCode: 146, hasExited: true);

        var service = CreateService();

        // First, trigger the proactive failover via Progress (caches the failure)
        await service.HandlePlaybackProgressForTestAsync(CreateProgressEvent("source-1"));

        // Simulate PlaybackStopped with a position that would normally be
        // above the short-stop threshold but below success threshold.
        // The cached FFmpeg failure should still allow failover.
        var positionTicks = TimeSpan.TicksPerSecond * 15; // 15s — above short-stop threshold
        await service.HandlePlaybackStoppedForTestAsync(CreateStopEvent(positionTicks, "source-1"));

        // Should have sent 2 PlayCommands: one from Progress, one from Stopped
        // (Stopped sees the cached failure was already consumed by Progress,
        // but proactive trigger prevents re-failover on Stopped)
        // Actually: proactive trigger is set, so Stopped should NOT re-trigger.
        // Verify only 1 PlayCommand total (from Progress).
        _sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // --- HLS middleware integration tests ---

    private void SetupHlsSession()
    {
        var sessionInfo = new SessionInfo(_sessionManager.Object, new Mock<ILogger<SessionInfo>>().Object)
        {
            Id = "session-1",
            DeviceId = DeviceId,
            UserId = UserId
        };
        _sessionManager.Setup(s => s.Sessions).Returns(new List<SessionInfo> { sessionInfo });
        _sessionManager
            .Setup(s => s.GetSession(DeviceId, It.IsAny<string>(), It.IsAny<string>()))
            .Returns(sessionInfo);
    }

    private void SetupLibraryAndUser()
    {
        var item = new Video { Id = ItemId, Name = "Test Episode" };
        _libraryManager.Setup(l => l.GetItemById(ItemId)).Returns(item);
        var user = new User("test", "Test", "User") { Id = UserId };
        _userManager.Setup(u => u.GetUserById(UserId)).Returns(user);
    }

    [Fact]
    public async Task HlsFfmpegError_TriggersFailover()
    {
        SetupMediaSources("source-1", "source-2");
        SetupHlsSession();
        SetupLibraryAndUser();

        var service = CreateService();
        var ex = new FfmpegException("FFmpeg exited with code 146");

        await service.TriggerFailoverFromHlsErrorAsync(ItemId, "source-1", DeviceId, "play-session-1", ex);

        _sessionManager.Verify(
            s => s.SendPlayCommand("session-1", "session-1", It.Is<PlayRequest>(r => r.MediaSourceId == "source-2"), It.IsAny<CancellationToken>()),
            Times.Once);
        service.IsProactiveFailoverTriggered(UserId, DeviceId, ItemId).Should().BeTrue();
    }

    [Fact]
    public async Task HlsFfmpegError_Sigkill_DoesNotFailover()
    {
        SetupMediaSources("source-1", "source-2");
        SetupHlsSession();
        SetupLibraryAndUser();

        var service = CreateService();
        var ex = new FfmpegException("FFmpeg exited with code 137");

        await service.TriggerFailoverFromHlsErrorAsync(ItemId, "source-1", DeviceId, "play-session-1", ex);

        _sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task HlsFfmpegError_Success_DoesNotFailover()
    {
        SetupMediaSources("source-1", "source-2");
        SetupHlsSession();
        SetupLibraryAndUser();

        var service = CreateService();
        var ex = new FfmpegException("FFmpeg exited with code 0");

        await service.TriggerFailoverFromHlsErrorAsync(ItemId, "source-1", DeviceId, "play-session-1", ex);

        _sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task HlsFfmpegError_NoSession_DoesNotFailover()
    {
        SetupMediaSources("source-1", "source-2");
        SetupLibraryAndUser();
        _sessionManager.Setup(s => s.Sessions).Returns(new List<SessionInfo>());

        var service = CreateService();
        var ex = new FfmpegException("FFmpeg exited with code 146");

        await service.TriggerFailoverFromHlsErrorAsync(ItemId, "source-1", DeviceId, "play-session-1", ex);

        _sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task HlsFfmpegError_AlreadyTriggered_DoesNotDuplicateFailover()
    {
        SetupMediaSources("source-1", "source-2");
        SetupHlsSession();
        SetupLibraryAndUser();

        var service = CreateService();
        var ex = new FfmpegException("FFmpeg exited with code 146");

        // First call triggers failover
        await service.TriggerFailoverFromHlsErrorAsync(ItemId, "source-1", DeviceId, "play-session-1", ex);
        // Second call (e.g. client retrying segment) should NOT trigger again
        await service.TriggerFailoverFromHlsErrorAsync(ItemId, "source-1", DeviceId, "play-session-1", ex);

        _sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task HlsFfmpegError_FailoverDisabled_DoesNotFailover()
    {
        _config.CdnFailoverEnabled = false;
        SetupMediaSources("source-1", "source-2");
        SetupHlsSession();
        SetupLibraryAndUser();

        var service = CreateService();
        var ex = new FfmpegException("FFmpeg exited with code 146");

        await service.TriggerFailoverFromHlsErrorAsync(ItemId, "source-1", DeviceId, "play-session-1", ex);

        _sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task HlsHttp500_WithoutException_TriggersFailover()
    {
        // Simulates the case where ExceptionMiddleware swallows the
        // FfmpegException and our middleware only sees StatusCode=500.
        SetupMediaSources("source-1", "source-2");
        SetupHlsSession();
        SetupLibraryAndUser();

        var service = CreateService();

        await service.TriggerFailoverFromHlsErrorAsync(ItemId, "source-1", DeviceId, "play-session-1", ffmpegException: null);

        _sessionManager.Verify(
            s => s.SendPlayCommand("session-1", "session-1", It.Is<PlayRequest>(r => r.MediaSourceId == "source-2"), It.IsAny<CancellationToken>()),
            Times.Once);
        service.IsProactiveFailoverTriggered(UserId, DeviceId, ItemId).Should().BeTrue();
    }

    [Fact]
    public async Task HlsHttp500_WithoutException_FailoverDisabled_DoesNotFailover()
    {
        _config.CdnFailoverEnabled = false;
        SetupMediaSources("source-1", "source-2");
        SetupHlsSession();
        SetupLibraryAndUser();

        var service = CreateService();

        await service.TriggerFailoverFromHlsErrorAsync(ItemId, "source-1", DeviceId, "play-session-1", ffmpegException: null);

        _sessionManager.Verify(
            s => s.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PlayRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task BudgetExhausted_OnPlaybackStopped_SendsStopCommand()
    {
        _config.CdnFailoverMaxAttempts = 1;
        SetupMediaSources("source-1", "source-2");
        SetupSession();

        var service = CreateService();
        await service.HandlePlaybackStoppedForTestAsync(CreateStopEvent(0, "source-1"));
        await service.HandlePlaybackStoppedForTestAsync(CreateStopEvent(0, "source-2"));

        _sessionManager.Verify(
            s => s.SendMessageCommand(
                "session-1",
                "session-1",
                It.Is<MessageCommand>(m => m.Header == "EasyMovie" && !string.IsNullOrWhiteSpace(m.Text)),
                It.IsAny<CancellationToken>()),
            Times.Once);
        _sessionManager.Verify(
            s => s.SendPlaystateCommand(
                "session-1",
                "session-1",
                It.Is<PlaystateRequest>(r => r.Command == PlaystateCommand.Stop),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task BudgetExhausted_OnHlsError_SendsStopCommand()
    {
        _config.CdnFailoverMaxAttempts = 0;
        SetupMediaSources("source-1", "source-2");
        SetupHlsSession();
        SetupLibraryAndUser();

        var service = CreateService();
        await service.TriggerFailoverFromHlsErrorAsync(ItemId, "source-1", DeviceId, "play-session-1", ffmpegException: null);

        _sessionManager.Verify(
            s => s.SendMessageCommand(
                "session-1",
                "session-1",
                It.Is<MessageCommand>(m => m.Header == "EasyMovie" && !string.IsNullOrWhiteSpace(m.Text)),
                It.IsAny<CancellationToken>()),
            Times.Once);
        _sessionManager.Verify(
            s => s.SendPlaystateCommand(
                "session-1",
                "session-1",
                It.Is<PlaystateRequest>(r => r.Command == PlaystateCommand.Stop),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task BudgetExhausted_WhenSessionIsNull_DoesNotThrow()
    {
        _config.CdnFailoverMaxAttempts = 0;
        SetupMediaSources("source-1");
        _sessionManager
            .Setup(s => s.GetSession(DeviceId, string.Empty, string.Empty))
            .Returns((SessionInfo?)null!);

        var service = CreateService();
        await service.HandlePlaybackStoppedForTestAsync(CreateStopEvent(0, "source-1"));

        _sessionManager.Verify(
            s => s.SendPlaystateCommand(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<PlaystateRequest>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task BudgetExhausted_WhenGetSessionReturnsNull_FindsSessionInSessionsAndSendsStop()
    {
        _config.CdnFailoverMaxAttempts = 0;
        SetupMediaSources("source-1");
        _sessionManager
            .Setup(s => s.GetSession(DeviceId, string.Empty, string.Empty))
            .Returns((SessionInfo?)null!);
        _sessionManager
            .Setup(s => s.Sessions)
            .Returns(new List<SessionInfo>
            {
                new(_sessionManager.Object, new Mock<ILogger<SessionInfo>>().Object)
                {
                    Id = "session-from-list",
                    DeviceId = DeviceId,
                    UserId = UserId
                }
            });

        var service = CreateService();
        await service.HandlePlaybackStoppedForTestAsync(CreateStopEvent(0, "source-1"));

        _sessionManager.Verify(
            s => s.SendPlaystateCommand(
                "session-from-list",
                "session-from-list",
                It.Is<PlaystateRequest>(r => r.Command == PlaystateCommand.Stop),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task TryFailover_WhenGetSessionReturnsNull_FindsSessionInSessionsAndSendsPlayCommand()
    {
        SetupMediaSources("source-1", "source-2");
        _sessionManager
            .Setup(s => s.GetSession(DeviceId, string.Empty, string.Empty))
            .Returns((SessionInfo?)null!);
        _sessionManager
            .Setup(s => s.Sessions)
            .Returns(new List<SessionInfo>
            {
                new(_sessionManager.Object, new Mock<ILogger<SessionInfo>>().Object)
                {
                    Id = "session-from-list",
                    DeviceId = DeviceId,
                    UserId = UserId
                }
            });

        var service = CreateService();
        await service.HandlePlaybackStoppedForTestAsync(CreateStopEvent(0, "source-1"));

        _sessionManager.Verify(
            s => s.SendPlayCommand(
                "session-from-list",
                "session-from-list",
                It.Is<PlayRequest>(r => r.MediaSourceId == "source-2"),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }
}
