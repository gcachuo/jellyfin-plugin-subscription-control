namespace EasyMovie.Plugin.Subtitles.Models;

public sealed class SubtitleCandidate
{
    public string SourceName { get; set; } = string.Empty;
    public string ExternalId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string ReleaseName { get; set; } = string.Empty;
    public string Language { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string DownloadUrl { get; set; } = string.Empty;
    public bool IsAiTranslated { get; set; }
    public bool IsHearingImpaired { get; set; }
    public int DownloadCount { get; set; }
    public float? CommunityRating { get; set; }
    public string Format { get; set; } = "srt";
    public double Score { get; set; }
}
