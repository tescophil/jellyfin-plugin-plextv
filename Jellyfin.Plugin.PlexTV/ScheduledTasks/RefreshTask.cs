using Jellyfin.Plugin.PlexTV.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.PlexTV.ScheduledTasks;

/// <summary>
/// Keeps the channel list and stream health fresh, and works out the duplicates. Runs at startup and every day at
/// 4am (an hour after the Pluto TV plugin's 3am run, so its check results are fresh), then starts the guide update.
/// </summary>
public class RefreshTask : IScheduledTask
{
    private readonly PlexService _service;
    private readonly LiveTvRegistrar _registrar;
    private readonly ITaskManager _taskManager;

    public RefreshTask(PlexService service, LiveTvRegistrar registrar, ITaskManager taskManager)
    {
        _service = service;
        _registrar = registrar;
        _taskManager = taskManager;
    }

    public string Name => "Refresh Plex TV channels and check streams";

    public string Key => "PlexTvRefresh";

    public string Description =>
        "Fetches the Plex TV channel list, checks that each channel is really streaming video and leaves out channels another tuner already has. Then updates the guide.";

    public string Category => "Live TV";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        _registrar.Ensure();
        await _service.RefreshAsync(true, progress, cancellationToken).ConfigureAwait(false);
        _registrar.Ensure();

        // The channel list may have changed: fetch any guide days that are now missing.
        _taskManager.QueueScheduledTask<GuideTask>();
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
}
