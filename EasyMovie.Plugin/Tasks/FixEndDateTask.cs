using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace EasyMovie.Plugin.Tasks;

public sealed class FixEndDateTask : IScheduledTask, IConfigurableScheduledTask
{
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<FixEndDateTask> _logger;

    public FixEndDateTask(ILibraryManager libraryManager, ILogger<FixEndDateTask> logger)
    {
        _libraryManager = libraryManager;
        _logger = logger;
    }

    public string Name => "EasyMovie: Fix EndDate en items sin fecha";

    public string Key => "EasyMovieFixEndDate";

    public string Description => "Setea EndDate=DateCreated para items con EndDate=NULL (grabaciones de TV, películas locales sin metadata) y EndDate=PremiereDate para items Gelato con centinela 9999-01-01 que ya tienen stream reproducible y PremiereDate pasada.";

    public string Category => "EasyMovie Subscription";

    public bool IsHidden => false;

    public bool IsEnabled => true;

    public bool IsLogged => true;

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting FixEndDate task");
        progress.Report(0);

        var now = DateTime.UtcNow;
        var query = new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Video, BaseItemKind.Movie }
        };

        var items = _libraryManager.GetItemList(query, allowExternalContent: false);
        var keysWithStreams = new HashSet<string>(
            items
                .Where(IsHttpStream)
                .Select(i => i.PresentationUniqueKey)
                .Where(k => !string.IsNullOrEmpty(k))!,
            StringComparer.OrdinalIgnoreCase);

        var needsFix = items
            .Where(i =>
                i.EndDate is null
                || (IsSentinelEndDate(i.EndDate)
                    && i.PremiereDate.HasValue
                    && i.PremiereDate.Value <= now
                    && (IsHttpStream(i)
                        || (!string.IsNullOrEmpty(i.PresentationUniqueKey)
                            && keysWithStreams.Contains(i.PresentationUniqueKey)))))
            .ToList();

        var nullCount = needsFix.Count(i => i.EndDate is null);
        var sentinelCount = needsFix.Count - nullCount;

        _logger.LogInformation(
            "Found {Total} items, {NeedsFix} need fixing ({NullCount} with EndDate=NULL, {SentinelCount} with sentinel 9999-01-01 and playable stream)",
            items.Count,
            needsFix.Count,
            nullCount,
            sentinelCount);

        if (needsFix.Count == 0)
        {
            progress.Report(100);
            _logger.LogInformation("FixEndDate completed. No items needed fixing.");
            return;
        }

        var fixedCount = 0;
        foreach (var item in needsFix)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            item.EndDate = ResolveFixedEndDate(item);
            fixedCount++;
        }

        if (fixedCount > 0)
        {
            await _libraryManager
                .UpdateItemsAsync(needsFix, null!, ItemUpdateType.MetadataEdit, cancellationToken)
                .ConfigureAwait(false);
        }

        _logger.LogInformation("FixEndDate completed. Fixed {Count} item(s)", fixedCount);
        progress.Report(100);
    }

    private static bool IsSentinelEndDate(DateTime? endDate) =>
        endDate.HasValue && endDate.Value.Year >= 9999;

    private static bool IsHttpStream(BaseItem item) =>
        !string.IsNullOrEmpty(item.Path)
        && (item.Path.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || item.Path.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    private static DateTime ResolveFixedEndDate(BaseItem item) =>
        item.EndDate is null ? item.DateCreated : item.PremiereDate!.Value;

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        // Run every 6 hours
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.IntervalTrigger,
            IntervalTicks = TimeSpan.FromHours(6).Ticks
        };
    }
}
