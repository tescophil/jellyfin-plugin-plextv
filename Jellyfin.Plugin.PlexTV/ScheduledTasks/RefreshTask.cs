using Jellyfin.Plugin.PlexTV.Services;
using Jellyfin.Plugin.Shared.Guide;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PlexTV.ScheduledTasks;

/// <summary>
/// Keeps the channel list and stream health fresh, works out the duplicates, then updates the guide. Runs at startup
/// and every day at 3am.
/// </summary>
public class RefreshTask : IScheduledTask
{
    private static string? _lastLineup;

    private readonly PlexService _service;
    private readonly LiveTvRegistrar _registrar;
    private readonly GuideCache _guide;
    private readonly GuideRefresher _jellyfinGuide;
    private readonly ChannelStore _store;
    private readonly ILibraryManager _library;
    private readonly IConfigurationManager _config;
    private readonly ILogger<RefreshTask> _logger;

    public RefreshTask(
        PlexService service,
        LiveTvRegistrar registrar,
        GuideCache guide,
        GuideRefresher jellyfinGuide,
        ChannelStore store,
        ILibraryManager library,
        IConfigurationManager config,
        ILogger<RefreshTask> logger)
    {
        _service = service;
        _registrar = registrar;
        _guide = guide;
        _jellyfinGuide = jellyfinGuide;
        _store = store;
        _library = library;
        _config = config;
        _logger = logger;
    }

    public string Name => "Refresh Plex TV channels and check streams";

    /// <summary>The task's key.</summary>
    public const string TaskKey = "PlexTvRefresh";

    public string Key => TaskKey;

    public string Description =>
        "Fetches the Plex TV channel list, checks that each channel is really streaming video, leaves out channels another tuner already has, then updates the guide.";

    public string Category => "Live TV";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        _registrar.Ensure();
        await _service.RefreshAsync(true, new Scaled(progress, 0, PlexService.ShareOfTask / 100), cancellationToken).ConfigureAwait(false);
        _registrar.Ensure();

        // Plex's guide is one request per channel per day, so it is cached: only days that are missing or older than
        // 12 hours are fetched, for the channels sent to Jellyfin.
        var fetched = await _guide.UpdateAsync(new Scaled(progress, PlexService.ShareOfTask, 1 - (PlexService.ShareOfTask / 100)), cancellationToken).ConfigureAwait(false);

        // Before Jellyfin's guide refresh, which would delete them one at a time.
        await EndedProgrammes.ClearAsync(_library, _config, LiveTvRegistrar.PlaylistPath, _logger, m => Activity.Add(ActivityKind.Refresh, m), cancellationToken).ConfigureAwait(false);

        // The refresh is only finished now, guide included.
        if (_store.GetRunInfo().LastRun is { } run)
        {
            run.Finished = DateTimeOffset.UtcNow;
            _store.SetRun(run);
        }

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
            TimeOfDayTicks = TimeSpan.FromHours(3).Ticks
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
