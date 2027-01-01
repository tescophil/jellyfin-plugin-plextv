using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.PlexTV.Configuration;

/// <summary>Built-in data sources. A blank setting in the plugin configuration means "use these".</summary>
public static class PlexDefaults
{
    /// <summary>Gives an anonymous (signed-out) user token, which is what the free live channels need.</summary>
    public const string TokenUrl = "https://clients.plex.tv/api/v2/users/anonymous";

    /// <summary>The live TV provider: channel list, guide grid and streams. The lineup follows the server's IP address.</summary>
    public const string ProviderUrl = "https://epg.provider.plex.tv";

    /// <summary>
    /// Countries Plex has its own lineup for, each with an IP address located there (sent as X-Forwarded-For).
    /// Checked against Plex in December 2026; addresses may stop working over time.
    /// </summary>
    public const string KnownRegions =
        "us,45.50.96.71\nuk,81.2.69.142\nca,24.48.0.1\nau,1.120.0.1\nie,86.40.0.1\nde,81.169.145.1\nat,62.178.0.1\nch,85.1.0.1\n"
        + "fr,90.84.0.1\nes,88.0.0.1\nit,79.0.0.1\nmx,189.203.0.1\nbr,200.147.0.1\nar,190.210.0.1\nco,181.48.0.1\npe,190.40.0.1\nin,49.36.0.1";

    public const string UserAgent =
        "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/145.0.0.0 Safari/537.36";
}

/// <summary>The channel numbering schemes.</summary>
public static class ChannelNumberings
{
    /// <summary>Plex's own channel numbers (most Plex channels have none).</summary>
    public const string Plex = "Plex";

    /// <summary>1, 2, 3... over the published channels, in alphabetical order.</summary>
    public const string Sequential = "Sequential";
}

public class PluginConfiguration : BasePluginConfiguration
{
    public PluginConfiguration()
    {
        ClientId = "jellyfin-plextv-" + Guid.NewGuid().ToString("N");
        AccessKey = Guid.NewGuid().ToString("N");
    }

    /// <summary>Client identifier sent to Plex (X-Plex-Client-Identifier); it ties the anonymous token to this server.</summary>
    public string ClientId { get; set; }

    /// <summary>Secret appended to the playlist/guide/stream URLs so only your server can use them.</summary>
    public string AccessKey { get; set; }

    /// <summary>
    /// One region per line (or separated by ';'): "code" or "code,ip". "local" (or no ip) uses the server's own
    /// address. For another country give an IP address located there. Channels of these regions are included by default.
    /// </summary>
    public string Regions { get; set; } = "local";

    /// <summary>Also list the channels of every known region (as "Available"), not just your own.</summary>
    public bool FetchAllRegions { get; set; } = true;

    /// <summary>Known regions to list, one <c>code,ip</c> per line. Blank = built-in list.</summary>
    public string KnownRegions { get; set; } = string.Empty;

    /// <summary>Optional base URL Jellyfin should use to reach this plugin, e.g. http://127.0.0.1:8096.</summary>
    public string ServerBaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// "Copy" passes the picture through untouched (no CPU cost); "720p" or "1080p" re-encode every piece to that one
    /// size, for servers whose own transcoding jams when the picture size changes.
    /// </summary>
    public string VideoMode { get; set; } = "Copy";

    /// <summary>Stop Jellyfin re-encoding a channel for a player when the server can't do it in real time, and show a message.</summary>
    public bool StopHeavyTranscodes { get; set; } = true;

    /// <summary>Save the subtitles of channels that have them as an .srt file next to each recording.</summary>
    public bool SaveRecordingSubtitles { get; set; } = true;

    /// <summary>After each guide update, clear Jellyfin's saved guide and run its Refresh Guide task.</summary>
    public bool RefreshJellyfinGuide { get; set; } = true;

    /// <summary>Troubleshooting: save the stream pieces of each tuned channel to Jellyfin's cache folder.</summary>
    public bool CaptureStreams { get; set; }

    /// <summary>Send channel numbers to Jellyfin. Off: Jellyfin lists the channels by name.</summary>
    public bool ShowChannelNumbers { get; set; }

    /// <summary>"Plex" (Plex's own channel numbers) or "Sequential" (1, 2, 3... in alphabetical order).</summary>
    public string ChannelNumbering { get; set; } = ChannelNumberings.Sequential;

    /// <summary>Added to every number the numbering scheme gives (not to numbers set by hand).</summary>
    public int ChannelNumberOffset { get; set; }

    /// <summary>Numbers set by hand in the Channels tab, one <c>channelKey=number</c> each. They replace the scheme's.</summary>
    public string[] ChannelNumberOverrides { get; set; } = Array.Empty<string>();

    /// <summary>Channel list changes made in the Channels tab that Jellyfin hasn't picked up yet: they wait for its next guide refresh.</summary>
    public string[] PendingChannelChanges { get; set; } = Array.Empty<string>();

    // ---- Data sources (blank = built-in default, see PlexDefaults) ----

    /// <summary>Anonymous token endpoint.</summary>
    public string TokenUrl { get; set; } = string.Empty;

    /// <summary>Live TV provider base address (channels, guide grid, streams).</summary>
    public string ProviderUrl { get; set; } = string.Empty;

    /// <summary>User-Agent sent to Plex and its stream servers.</summary>
    public string UserAgent { get; set; } = string.Empty;

    /// <summary>Most requests a minute the plugin makes to Plex's provider for guide days and stream checks (Plex allows about 500).</summary>
    public int ProviderRequestsPerMinute { get; set; } = 120;

    /// <summary>Which one-off changes have been made to these settings.</summary>
    public int SettingsVersion { get; set; }

    /// <summary>Hours an anonymous token is used before a new one is fetched.</summary>
    public int TokenHours { get; set; } = 6;

    /// <summary>
    /// Manual group overrides, one per line: <c>regex =&gt; Group name</c>. The regex is matched against the
    /// channel name; the first matching line wins. Example: <c>(?i)^(Mayday|Wildest) =&gt; Documentaries</c>.
    /// </summary>
    public string CategoryRules { get; set; } = string.Empty;

    /// <summary>Regex; channels whose group matches are dropped.</summary>
    public string ExcludeGroups { get; set; } = string.Empty;

    /// <summary>Regex; channels whose name matches are dropped.</summary>
    public string ExcludeChannels { get; set; } = string.Empty;

    // ---- Guide ----

    /// <summary>
    /// Hours of guide from now. Plex's guide is one request per channel per UTC day, so the plugin fetches every UTC
    /// day these hours touch.
    /// </summary>
    public int GuideHours { get; set; } = 28;

    /// <summary>Extra pause after each guide request, in milliseconds, on top of the overall request pacing.</summary>
    public int GuideRequestDelayMs { get; set; } = 250;

    /// <summary>Length of each placeholder entry for channels Plex has no guide for, in minutes.</summary>
    public int PlaceholderMinutes { get; set; } = 60;

    /// <summary>
    /// Put each programme's picture in the guide. Jellyfin downloads and stores every programme picture on each
    /// Refresh Guide, which is most of that task's time on a small server.
    /// Off by default: programmes then show their channel's logo (see ChannelLogos).
    /// </summary>
    public bool GuideProgrammePictures { get; set; }

    // ---- Stream checks ----

    public bool HealthChecksEnabled { get; set; } = true;

    /// <summary>Experimental: also run Jellyfin's ffmpeg on each stream. The built-in video check does not need it.</summary>
    public bool DeepCheckWithFfmpeg { get; set; }

    /// <summary>Save the details Jellyfin needs of each checked channel, so that opening it the first time is fast too.</summary>
    public bool SaveDetailsAhead { get; set; } = true;

    /// <summary>Treat a "finished" (VOD) playlist on a live channel as a failure.</summary>
    public bool TreatEndlistAsFailure { get; set; } = true;

    /// <summary>Consecutive failed checks before a channel is hidden.</summary>
    public int FailureThreshold { get; set; } = 2;

    public bool ExcludeFailingChannels { get; set; } = true;

    public int CheckConcurrency { get; set; } = 3;

    // ---- Duplicate check (shared with the BBC and Pluto TV plugins) ----

    /// <summary>Leave out channels another tuner in Jellyfin already has.</summary>
    public bool DuplicateCheck { get; set; } = true;

    /// <summary>Sources, highest priority first, one per line ("*" = every other tuner).</summary>
    public string DuplicatePriority { get; set; } = Jellyfin.Plugin.Shared.LiveTvDedupe.DedupeSettings.DefaultPriority;

    /// <summary>Only skip when the higher-priority copy works.</summary>
    public bool DuplicateRequireWorking { get; set; } = true;

    /// <summary>"Strict" or "Loose" name matching.</summary>
    public string DuplicateMatching { get; set; } = "Strict";

    /// <summary>Also match similar names when they show the same programmes.</summary>
    public bool DuplicateCompareSchedules { get; set; } = true;

    /// <summary>Channel names never skipped, one per line.</summary>
    public string DuplicateAlwaysKeep { get; set; } = string.Empty;

    /// <summary>Channel names always skipped, one per line.</summary>
    public string DuplicateAlwaysSkip { get; set; } = string.Empty;

    /// <summary>Ids of the tuner and guide entries the plugin adds to Live TV, so it can update its own entries instead of duplicating them.</summary>
    public string RegisteredTunerId { get; set; } = string.Empty;

    public string RegisteredListingId { get; set; } = string.Empty;
}
