using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EasyMovie.Plugin.Subtitles.Models;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Subtitles;

namespace EasyMovie.Plugin.Subtitles;

public interface ISubtitleSource
{
    string Name { get; }

    bool IsEnabled { get; }

    Task<IReadOnlyList<SubtitleCandidate>> SearchAsync(
        SubtitleSearchRequest request,
        CancellationToken cancellationToken);

    Task<SubtitleResponse?> DownloadAsync(
        string externalReference,
        CancellationToken cancellationToken);
}
