using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.PlexTV.Services;

/// <summary>
/// Adds the plugin to Live TV when Jellyfin starts, and again whenever its settings are saved.
/// </summary>
public class LiveTvStartup : IHostedService
{
    private readonly LiveTvRegistrar _registrar;
    private readonly PlexService _service;
    private readonly ITaskManager _taskManager;
    private Dictionary<string, string>? _lineup;

    public LiveTvStartup(LiveTvRegistrar registrar, ITaskManager taskManager, PlexService service)
    {
        _registrar = registrar;
        _taskManager = taskManager;
        _service = service;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Activity.Add(ActivityKind.Info, "Plugin started");
        _registrar.Ensure();
        if (Plugin.Instance != null)
        {
            _lineup = PendingChanges.LineupSettings(Plugin.Instance.Configuration);
            Plugin.Instance.ConfigurationChanged += OnConfigurationChanged;
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (Plugin.Instance != null)
        {
            Plugin.Instance.ConfigurationChanged -= OnConfigurationChanged;
        }

        return Task.CompletedTask;
    }

    private void OnConfigurationChanged(object? sender, MediaBrowser.Model.Plugins.BasePluginConfiguration e)
    {
        _registrar.Ensure();

        // A Lineup settings save that changes the channel list Jellyfin gets is listed as a pending change; it
        // reaches Jellyfin with its next guide refresh (no refresh is started here).
        if (e is Configuration.PluginConfiguration cfg)
        {
            _service.ShareDuplicateSettings(cfg);
            var lineup = PendingChanges.LineupSettings(cfg);
            var changes = _lineup == null ? new List<string>() : PendingChanges.Describe(_lineup, lineup);
            _lineup = lineup;
            if (changes.Count > 0)
            {
                Activity.Add(ActivityKind.Info, string.Join("; ", changes) + "; waiting for a guide refresh");
                PendingChanges.Add(changes.ToArray());
            }
        }
    }
}
