using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

namespace EasyMovie.Plugin.Playback;

/// <summary>
/// Registers <see cref="FailoverMiddleware"/> at the start of the ASP.NET
/// pipeline so it can intercept <see cref="MediaBrowser.Common.FfmpegException"/>
/// before Jellyfin's default <c>ExceptionMiddleware</c> handles the 500.
/// </summary>
public sealed class FailoverStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        => app =>
        {
            app.UseMiddleware<ExpiredPlaybackBlockMiddleware>();
            app.UseMiddleware<HlsSegmentLengthMiddleware>();
            app.UseMiddleware<UncachedEarlyExitMiddleware>();
            app.UseMiddleware<FailoverMiddleware>();
            next(app);
        };
}
