using Jellyfin.Plugin.Shared.Subtitles;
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
    private readonly ChannelStore _store;
    private readonly SubtitleStore _subtitles;
    private Dictionary<string, string>? _lineup;

    public LiveTvStartup(LiveTvRegistrar registrar, ITaskManager taskManager, PlexService service, ChannelStore store, SubtitleStore subtitles)
    {
        _registrar = registrar;
        _taskManager = taskManager;
        _service = service;
        _store = store;
        _subtitles = subtitles;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Activity.Add(ActivityKind.Info, "Plugin started");
        Upgrade();
        _registrar.Ensure();
        LiveSubtitles.ShareChannels("PlexTV", s => Addresses(s, _subtitles.Showable()), s => Addresses(s, _subtitles.Listed()));
        if (Plugin.Instance != null)
        {
            _lineup = PendingChanges.LineupSettings(Plugin.Instance.Configuration);
            Plugin.Instance.ConfigurationChanged += OnConfigurationChanged;
        }

        return Task.CompletedTask;
    }

    /// <summary>One-off changes to settings saved by older versions.</summary>
    private static void Upgrade()
    {
        if (Plugin.Instance is not { } plugin || plugin.Configuration.SettingsVersion >= 1)
        {
            return;
        }

        // The old normal setting went over Plex's limit about once a minute.
        var cfg = plugin.Configuration;
        if (cfg.ProviderRequestsPerMinute == 240)
        {
            cfg.ProviderRequestsPerMinute = 120;
        }

        cfg.SettingsVersion = 1;
        plugin.SaveConfiguration();
    }

    /// <summary>The stream addresses of some channels, for the CC badge in Now and Next.</summary>
    private string[] Addresses(string server, IReadOnlySet<string> keys)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg == null)
        {
            return Array.Empty<string>();
        }

        // The same address the playlist uses: the one in the settings, or else the one Jellyfin asks at.
        var configured = cfg.ServerBaseUrl?.Trim().TrimEnd('/');
        var baseUrl = string.IsNullOrEmpty(configured) ? server : configured;
        return _store.GetChannels().Where(c => keys.Contains(c.Key)).Select(c => PlaylistBuilder.StreamUrl(baseUrl, cfg, c)).ToArray();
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
