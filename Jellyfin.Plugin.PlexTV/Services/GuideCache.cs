using System.Globalization;
using System.Text.Json;
using Jellyfin.Plugin.PlexTV.Configuration;
using Jellyfin.Plugin.PlexTV.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PlexTV.Services;

/// <summary>
/// Plex's guide comes one request per channel per day (/grid), so it is kept here between runs and only days that
/// are missing or old are fetched again, one request at a time with a pause between them. Channels Plex has no guide
/// for (it answers 404) get placeholder entries instead.
/// </summary>
public class GuideCache
{
    private readonly PlexClient _client;
    private readonly ChannelStore _store;
    private readonly ILogger<GuideCache> _logger;
    /// <summary>A day's guide that is older than this is fetched again, so the daily refresh always gets fresh data.</summary>
    private static readonly TimeSpan RefetchAfter = TimeSpan.FromHours(12);

    private readonly object _lock = new();
    private readonly SemaphoreSlim _run = new(1, 1);
    private Dictionary<string, Day> _days = new(StringComparer.Ordinal);
    private bool _loaded;

    public GuideCache(PlexClient client, ChannelStore store, ILogger<GuideCache> logger)
    {
        _client = client;
        _store = store;
        _logger = logger;
    }

    /// <summary>One channel's guide for one UTC day.</summary>
    public class Day
    {
        public DateTimeOffset Fetched { get; set; }

        /// <summary>"ok", "notfound" (Plex has no guide: placeholders) or "failed" (kept old data if there was any).</summary>
        public string Status { get; set; } = "ok";

        public string? Error { get; set; }

        public List<PlexProgramme> Programmes { get; set; } = new();
    }

    public bool IsRunning => _run.CurrentCount == 0;

    public double Progress { get; private set; }

    /// <summary>Summary of the last update, for the settings page.</summary>
    public string? LastNote { get; private set; }

    public DateTimeOffset? LastUpdate { get; private set; }

    private static string Id(string gridKey, DateOnly day) => gridKey + "|" + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string FilePath => Plugin.Instance!.StateFile("guide.json");

    private void EnsureLoaded()
    {
        lock (_lock)
        {
            if (_loaded)
            {
                return;
            }

            _loaded = true;
            try
            {
                if (File.Exists(FilePath))
                {
                    _days = JsonSerializer.Deserialize<Dictionary<string, Day>>(File.ReadAllText(FilePath))
                            ?? new Dictionary<string, Day>(StringComparer.Ordinal);
                    _days = new Dictionary<string, Day>(_days, StringComparer.Ordinal);
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                _logger.LogWarning(ex, "Could not read the saved Plex guide; starting empty");
            }
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Plugin.Instance!.StateFolder);
            string json;
            lock (_lock)
            {
                json = JsonSerializer.Serialize(_days);
            }

            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, FilePath, true);
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Could not save the Plex guide");
        }
    }

    /// <summary>Hours of guide from now, as set.</summary>
    public static int Hours(PluginConfiguration cfg) => Math.Clamp(cfg.GuideHours, 1, 168);

    /// <summary>The UTC days the guide covers: today up to the day that holds the end of the set hours.</summary>
    public static List<DateOnly> Days(PluginConfiguration cfg)
    {
        var now = DateTime.UtcNow;
        var today = DateOnly.FromDateTime(now);
        var last = DateOnly.FromDateTime(now.AddHours(Hours(cfg)));
        return Enumerable.Range(0, last.DayNumber - today.DayNumber + 1).Select(today.AddDays).ToList();
    }

    /// <summary>
    /// Fetches the days that are missing or older than 12 hours, for the channels sent to Jellyfin. Returns
    /// how many requests were made.
    /// </summary>
    public async Task<int> UpdateAsync(IProgress<double>? progress, CancellationToken ct)
    {
        if (!await _run.WaitAsync(0, ct).ConfigureAwait(false))
        {
            _logger.LogInformation("Plex guide update already running; skipping");
            return 0;
        }

        try
        {
            EnsureLoaded();
            var cfg = Plugin.Instance!.Configuration;
            var channels = _store.GetVisible(cfg).Select(v => v.Channel).ToList();
            var days = Days(cfg);
            var now = DateTimeOffset.UtcNow;

            var todo = new List<(PlexChannel Channel, DateOnly Day)>();
            lock (_lock)
            {
                foreach (var ch in channels)
                {
                    foreach (var day in days)
                    {
                        if (!_days.TryGetValue(Id(ch.GridKey, day), out var d)
                            || now - d.Fetched > (d.Status == "failed" ? TimeSpan.FromHours(1) : d.Status == "notfound" ? TimeSpan.FromHours(24) : RefetchAfter))
                        {
                            todo.Add((ch, day));
                        }
                    }
                }

                // Keep yesterday's (it covers the hours just after midnight) and drop anything older.
                var oldest = days[0].AddDays(-1);
                foreach (var stale in _days.Keys.Where(k => DateOnly.TryParseExact(k[(k.IndexOf('|') + 1)..], "yyyy-MM-dd", out var d) && d < oldest).ToList())
                {
                    _days.Remove(stale);
                }
            }

            Activity.Add(ActivityKind.Refresh, $"Guide update: {todo.Count} channel-days to fetch for {channels.Count} channels (next {Hours(cfg)} hours, {days.Count} UTC days)");
            var delay = TimeSpan.FromMilliseconds(Math.Clamp(cfg.GuideRequestDelayMs, 0, 10000));
            int ok = 0, missing = 0, failed = 0, done = 0;
            foreach (var (ch, day) in todo)
            {
                ct.ThrowIfCancellationRequested();
                var (status, programmes, error) = await _client.FetchGridAsync(ch.GridKey, day, ct).ConfigureAwait(false);
                lock (_lock)
                {
                    var id = Id(ch.GridKey, day);
                    switch (status)
                    {
                        case PlexClient.GridStatus.Ok:
                            _days[id] = new Day { Fetched = DateTimeOffset.UtcNow, Status = "ok", Programmes = programmes };
                            ok++;
                            break;
                        case PlexClient.GridStatus.NotFound:
                            _days[id] = new Day { Fetched = DateTimeOffset.UtcNow, Status = "notfound", Error = error };
                            missing++;
                            break;
                        default:
                            // Keep what we had; try again in an hour.
                            var old = _days.TryGetValue(id, out var o) ? o.Programmes : new List<PlexProgramme>();
                            _days[id] = new Day { Fetched = DateTimeOffset.UtcNow, Status = "failed", Error = error, Programmes = old };
                            failed++;
                            break;
                    }
                }

                done++;
                Progress = 100.0 * done / todo.Count;
                progress?.Report(Progress);
                if (done % 50 == 0)
                {
                    Save();
                }

                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
            }

            Save();
            LastUpdate = DateTimeOffset.UtcNow;
            LastNote = todo.Count == 0
                ? "Guide up to date; nothing to fetch."
                : $"Fetched {todo.Count} channel-days: {ok} with programmes, {missing} with no Plex guide (placeholders), {failed} failed.";
            _logger.LogInformation("Plex guide update: {Note}", LastNote);
            Activity.Add(failed > todo.Count / 2 && todo.Count > 4 ? ActivityKind.Warning : ActivityKind.Refresh, "Guide update: " + LastNote);
            return todo.Count;
        }
        finally
        {
            Progress = 0;
            _run.Release();
        }
    }

    /// <summary>
    /// Plex's own programmes (no placeholders) for a channel today and tomorrow (UTC), for the duplicate check. A channel
    /// left out as a duplicate isn't in the normal guide update, so days that are missing or old are fetched here.
    /// </summary>
    public async Task<List<PlexProgramme>> ForComparingAsync(PlexChannel channel, PluginConfiguration cfg, CancellationToken ct)
    {
        EnsureLoaded();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var all = new List<PlexProgramme>();
        foreach (var day in new[] { today, today.AddDays(1) })
        {
            var id = Id(channel.GridKey, day);
            Day? have;
            lock (_lock)
            {
                _days.TryGetValue(id, out have);
            }

            if (have == null || DateTimeOffset.UtcNow - have.Fetched > RefetchAfter)
            {
                var (status, programmes, error) = await _client.FetchGridAsync(channel.GridKey, day, ct).ConfigureAwait(false);
                if (status == PlexClient.GridStatus.Ok || (status == PlexClient.GridStatus.NotFound && have == null))
                {
                    have = new Day { Fetched = DateTimeOffset.UtcNow, Status = status == PlexClient.GridStatus.Ok ? "ok" : "notfound", Error = error, Programmes = programmes };
                    lock (_lock)
                    {
                        _days[id] = have;
                    }
                }

                await Task.Delay(Math.Clamp(cfg.GuideRequestDelayMs, 0, 10000), ct).ConfigureAwait(false);
            }

            all.AddRange(have?.Programmes ?? new List<PlexProgramme>());
        }

        return all.Where(p => !p.Placeholder).GroupBy(p => p.Start).Select(g => g.First()).OrderBy(p => p.Start).ToList();
    }

    /// <summary>
    /// The programmes for a channel from the start of today (UTC) to the end of the set hours, sorted with overlaps
    /// trimmed. Days with no guide from Plex are filled with placeholder entries named after the channel.
    /// </summary>
    public List<PlexProgramme> ProgrammesFor(PlexChannel channel, PluginConfiguration cfg)
    {
        EnsureLoaded();
        var days = Days(cfg);
        var all = new List<PlexProgramme>();
        var empty = new List<DateOnly>();
        lock (_lock)
        {
            foreach (var day in days.Prepend(days[0].AddDays(-1)))
            {
                if (_days.TryGetValue(Id(channel.GridKey, day), out var d) && d.Programmes.Count > 0)
                {
                    all.AddRange(d.Programmes);
                }
                else if (day >= days[0])
                {
                    empty.Add(day);
                }
            }
        }

        var from = new DateTimeOffset(days[0].ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var to = DateTimeOffset.UtcNow.AddHours(Hours(cfg));
        var sorted = all
            .Where(p => p.Stop > from.AddHours(-6) && p.Start < to)
            .GroupBy(p => p.Start).Select(g => g.First())
            .OrderBy(p => p.Start)
            .Select(Copy)
            .ToList();

        // Trim overlaps so Jellyfin doesn't drop entries.
        var result = new List<PlexProgramme>(sorted.Count);
        foreach (var p in sorted)
        {
            if (result.Count > 0 && result[^1].Stop > p.Start)
            {
                if (p.Stop <= result[^1].Stop)
                {
                    continue;
                }

                result[^1].Stop = p.Start;
            }

            result.Add(p);
        }

        // Fill each day without programmes, and any gap of an hour or more, with placeholders.
        var block = TimeSpan.FromMinutes(Math.Clamp(cfg.PlaceholderMinutes, 15, 360));
        var filled = new List<PlexProgramme>();
        foreach (var day in empty)
        {
            var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var end = start.AddDays(1) < to ? start.AddDays(1) : to;
            filled.AddRange(Placeholders(channel, start, end, block, result));
        }

        for (var i = 0; i + 1 < result.Count; i++)
        {
            if (result[i + 1].Start - result[i].Stop >= TimeSpan.FromHours(1))
            {
                filled.AddRange(Placeholders(channel, result[i].Stop, result[i + 1].Start, block, result));
            }
        }

        if (filled.Count == 0)
        {
            return result;
        }

        return result.Concat(filled).OrderBy(p => p.Start).ToList();
    }

    private static PlexProgramme Copy(PlexProgramme p) => new()
    {
        Start = p.Start, Stop = p.Stop, Title = p.Title, SubTitle = p.SubTitle, Description = p.Description,
        Season = p.Season, Episode = p.Episode, Year = p.Year, Icon = p.Icon, Category = p.Category, Genres = p.Genres,
        Rating = p.Rating, IsMovie = p.IsMovie, Placeholder = p.Placeholder
    };

    private static IEnumerable<PlexProgramme> Placeholders(
        PlexChannel channel, DateTimeOffset from, DateTimeOffset to, TimeSpan block, List<PlexProgramme> real)
    {
        var t = from;
        while (t < to)
        {
            // Align to the block grid (on the hour for 60-minute blocks).
            var next = new DateTimeOffset((t.UtcTicks / block.Ticks + 1) * block.Ticks, TimeSpan.Zero);
            if (next > to)
            {
                next = to;
            }

            var start = t;
            var stop = next;
            if (!real.Any(p => p.Start < stop && p.Stop > start))
            {
                yield return new PlexProgramme
                {
                    Start = start,
                    Stop = stop,
                    Title = channel.Name,
                    Description = string.IsNullOrWhiteSpace(channel.Summary)
                        ? "Plex has no guide for this channel."
                        : channel.Summary + " (Plex has no guide for this channel.)",
                    Category = channel.Group,
                    Placeholder = true
                };
            }

            t = next;
        }
    }

    /// <summary>For the settings page: channel-days cached, and how many had no Plex guide.</summary>
    public (int Days, int NotFound, int Failed) Stats()
    {
        EnsureLoaded();
        lock (_lock)
        {
            return (_days.Count, _days.Values.Count(d => d.Status == "notfound"), _days.Values.Count(d => d.Status == "failed"));
        }
    }

    /// <summary>Keys of channels whose guide for today is missing at Plex (404).</summary>
    public HashSet<string> NoGuideToday()
    {
        EnsureLoaded();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        lock (_lock)
        {
            return _days.Where(kv => kv.Value.Status == "notfound" && kv.Key.EndsWith("|" + today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), StringComparison.Ordinal))
                .Select(kv => kv.Key[..kv.Key.IndexOf('|')])
                .ToHashSet(StringComparer.Ordinal);
        }
    }
}
