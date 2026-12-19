using Jellyfin.Plugin.PlexTV.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.PlexTV;

/// <summary>Plex's free live TV channels for Jellyfin, with stream health checks and a duplicate check.</summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    /// <summary>
    /// Where the plugin keeps its channel state and stream statistics: /var/lib/jellyfin/data/plextv on a normal
    /// Linux install. Jellyfin's own DataFolderPath is the plugin's install folder, whose name changes with every
    /// catalogue update (e.g. "Plex TV_1.0.0.12"), and Jellyfin deletes the old folder after an update, so state
    /// kept there was lost on every update.
    /// </summary>
    public string StateFolder => Path.Combine(ApplicationPaths.DataPath, "plextv");

    /// <summary>
    /// Path of a state file in <see cref="StateFolder"/>. The first time a file is asked for and isn't there yet,
    /// the newest copy from an old install folder (plugins/Jellyfin.Plugin.PlexTV, or any folder of this plugin
    /// with a version in its name) is copied across, so updating to this version keeps the channels.
    /// </summary>
    public string StateFile(string name)
    {
        var path = Path.Combine(StateFolder, name);
        if (File.Exists(path))
        {
            return path;
        }

        try
        {
            var candidates = new List<string> { DataFolderPath };
            if (Directory.Exists(ApplicationPaths.PluginsPath))
            {
                candidates.AddRange(Directory.EnumerateDirectories(ApplicationPaths.PluginsPath)
                    .Where(d =>
                    {
                        var n = Path.GetFileName(d);
                        return n.StartsWith("Jellyfin.Plugin.PlexTV", StringComparison.OrdinalIgnoreCase)
                               || n.StartsWith("Plex TV", StringComparison.OrdinalIgnoreCase);
                    }));
            }

            var newest = candidates.Distinct(StringComparer.Ordinal)
                .Select(d => Path.Combine(d, name))
                .Where(File.Exists)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (newest != null)
            {
                Directory.CreateDirectory(StateFolder);
                File.Copy(newest, path, false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nothing to bring across; the plugin starts empty and the next refresh fills it.
        }

        return path;
    }

    public override string Name => "Plex TV";

    public override Guid Id => Guid.Parse("0aaedbbe-a4fa-407d-b087-9eee7d54ffd6");

    public override string Description =>
        "Plex's free live TV channels and guide for Live TV, with stream health checks and a duplicate check.";

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = "PlexTV",
            DisplayName = "Plex TV",
            EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html",
            EnableInMainMenu = true,
            MenuSection = "server",
            MenuIcon = "live_tv"
        };
    }
}
