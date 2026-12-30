using System.Collections.Concurrent;
using System.Text;
using Jellyfin.Plugin.PlexTV.Configuration;
using Jellyfin.Plugin.PlexTV.Models;
using Jellyfin.Plugin.Shared.LiveTvDedupe;
using Jellyfin.Plugin.Shared.Subtitles;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PlexTV.Services;

/// <summary>
/// Orchestrates a channel refresh: fetch Plex's lineup, check that each channel really streams, then work out which
/// channels another tuner in Jellyfin already has (the shared duplicate check). The refresh task then updates the
/// guide through <see cref="GuideCache"/>, which caches it because it is one request per channel per day.
/// </summary>
public class PlexService
{
    /// <summary>This plugin's name in the duplicate-check priority list.</summary>
    public const string DedupeName = "Plex";

    private readonly PlexClient _client;
    private readonly ChannelStore _store;
    private readonly SubtitleStore _subtitles;
    private readonly HealthChecker _checker;
    private readonly StreamRemuxer _remuxer;
    private readonly FirstOpen _firstOpen;
    private readonly ChannelDedupe _dedupe;
    private readonly GuideCache _guide;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<PlexService> _logger;
    private readonly SemaphoreSlim _run = new(1, 1);
    private int _rechecking;
    private int _detailsSaved;
    private ConcurrentQueue<string> _detailsFailed = new();

    public PlexService(
        PlexClient client,
        ChannelStore store,
        HealthChecker checker,
        StreamRemuxer remuxer,
        FirstOpen firstOpen,
        SubtitleStore subtitles,
        GuideCache guide,
        IServerConfigurationManager config,
        IApplicationPaths paths,
        IServiceProvider services,
        IHttpClientFactory httpFactory,
        ILogger<PlexService> logger)
    {
        _client = client;
        _store = store;
        _checker = checker;
        _remuxer = remuxer;
        _firstOpen = firstOpen;
        _subtitles = subtitles;
        _guide = guide;
        _logger = logger;
        _httpFactory = httpFactory;
        _dedupe = new ChannelDedupe(DedupeName, config, paths, services, httpFactory, logger);
    }

    public bool IsRunning => _run.CurrentCount == 0;

    /// <summary>0-100 while a refresh runs.</summary>
    public double Progress { get; private set; }

    /// <summary>The part of the scheduled task, in percent, that this refresh takes. The guide download is the rest.</summary>
    public const double ShareOfTask = 70;

    /// <summary>Short description of the current step.</summary>
    public string Phase { get; private set; } = string.Empty;

    private sealed class Tee : IProgress<double>
    {
        private readonly PlexService _owner;
        private readonly IProgress<double>? _inner;

        public Tee(PlexService owner, IProgress<double>? inner)
        {
            _owner = owner;
            _inner = inner;
        }

        public void Report(double value)
        {
            _owner.Progress = value;
            _inner?.Report(value);
        }
    }

    /// <summary>First-use helper so the playlist is never empty just because no scheduled run has happened yet.</summary>
    public async Task EnsureChannelsAsync(CancellationToken ct)
    {
        if (_store.GetChannels().Count == 0)
        {
            await RefreshAsync(false, null, ct).ConfigureAwait(false);
        }
    }

    public async Task RefreshAsync(bool runHealthChecks, IProgress<double>? progress, CancellationToken ct)
    {
        if (!await _run.WaitAsync(0, ct).ConfigureAwait(false))
        {
            _logger.LogInformation("Plex TV refresh already running; skipping");
            return;
        }

        try
        {
            Activity.Add(ActivityKind.Refresh, runHealthChecks ? "Refresh started: fetching channels and checking streams" : "Refresh started: fetching channels");
            progress = new Tee(this, progress);
            progress.Report(0);
            Phase = "Fetching channels";
            var cfg = Plugin.Instance!.Configuration;
            var run = new RunSummary { Started = DateTimeOffset.UtcNow };

            // Your regions first, then (with All regions on) every known region. A channel listed in more than one
            // lineup is the same Plex channel (same guide key), so it is kept once, under the first region listing it.
            var regions = ChannelStore.AllRegions(cfg);
            var fetched = new List<PlexChannel>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            var okRegions = new HashSet<string>(StringComparer.Ordinal);
            var lineups = new List<string>();
            var own = ChannelStore.ParseRegions(cfg.Regions).Select(r => r.Code).ToHashSet(StringComparer.Ordinal);
            var countries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var regionIndex = 0;
            foreach (var region in regions)
            {
                Phase = regions.Count > 1 ? $"Fetching channels ({region.Code})" : "Fetching channels";
                progress.Report(5.0 * regionIndex++ / regions.Count);

                // "local" is this server's own country, which is one of the known regions too: don't fetch the same list again.
                if (!own.Contains(region.Code) && countries.Contains(ChannelStore.CountryOf(region.Code)))
                {
                    okRegions.Add(region.Code);
                    continue;
                }

                try
                {
                    var (list, lineup) = await _client.FetchChannelsAsync(region, ct).ConfigureAwait(false);
                    fetched.AddRange(list.Where(c => keys.Add(c.Key)));
                    okRegions.Add(region.Code);
                    if (own.Contains(region.Code) && list.Count > 0)
                    {
                        countries.Add(list[0].Country);
                    }

                    lineups.Add($"{region.Code}: {lineup} ({list.Count})");
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Could not fetch the Plex channel list for region {Region}", region.Code);
                    Activity.Add(ActivityKind.Error, $"Could not fetch the Plex channel list for region {region.Code}: {ex.Message}");
                    var failLine = $"Region '{region.Code}' failed: {ex.Message}";
                    run.Note = run.Note == null ? failLine : run.Note + "; " + failLine;
                }
            }

            // Keep the previous list for any region that failed, so a blip does not empty the lineup.
            var configured = regions.Select(r => r.Code).ToHashSet(StringComparer.Ordinal);
            fetched.AddRange(_store.GetChannels().Where(c =>
                configured.Contains(c.Region) && !okRegions.Contains(c.Region) && keys.Add(c.Key)));
            Activity.Add(ActivityKind.Refresh, "Lineups: " + string.Join("; ", lineups));

            if (fetched.Count == 0)
            {
                run.Finished = DateTimeOffset.UtcNow;
                run.Note ??= "Plex returned no channels.";
                _store.SetRun(run);
                return;
            }

            _store.ReplaceChannels(fetched);
            run.Channels = fetched.Count;
            progress.Report(5);

            var included = _store.GetViews(cfg).Where(v => v.Included).Select(v => v.Channel).ToList();

            // Saved once and reused: programmes show their channel's logo when programme pictures are off.
            Phase = "Saving channel logos";
            try
            {
                var http = _httpFactory.CreateClient(MediaBrowser.Common.Net.NamedClient.Default);
                await ChannelLogos.SyncAsync(fetched, http, _logger, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not save channel logos");
            }

            if (runHealthChecks && cfg.HealthChecksEnabled && included.Count > 0)
            {
                Phase = "Checking streams";
                await RunHealthChecksAsync(included, run, progress, ct).ConfigureAwait(false);
            }

            Phase = "Looking for channels other tuners already have";
            progress.Report(92);
            await RunDuplicateCheckAsync(included, cfg, run, false, ct).ConfigureAwait(false);

            run.Finished = DateTimeOffset.UtcNow;
            _store.SetRun(run);
            progress.Report(100);
            _logger.LogInformation(
                "Plex TV refresh done: {Channels} channels, {Checked} checked, {Failed} failing",
                run.Channels, run.Checked, run.Failed);
            foreach (var (problem, count) in run.TopErrors ?? new Dictionary<string, int>())
            {
                Activity.Add(ActivityKind.Warning, $"Most common problem: {problem} ({count} channel{(count == 1 ? string.Empty : "s")})");
            }

            Activity.Add(ActivityKind.Refresh, $"Refresh finished: {run.Channels} channels, {run.Checked} checked, {run.Failed} failing, {_store.GetSkipped().Count} left out as duplicates");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogInformation("Plex TV refresh cancelled before it finished");
            Activity.Add(ActivityKind.Warning, "Refresh cancelled before it finished");
            throw;
        }
        catch (Exception ex)
        {
            // Never stop without a word: say so in the plugin's log and on the Channels tab.
            var step = string.IsNullOrEmpty(Phase) ? string.Empty : $" while {char.ToLowerInvariant(Phase[0])}{Phase[1..]}";
            _logger.LogError(ex, "Plex TV refresh stopped{Step}", step);
            Activity.Add(ActivityKind.Error, $"Refresh stopped{step}: {ex.Message}");
            var last = _store.GetRunInfo().LastRun ?? new RunSummary();
            last.Note = $"The last refresh stopped at {DateTime.Now:HH:mm}{step}: {ex.Message}";
            _store.SetRun(last);
            throw;
        }
        finally
        {
            Phase = string.Empty;
            _run.Release();
        }
    }

    /// <summary>
    /// Runs only the duplicate check, for Jellyfin's request for the channel list, so changes in the other plugins since
    /// the last refresh count. When it takes longer than a moment it carries on in the background and Jellyfin gets the
    /// last result. Does nothing during a refresh, which ends with a check of its own.
    /// </summary>
    public async Task RecheckDuplicatesAsync(CancellationToken ct)
    {
        // Reading the other tuners' channels can make Jellyfin ask for this plugin's list again; that nested request
        // must not wait for this check.
        if (IsRunning || Interlocked.CompareExchange(ref _rechecking, 1, 0) != 0)
        {
            return;
        }

        var check = Task.Run(async () =>
        {
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                var cfg = Plugin.Instance!.Configuration;
                var included = _store.GetViews(cfg).Where(v => v.Included).Select(v => v.Channel).ToList();
                var run = _store.GetRunInfo().LastRun;
                if (run == null || included.Count == 0)
                {
                    return;
                }

                await RunDuplicateCheckAsync(included, cfg, run, true, limit.Token).ConfigureAwait(false);
                if (!IsRunning)
                {
                    _store.SetRun(run);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Duplicate check failed; keeping the previous result");
            }
            finally
            {
                Interlocked.Exchange(ref _rechecking, 0);
            }
        });
        try
        {
            await check.WaitAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Activity.Add(ActivityKind.Info, "The duplicate check is taking a while, so Jellyfin got the channel list from the last check");
        }
    }

    /// <summary>Tells the other plugins about changed duplicate settings, so they needn't wait for the next refresh.</summary>
    public void ShareDuplicateSettings(PluginConfiguration cfg) => _dedupe.PublishSettings(DedupeSettingsOf(cfg));

    /// <summary>The duplicate-check settings, from the plugin configuration.</summary>
    public static DedupeSettings DedupeSettingsOf(PluginConfiguration cfg) => new()
    {
        Enabled = cfg.DuplicateCheck,
        Priority = cfg.DuplicatePriority,
        RequireWorkingCopy = cfg.DuplicateRequireWorking,
        LooseMatching = string.Equals(cfg.DuplicateMatching, "Loose", StringComparison.OrdinalIgnoreCase),
        CompareSchedules = cfg.DuplicateCompareSchedules,
        OwnCopies = true,
        AlwaysKeep = cfg.DuplicateAlwaysKeep,
        AlwaysSkip = cfg.DuplicateAlwaysSkip
    };

    /// <summary>The guide ids the duplicate check compares for one of our channels.</summary>
    private static List<string> GuideIdsOf(PlexChannel c)
    {
        var ids = new List<string> { PlaylistBuilder.TvgId(c) };
        if (!string.IsNullOrWhiteSpace(c.Slug))
        {
            ids.Add(c.Slug);
        }

        if (!string.IsNullOrWhiteSpace(c.CallSign))
        {
            ids.Add(c.CallSign);
        }

        return ids;
    }

    /// <summary>
    /// Publishes our check results for the other plugins, then works out which of our channels a higher-priority
    /// tuner already has working. Other tuners and their channels are only read, never changed.
    /// </summary>
    private async Task RunDuplicateCheckAsync(List<PlexChannel> included, PluginConfiguration cfg, RunSummary run, bool recheck, CancellationToken ct)
    {
        var health = _store.GetHealth();
        var ours = included.Select(c => new DedupeChannel
        {
            Key = c.Key,
            Name = c.Name,
            GuideIds = GuideIdsOf(c),
            Working = health.TryGetValue(c.Key, out var h) && h.LastChecked != null ? h.Healthy : null,
            Published = !ChannelStore.IsHidden(cfg, health, c.Key)
        }).ToList();

        var settings = DedupeSettingsOf(cfg);
        if (!settings.Enabled)
        {
            _store.SetSkipped(Array.Empty<SkippedChannel>());
            _dedupe.Publish(ours, cfg.RegisteredTunerId, settings);
            return;
        }

        try
        {
            var byKey = included.ToDictionary(c => c.Key, StringComparer.Ordinal);
            async Task<IReadOnlyList<DedupeProgramme>> ScheduleOf(DedupeChannel ch, CancellationToken token) =>
                (await _guide.ForComparingAsync(byKey[ch.Key], cfg, token).ConfigureAwait(false)).Select(p => new DedupeProgramme
                {
                    Start = p.Start, Stop = p.Stop, Title = p.Title, SubTitle = p.SubTitle, Season = p.Season, Episode = p.Episode
                }).ToList();
            var result = await _dedupe.FindSkipsAsync(ours, settings, cfg.RegisteredTunerId, ScheduleOf, ct).ConfigureAwait(false);
            var skipped = result.Skipped.Select(s => new SkippedChannel
            {
                Key = s.Key,
                Name = s.Name,
                MatchedBy = s.MatchedBy,
                OtherName = s.OtherName,
                OtherSource = s.OtherSource,
                Reason = s.Reason
            }).ToList();
            var before = _store.GetSkipped().Keys.ToHashSet(StringComparer.Ordinal);
            _store.SetSkipped(skipped);
            ChannelDedupe.Mark(ours, result.Skipped);
            _dedupe.Publish(ours, cfg.RegisteredTunerId, settings);
            run.DuplicateNotes = result.Sources.Count + result.Notes.Count == 0
                ? new List<string> { "No other tuners in Live TV" }
                : result.Sources.Concat(result.Notes).ToList();
            run.DuplicatesKept = result.Kept.Select(k => k.Name + ": " + k.Reason).ToList();
            if (recheck && before.SetEquals(skipped.Select(s => s.Key)))
            {
                return;
            }

            Activity.Add(ActivityKind.Refresh, $"Duplicate check: {skipped.Count} channels left out; other sources: {string.Join("; ", run.DuplicateNotes)}");
            foreach (var s in skipped.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
            {
                Activity.Add(ActivityKind.Info, "Left out as a duplicate: " + s.Reason, s.Name);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Keep the previous verdicts rather than suddenly adding every duplicate back.
            _logger.LogWarning(ex, "Duplicate check failed; keeping the previous result");
            Activity.Add(ActivityKind.Warning, "Duplicate check failed, previous result kept: " + ex.Message);
            run.DuplicateNotes = new List<string> { "Check failed: " + ex.Message };
        }
    }

    private async Task RunHealthChecksAsync(List<PlexChannel> channels, RunSummary run, IProgress<double> progress, CancellationToken ct)
    {
        var cfg = Plugin.Instance!.Configuration;
        var results = new ConcurrentDictionary<string, (bool Ok, string? Error)>();
        var subtitles = new ConcurrentDictionary<string, SubtitleScan>();
        var samples = new ConcurrentDictionary<string, ConcurrentBag<string>>();
        using var gate = new SemaphoreSlim(Math.Clamp(cfg.CheckConcurrency, 1, 16));
        var done = 0;
        var total = channels.Count;
        (_detailsSaved, _detailsFailed) = (0, new ConcurrentQueue<string>());
        var slower = 0;

        await Task.WhenAll(channels.Select(async channel =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (ActiveStreams.List().Count > 0 && Interlocked.Exchange(ref slower, 1) == 0)
                {
                    Activity.Add(ActivityKind.Refresh, "Someone is watching, so the stream checks go slower");
                }

                var trace = new StringBuilder();
                var (ok, error) = await CheckWithRetryAsync(channel, cfg, trace, subtitles.GetOrAdd(channel.Key, k => NewScan(k)), ct).ConfigureAwait(false);
                var clean = error == null ? null : PlexClient.Sanitize(error);
                results[channel.Key] = (ok, clean);
                if (!ok && clean != null)
                {
                    var bag = samples.GetOrAdd(clean, _ => new ConcurrentBag<string>());
                    if (bag.Count < 2)
                    {
                        bag.Add($"### {channel.Name} ({channel.Key}) -> {clean}\n{trace}");
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Health check skipped for {Channel}", channel.Name);
            }
            finally
            {
                gate.Release();
                var n = Interlocked.Increment(ref done);
                progress.Report(5 + (85.0 * n / total));
            }
        })).ConfigureAwait(false);

        if (_detailsSaved > 0 || !_detailsFailed.IsEmpty)
        {
            Activity.Add(ActivityKind.Refresh, $"Saved the details of {_detailsSaved} channel{(_detailsSaved == 1 ? string.Empty : "s")} for Jellyfin, so opening them the first time is fast"
                + (_detailsFailed.IsEmpty ? string.Empty : $"; {_detailsFailed.Count} didn't work and will be tried at the next check: {string.Join(", ", _detailsFailed.Order(StringComparer.OrdinalIgnoreCase).Take(20))}"));
        }

        // Which channels have subtitles, from the same playlists and segments and a look into the WebVTT tracks.
        _subtitles.Update(subtitles, DateTime.UtcNow);
        Activity.Add(ActivityKind.Refresh, _subtitles.Summary(channels.Select(c => c.Key)));
        foreach (var example in channels.Where(c => subtitles.TryGetValue(c.Key, out var s) && s.Example != null)
                     .Select(c => (c.Name, Scan: subtitles[c.Key])).DistinctBy(e => string.Join(",", e.Scan.Tracks.Select(t => t.Format).Distinct())).Take(4))
        {
            Activity.Add(ActivityKind.Info, "Subtitle track as listed: " + example.Scan.Example, example.Name);
        }

        foreach (var (channel, message) in SubtitleScan.TextReport(channels.Where(c => subtitles.ContainsKey(c.Key)).Select(c => (c.Name, subtitles[c.Key]))))
        {
            Activity.Add(channel == null ? ActivityKind.Refresh : ActivityKind.Info, message, channel);
        }

        // Network errors, timeouts or 401/403/429 on most channels point at our connection or token, not the channels.
        var all = results.ToDictionary(k => k.Key, v => v.Value);
        var systemic = all.Values.Count(v => !v.Ok && v.Error != null && IsSystemic(v.Error));
        var unreliable = all.Count >= 10 && systemic > all.Count * 0.5;
        if (!unreliable)
        {
            // Being asked to slow down says nothing about the channel: keep what the last check found.
            var refused = all.Where(kv => kv.Value.Error?.StartsWith("HTTP 429", StringComparison.Ordinal) == true).Select(kv => kv.Key).ToList();
            refused.ForEach(key => all.Remove(key));
            if (refused.Count > 0)
            {
                Activity.Add(ActivityKind.Refresh, $"{refused.Count} channel{(refused.Count == 1 ? string.Empty : "s")} not checked this time (too many requests); the last result stays: "
                    + string.Join(", ", channels.Where(c => refused.Contains(c.Key)).Select(c => c.Name).Take(20)));
            }
        }

        run.Checked = all.Count;
        run.TopErrors = all.Values
            .Where(v => !v.Ok && v.Error != null)
            .GroupBy(v => v.Error!)
            .OrderByDescending(g => g.Count())
            .Take(5)
            .ToDictionary(g => g.Key, g => g.Count());
        run.Samples = samples
            .OrderByDescending(kv => results.Values.Count(v => v.Error == kv.Key))
            .Take(5)
            .SelectMany(kv => kv.Value)
            .Select(PlexClient.Sanitize)
            .ToList();

        var deepFailed = all.Values.Count(v => !v.Ok && v.Error != null && v.Error.StartsWith("no decodable video", StringComparison.Ordinal));
        var reachedDeep = deepFailed + all.Values.Count(v => v.Ok);

        if (!unreliable && cfg.DeepCheckWithFfmpeg && deepFailed >= 10 && deepFailed > reachedDeep * 0.8)
        {
            foreach (var key in all.Where(kv => !kv.Value.Ok && kv.Value.Error != null
                                                && kv.Value.Error.StartsWith("no decodable video", StringComparison.Ordinal))
                         .Select(kv => kv.Key).ToList())
            {
                all[key] = (true, null);
            }

            run.Note = $"ffmpeg could not decode {deepFailed} of {reachedDeep} channels whose streams otherwise look fine, so the ffmpeg result was ignored this run.";
            _logger.LogWarning("{Note}", run.Note);
        }

        run.Failed = all.Count(r => !r.Value.Ok);
        _store.ApplyHealth(all, !unreliable);
        run.HealthResultsApplied = !unreliable;

        if (unreliable)
        {
            run.Note = $"{systemic} of {all.Count} checks hit network/authorisation errors - looks like a connection or token problem, so channels were NOT hidden.";
            _logger.LogWarning("{Note} Most common problems: {Errors}", run.Note, string.Join("; ", run.TopErrors.Select(e => $"{e.Key} x{e.Value}")));
        }

        var names = channels.GroupBy(c => c.Key).ToDictionary(g => g.Key, g => g.First().Name);
        foreach (var (key, result) in all.Where(kv => !kv.Value.Ok)
                     .OrderBy(kv => names.GetValueOrDefault(kv.Key, kv.Key), StringComparer.OrdinalIgnoreCase))
        {
            Activity.Add(ActivityKind.Warning, "Stream check failed: " + (result.Error ?? "unknown problem"), names.GetValueOrDefault(key, key));
        }

        if (!string.IsNullOrEmpty(run.Note))
        {
            Activity.Add(ActivityKind.Warning, run.Note);
        }
    }

    /// <summary>A scan for one channel's check. It looks for words in a WebVTT track unless some were seen lately.</summary>
    private SubtitleScan NewScan(string key) =>
        new() { ReadText = _subtitles.NeedsText(key, DateTime.UtcNow), BeforeRequest = c => _client.WaitToCheckAsync(1, c) };

    /// <summary>"Empty playlist"-type answers and timeouts get one more try a couple of seconds later.</summary>
    private async Task<(bool Ok, string? Error)> CheckWithRetryAsync(
        PlexChannel channel, PluginConfiguration cfg, StringBuilder trace, SubtitleScan subtitles, CancellationToken ct)
    {
        try
        {
            // A check reads two playlists and often a key; ffmpeg then reads the playlist and key again, twice at most.
            var requests = cfg.DeepCheckWithFfmpeg ? 6 : 3;
            await _client.WaitToCheckAsync(requests, ct).ConfigureAwait(false);
            var url = await _client.GetStreamUrlAsync(channel, false, ct).ConfigureAwait(false);
            var result = await _checker.CheckAsync(url, cfg.TreatEndlistAsFailure, cfg.DeepCheckWithFfmpeg, ct, trace, subtitles).ConfigureAwait(false);
            if (!result.Ok && result.Error != null && IsRetryable(result.Error))
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                // After a 429 this waits until the pause is over.
                await _client.WaitToCheckAsync(requests, ct).ConfigureAwait(false);
                trace.AppendLine("--- first attempt: " + result.Error + " -> retrying ---");
                url = await _client.GetStreamUrlAsync(channel, result.Error.StartsWith("HTTP 401", StringComparison.Ordinal), ct).ConfigureAwait(false);
                result = await _checker.CheckAsync(url, cfg.TreatEndlistAsFailure, cfg.DeepCheckWithFfmpeg, ct, trace, subtitles).ConfigureAwait(false);
            }

            if (result.Ok && cfg.SaveDetailsAhead)
            {
                await SaveDetailsAsync(channel, cfg, ct).ConfigureAwait(false);
            }

            return result;
        }
        catch (HttpRequestException ex)
        {
            return (false, "network error: " + ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return (false, "token error: " + ex.Message);
        }
    }

    /// <summary>
    /// Saves what Jellyfin needs to know before it plays a channel that has just passed its check. Somebody watching comes
    /// first: then it is left to the next check.
    /// </summary>
    private async Task SaveDetailsAsync(PlexChannel channel, PluginConfiguration cfg, CancellationToken ct)
    {
        if (ActiveStreams.Any)
        {
            return;
        }

        try
        {
            var configured = cfg.ServerBaseUrl?.Trim().TrimEnd('/');
            var opening = _firstOpen.BeginAhead(
                LiveTvRegistrar.PlaylistPath,
                server => PlaylistBuilder.StreamUrl(string.IsNullOrEmpty(configured) ? server : configured, cfg, channel),
                channel.Name);
            if (!await opening.WantedAsync().ConfigureAwait(false))
            {
                return;
            }

            // Two playlists, one of them perhaps twice, and a key.
            await _client.WaitToCheckAsync(4, ct).ConfigureAwait(false);
            var url = await _client.GetStreamUrlAsync(channel, false, ct).ConfigureAwait(false);
            if (await _remuxer.SaveDetailsAsync(url, channel.Name, opening, ct).ConfigureAwait(false) is not { } saved)
            {
                return;
            }

            if (saved)
            {
                Interlocked.Increment(ref _detailsSaved);
            }
            else
            {
                _detailsFailed.Enqueue(channel.Name);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // It says nothing about whether the channel works.
            _detailsFailed.Enqueue(channel.Name);
            _logger.LogDebug(ex, "Could not save the details of {Channel} ahead", channel.Name);
        }
    }

    private static bool IsRetryable(string error) =>
        error.StartsWith("playlist has no segments", StringComparison.Ordinal)
        || error == "timed out"
        || error.StartsWith("network error", StringComparison.Ordinal)
        || error.StartsWith("HTTP 5", StringComparison.Ordinal)
        || error.StartsWith("HTTP 401", StringComparison.Ordinal)
        || error.StartsWith("HTTP 429", StringComparison.Ordinal);

    private static bool IsSystemic(string error) =>
        error.StartsWith("network error", StringComparison.Ordinal)
        || error.StartsWith("token error", StringComparison.Ordinal)
        || error == "timed out"
        || error.StartsWith("HTTP 401", StringComparison.Ordinal)
        || error.StartsWith("HTTP 403", StringComparison.Ordinal)
        || error.StartsWith("HTTP 429", StringComparison.Ordinal);
}
