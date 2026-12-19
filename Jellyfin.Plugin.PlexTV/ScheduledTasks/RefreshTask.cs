using Jellyfin.Plugin.PlexTV.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.PlexTV.ScheduledTasks;

/// <summary>
/// Keeps the channel list and stream health fresh, works out the duplicates, then updates the guide. Runs at startup
/// and every day at 4am (an hour after the Pluto TV plugin's 3am run, so its check results are fresh).
/// </summary>
public class RefreshTask : IScheduledTask
{
    private static string? _lastLineup;

    private readonly PlexService _service;
    private readonly LiveTvRegistrar _registrar;
    private readonly GuideCache _guide;
    private readonly GuideRefresher _jellyfinGuide;
    private readonly ChannelStore _store;

    public RefreshTask(PlexService service, LiveTvRegistrar registrar, GuideCache guide, GuideRefresher jellyfinGuide, ChannelStore store)
    {
        _service = service;
        _registrar = registrar;
        _guide = guide;
        _jellyfinGuide = jellyfinGuide;
        _store = store;
    }

    public string Name => "Refresh Plex TV channels and check streams";

    public string Key => "PlexTvRefresh";

    public string Description =>
        "Fetches the Plex TV channel list, checks that each channel is really streaming video, leaves out channels another tuner already has, then updates the guide.";

    public string Category => "Live TV";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        _registrar.Ensure();
        await _service.RefreshAsync(true, new Scaled(progress, 0, 0.7), cancellationToken).ConfigureAwait(false);
        _registrar.Ensure();

        // Plex's guide is one request per channel per day, so it is cached: only days that are missing or older than
        // the set hours are fetched, for the channels sent to Jellyfin.
        var fetched = await _guide.UpdateAsync(new Scaled(progress, 70, 0.3), cancellationToken).ConfigureAwait(false);

        // Reload Jellyfin's guide when there is something new for it: guide days, or a different set of channels.
        var cfg = Plugin.Instance!.Configuration;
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
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.StartupTrigger };
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(4).Ticks
        };
    }

    /// <summary>Reports a stage's 0-100 progress as its share of the whole task, on the caller's thread.</summary>
    private sealed class Scaled : IProgress<double>
    {
        private readonly IProgress<double> _inner;
        private readonly double _start;
        private readonly double _share;

        public Scaled(IProgress<double> inner, double start, double share)
        {
            _inner = inner;
            _start = start;
            _share = share;
        }

        public void Report(double value) => _inner.Report(_start + (value * _share));
    }
}
