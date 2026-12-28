using System.Collections.Generic;
using MediaBrowser.Model.Plugins;

namespace EasyMovie.Plugin.Configuration;

public class PluginConfiguration : BasePluginConfiguration
{
    public string ApiUrl { get; set; } = "https://easymovie.lat/api/subscription.php";
    public int ExpiringThresholdDays { get; set; } = 7;
    public int TrialMaxDurationDays { get; set; } = 14;
    public int CacheDurationMinutes { get; set; } = 10;
    public int ApiTimeoutSeconds { get; set; } = 30;
    public VideoPaths Videos { get; set; } = new();

    public bool ForceTranscodeOnRetryEnabled { get; set; } = true;
    public int RetryShortStopThresholdSeconds { get; set; } = 10;
    public int RetryMaxShortStops { get; set; } = 3;
    public int RetryWindowSeconds { get; set; } = 300;
    public int RetryCooldownMinutes { get; set; } = 30;

    public bool CdnFailoverEnabled { get; set; } = true;
    public bool CdnFailoverDetectFfmpegErrors { get; set; } = true;
    public int CdnFailoverShortStopThresholdSeconds { get; set; } = 10;
    public int CdnFailoverMaxAttempts { get; set; } = 3;
    public int CdnFailoverCooldownMinutes { get; set; } = 60;

    public bool SubtitlesEnabled { get; set; } = true;
    public string SubdlApiKey { get; set; } = string.Empty;
    public bool OpenSubtitlesEnabled { get; set; } = true;
    public string OpenSubtitlesApiKey { get; set; } = string.Empty;
    public string OpenSubtitlesUsername { get; set; } = string.Empty;
    public string OpenSubtitlesPassword { get; set; } = string.Empty;
    public bool SubtitlesPreferHumanOverAi { get; set; } = true;
    public bool SubtitlesIncludeAiFallback { get; set; } = true;

    public class VideoPaths
    {
        public string Active { get; set; } = string.Empty;
        public string Expiring { get; set; } = string.Empty;
        public string Expired { get; set; } = string.Empty;
        public string Courtesy { get; set; } = string.Empty;
        public string Trial { get; set; } = string.Empty;
    }
}
