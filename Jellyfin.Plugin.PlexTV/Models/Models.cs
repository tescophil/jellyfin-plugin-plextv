namespace Jellyfin.Plugin.PlexTV.Models;

/// <summary>A lineup to fetch: a code of your choice, and an IP address in that country (none = this server's own).</summary>
public record RegionSpec(string Code, string? Ip);

public class PlexProgramme
{
    public DateTimeOffset Start { get; set; }
    public DateTimeOffset Stop { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? SubTitle { get; set; }
    public string? Description { get; set; }
    public int? Season { get; set; }
    public int? Episode { get; set; }
    public int? Year { get; set; }
    public string? Icon { get; set; }
    public string? Category { get; set; }

    /// <summary>All of Plex's genres for it; <see cref="Category"/> is the first.</summary>
    public List<string> Genres { get; set; } = new();
    public string? Rating { get; set; }

    /// <summary>True for items Plex calls "movie": films, but also one-offs that aren't, such as matches.</summary>
    public bool IsMovie { get; set; }

    /// <summary>A made-up entry for a channel Plex has no guide for.</summary>
    public bool Placeholder { get; set; }
}

public class PlexChannel
{
    /// <summary>Stable key: Plex's grid key (one per channel).</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Plex's channel id ("{part}-{gridKey}").</summary>
    public string PlexId { get; set; } = string.Empty;

    /// <summary>Key of the channel's grid (guide), for /grid?channelGridKey=.</summary>
    public string GridKey { get; set; } = string.Empty;

    /// <summary>Path of the stream on epg.provider.plex.tv, e.g. /library/parts/{id}.m3u8.</summary>
    public string PartKey { get; set; } = string.Empty;

    public string Slug { get; set; } = string.Empty;

    public string? CallSign { get; set; }

    /// <summary>Code of the region (from the Regions settings) whose lineup listed this channel first: "local", "uk"...</summary>
    public string Region { get; set; } = string.Empty;

    /// <summary>Country of that lineup as Plex names it ("GB", "US"...), from the lineup's title. Empty for Plex's international lineup.</summary>
    public string Country { get; set; } = string.Empty;

    /// <summary>What to show for the region: Plex's country ("GB"), else the region code in capitals.</summary>
    public string RegionLabel() => string.IsNullOrEmpty(Country) ? Region.ToUpperInvariant() : Country;

    public string Name { get; set; } = string.Empty;

    /// <summary>Plex's virtual channel number when it gives one (it is usually 0).</summary>
    public int Number { get; set; }

    public string Group { get; set; } = "Plex TV";

    public string? Logo { get; set; }

    public bool HasLogo => !string.IsNullOrWhiteSpace(Logo);

    public string? Summary { get; set; }

    public bool IsHd { get; set; }
}

public class ChannelHealth
{
    public bool Healthy { get; set; } = true;
    public int ConsecutiveFailures { get; set; }
    public DateTimeOffset? LastChecked { get; set; }
    public DateTimeOffset? LastOk { get; set; }
    public string? LastError { get; set; }

    /// <summary>Result of the most recent check, even when a run's verdicts were not applied.</summary>
    public bool? LastAttemptOk { get; set; }

    public string? LastAttemptError { get; set; }
}

/// <summary>A channel the duplicate check left out, and why.</summary>
public class SkippedChannel
{
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string MatchedBy { get; set; } = string.Empty;
    public string? OtherName { get; set; }
    public string? OtherSource { get; set; }
    public string Reason { get; set; } = string.Empty;
}

public class RunSummary
{
    public DateTimeOffset? Started { get; set; }
    public DateTimeOffset? Finished { get; set; }
    public int Channels { get; set; }
    public int Checked { get; set; }
    public int Failed { get; set; }
    public bool HealthResultsApplied { get; set; }
    public string? Note { get; set; }

    /// <summary>What the duplicate check found: the other sources, and any problem reading them.</summary>
    public List<string> DuplicateNotes { get; set; } = new();

    /// <summary>Channels that matched a higher-priority copy but were kept because that copy did not work.</summary>
    public List<string> DuplicatesKept { get; set; } = new();

    /// <summary>Most common failure reasons in the last check run, with how many channels hit each.</summary>
    public Dictionary<string, int> TopErrors { get; set; } = new();

    /// <summary>Raw playlist/segment details (tokens removed) from a few failing channels, for diagnosis.</summary>
    public List<string> Samples { get; set; } = new();
}

public class StoredState
{
    /// <summary>2 from v1.1.0, when channels gained a region code and a country.</summary>
    public int Version { get; set; }

    public List<PlexChannel> Channels { get; set; } = new();
    public Dictionary<string, ChannelHealth> Health { get; set; } = new();
    public DateTimeOffset? LastRefresh { get; set; }
    public RunSummary? LastRun { get; set; }

    /// <summary>Per-channel include (true) / exclude (false) choices made in the settings table.</summary>
    public Dictionary<string, bool> Selections { get; set; } = new();

    /// <summary>Channels the duplicate check leaves out of the playlist and guide, by key.</summary>
    public Dictionary<string, SkippedChannel> Skipped { get; set; } = new();
}
