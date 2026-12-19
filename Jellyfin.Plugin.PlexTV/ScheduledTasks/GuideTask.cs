using Jellyfin.Plugin.PlexTV.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.PlexTV.ScheduledTasks;

/// <summary>
/// Plex's guide is one request per channel per day, so it is cached and fetched here, a request at a time with a
/// pause between them: only days that are missing or older than the set hours. Runs every 6 hours and after each
/// channel refresh, then asks Jellyfin to reload the guide.
/// </summary>
public class GuideTask : IScheduledTask
{
    private static string? _lastLineup;

    private readonly GuideCache _guide;
    private readonly GuideRefresher _jellyfinGuide;
    private readonly ChannelStore _store;

    public GuideTask(GuideCache guide, GuideRefresher jellyfinGuide, ChannelStore store)
    {
        _guide = guide;
        _jellyfinGuide = jellyfinGuide;
        _store = store;
    }

    public string Name => "Update Plex TV guide";

    public string Key => "PlexTvGuide";

    public string Description =>
        "Fetches the Plex TV guide for the channels sent to Jellyfin (only days that are missing or old), then refreshes Jellyfin's guide.";

    public string Category => "Live TV";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var fetched = await _guide.UpdateAsync(progress, cancellationToken).ConfigureAwait(false);
        var cfg = Plugin.Instance!.Configuration;

        // Reload Jellyfin's guide when there is something new for it: guide days, or a different set of channels.
        var lineup = string.Join(",", _store.GetVisible(cfg).Select(v => v.Channel.Key + "=" + v.Channel.Name));
        var changed = lineup != _lastLineup;
        _lastLineup = lineup;
        if (cfg.RefreshJellyfinGuide && (fetched > 0 || changed || (cfg.PendingChannelChanges?.Length ?? 0) > 0))
        {
            _jellyfinGuide.Run();
        }
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.IntervalTrigger,
            IntervalTicks = TimeSpan.FromHours(6).Ticks
        };
    }
}
