using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.PlexTV.Configuration;
using Jellyfin.Plugin.PlexTV.Services;
using Jellyfin.Plugin.Shared.Cpu;
using Jellyfin.Plugin.Shared.Guide;
using Jellyfin.Plugin.Shared.Subtitles;
using Jellyfin.Plugin.Shared.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PlexTV.Api;

/// <summary>
/// Playlist / guide / stream endpoints (protected by the plugin's access key, because Jellyfin's Live TV
/// fetches them without credentials) plus admin endpoints used by the settings page.
/// </summary>
[ApiController]
[Route("PlexTV")]
public class PlexController : ControllerBase
{
    private readonly PlexService _service;
    private readonly PlexClient _client;
    private readonly SubtitleStore _subtitles;
    private readonly ChannelStore _store;
    private readonly GuideCache _guide;
    private readonly PlaylistBuilder _builder;
    private readonly StreamRemuxer _remuxer;
    private readonly FirstOpen _firstOpen;
    private readonly ITaskManager _taskManager;
    private readonly ISessionManager _sessions;
    private readonly ILiveTvManager _liveTv;
    private readonly IMediaSourceManager _sources;
    private readonly ILibraryManager _library;
    private readonly IConfigurationManager _config;
    private readonly LiveTvRegistrar _registrar;
    private readonly Microsoft.Extensions.Hosting.IHostApplicationLifetime _lifetime;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<PlexController> _logger;

    public PlexController(
        PlexService service,
        PlexClient client,
        SubtitleStore subtitles,
        ChannelStore store,
        GuideCache guide,
        PlaylistBuilder builder,
        StreamRemuxer remuxer,
        FirstOpen firstOpen,
        ITaskManager taskManager,
        ISessionManager sessions,
        ILiveTvManager liveTv,
        IMediaSourceManager sources,
        ILibraryManager library,
        IConfigurationManager config,
        LiveTvRegistrar registrar,
        Microsoft.Extensions.Hosting.IHostApplicationLifetime lifetime,
        IHttpClientFactory httpFactory,
        ILogger<PlexController> logger)
    {
        _service = service;
        _client = client;
        _subtitles = subtitles;
        _store = store;
        _guide = guide;
        _builder = builder;
        _remuxer = remuxer;
        _firstOpen = firstOpen;
        _taskManager = taskManager;
        _sessions = sessions;
        _liveTv = liveTv;
        _sources = sources;
        _library = library;
        _config = config;
        _registrar = registrar;
        _lifetime = lifetime;
        _httpFactory = httpFactory;
        _logger = logger;
    }

    private static PluginConfiguration Cfg => Plugin.Instance!.Configuration;

    private bool KeyOk(string? key)
    {
        var expected = Encoding.UTF8.GetBytes(Cfg.AccessKey ?? string.Empty);
        var actual = Encoding.UTF8.GetBytes(key ?? string.Empty);
        return expected.Length > 0 && CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    private string BaseUrl()
    {
        var configured = Cfg.ServerBaseUrl?.Trim().TrimEnd('/');
        return !string.IsNullOrEmpty(configured)
            ? configured
            : $"{Request.Scheme}://{Request.Host}{Request.PathBase}";
    }

    [HttpGet("playlist.m3u")]
    [AllowAnonymous]
    public async Task<IActionResult> Playlist([FromQuery] string? key, CancellationToken ct)
    {
        if (!KeyOk(key))
        {
            return Unauthorized();
        }

        await _service.EnsureChannelsAsync(ct).ConfigureAwait(false);
        await _service.RecheckDuplicatesAsync(ct).ConfigureAwait(false);
        return Content(_builder.BuildM3u(BaseUrl(), Cfg), "audio/x-mpegurl", Encoding.UTF8);
    }

    [HttpGet("guide.xml")]
    [AllowAnonymous]
    public async Task<IActionResult> Guide([FromQuery] string? key, CancellationToken ct)
    {
        if (!KeyOk(key))
        {
            return Unauthorized();
        }

        await _service.EnsureChannelsAsync(ct).ConfigureAwait(false);
        var xml = _builder.BuildXmltv(BaseUrl(), Cfg);

        // Jellyfin reads the playlist just before the guide, so changes waiting for a guide refresh are in now.
        if (Cfg.PendingChannelChanges is { Length: > 0 } pending)
        {
            Cfg.PendingChannelChanges = Array.Empty<string>();
            Plugin.Instance!.SaveConfiguration();
            Activity.Add(ActivityKind.Refresh, $"Jellyfin picked up {pending.Length} channel list change{(pending.Length == 1 ? string.Empty : "s")}");
        }

        return Content(xml, "application/xml", Encoding.UTF8);
    }

    /// <summary>Generated logo (initials on a coloured background) for channels Plex gives no logo for.</summary>
    [HttpGet("icon/{key}.png")]
    [AllowAnonymous]
    public IActionResult Icon(string key)
    {
        var channel = _store.GetChannels().FirstOrDefault(c => c.Key == key);
        if (channel == null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "public, max-age=86400";
        return File(IconGenerator.GetPng(channel.Name), "image/png");
    }

    /// <summary>
    /// A programme picture from the guide, fetched from its host and sent with an image type. Some hosts send pictures
    /// as binary/octet-stream, which Jellyfin refuses (see <see cref="GuideImages"/>). Only addresses the plugin put in
    /// the guide are fetched: each carries a signature made with the access key.
    /// </summary>
    [HttpGet("image")]
    [AllowAnonymous]
    public async Task<IActionResult> Image([FromQuery] string? u, [FromQuery] string? s, CancellationToken ct)
    {
        if (!GuideImages.SignatureOk(Cfg.AccessKey, u, s) || !GuideImages.IsWebAddress(u))
        {
            return Unauthorized();
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var http = _httpFactory.CreateClient(MediaBrowser.Common.Net.NamedClient.Default);
            using var resp = await http.GetAsync(u, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogDebug("Guide picture {Url} answered HTTP {Status}", u, (int)resp.StatusCode);
                return NotFound();
            }

            if (resp.Content.Headers.ContentLength is > GuideImages.MaxBytes)
            {
                return NotFound();
            }

            await using var body = await resp.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await body.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > GuideImages.MaxBytes)
                {
                    return NotFound();
                }

                buffer.Write(chunk, 0, read);
            }

            var bytes = buffer.ToArray();
            var type = GuideImages.Detect(resp.Content.Headers.ContentType?.MediaType, bytes.AsSpan(0, Math.Min(bytes.Length, 16)));
            if (type == null)
            {
                _logger.LogDebug("Guide picture {Url} is not a picture ({Type})", u, resp.Content.Headers.ContentType?.MediaType);
                return NotFound();
            }

            Response.Headers.CacheControl = "public, max-age=86400";
            return File(bytes, type);
        }
        catch (Exception ex) when ((ex is HttpRequestException or OperationCanceledException) && !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Could not fetch guide picture {Url}", u);
            return NotFound();
        }
    }

    /// <summary>The channel's Plex HLS stream, with a current token (used when Jellyfin's ffmpeg can't be found).</summary>
    [HttpGet("stream/{channelKey}.m3u8")]
    [AllowAnonymous]
    public async Task<IActionResult> Stream(string channelKey, [FromQuery] string? key, CancellationToken ct)
    {
        if (!KeyOk(key))
        {
            return Unauthorized();
        }

        var channel = _store.GetChannels().FirstOrDefault(c => c.Key == channelKey);
        if (channel == null)
        {
            return NotFound();
        }

        try
        {
            Response.Headers.CacheControl = "no-store";
            return Redirect(await _client.GetStreamUrlAsync(channel, false, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Could not get a Plex token for a stream request");
            return StatusCode(StatusCodes.Status502BadGateway);
        }
    }

    /// <summary>
    /// Playlist entries point here when "repackage streams" is on: the Plex stream, remuxed by ffmpeg into one
    /// continuous MPEG-TS feed with smooth timestamps (see <see cref="StreamRemuxer"/>).
    /// </summary>
    [HttpGet("live/{channelKey}.ts")]
    [AllowAnonymous]
    public async Task Live(string channelKey, [FromQuery] string? key)
    {
        var ct = HttpContext.RequestAborted;
        if (!KeyOk(key))
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var channel = _store.GetChannels().FirstOrDefault(c => c.Key == channelKey);
        if (channel == null)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!_remuxer.Available)
        {
            _logger.LogWarning("Jellyfin's ffmpeg was not found; sending the Plex stream without repackaging");
            Response.Redirect($"{BaseUrl()}/PlexTV/stream/{Uri.EscapeDataString(channelKey)}.m3u8?key={Uri.EscapeDataString(key!)}");
            return;
        }

        var opening = _firstOpen.Begin(
            LiveTvRegistrar.PlaylistPath,
            [PlaylistBuilder.StreamUrl(BaseUrl(), Cfg, channel), $"{Request.Scheme}://{Request.Host}{Request.PathBase}{Request.Path}{Request.QueryString}"],
            channel.Name);

        // A restart after a failure asks Plex for a new token, in case the old one stopped working. Not every time: a dead
        // channel is tried again every 30 seconds.
        // When it can't be opened, or the channel is dead, the viewer gets a message instead of an error: after a playback
        // error Jellyfin's web player shows no picture on any channel until it is closed.
        var renewed = DateTime.MinValue;
        async Task<string> GetUrl(bool fresh, CancellationToken token)
        {
            var renew = fresh && DateTime.UtcNow - renewed > TimeSpan.FromMinutes(10);
            var url = await _client.GetStreamUrlAsync(channel, renew, token).ConfigureAwait(false);
            renewed = renew ? DateTime.UtcNow : renewed;
            return url;
        }

        var name = channel.Name;
        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = "video/mp2t";
        Response.Headers.CacheControl = "no-store";
        await Response.StartAsync(ct).ConfigureAwait(false);

        // Jellyfin sometimes keeps a Live TV stream open after everyone has stopped watching it, and with a video mode
        // that re-encodes, that costs a lot of CPU for nothing. Stop the stream ourselves then.
        // Also stop when Jellyfin shuts down: a live stream never ends by itself, and an open request would hold up
        // the shutdown until systemd gives up and kills the server.
        using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.ApplicationStopping);
        var statsKey = channel.Key;
        using var running = ActiveStreams.Start(name, channel.RegionLabel(), channel.Key, statsKey);
        CpuUse.Opened(statsKey, BaseUrl() + Request.Path + Request.QueryString, $"{Request.Scheme}://{Request.Host}{Request.PathBase}{Request.Path}{Request.QueryString}");
        StreamStats.Opened(statsKey);
        var guard = StopWhenUnwatchedAsync(name, streamCts, running);
        try
        {
            await _remuxer.CopyToAsync(GetUrl, Response.Body, name, streamCts.Token, running, () => _subtitles.Saw(channel.Key, SubtitleTrack.WebVtt, "HLS", DateTime.UtcNow), opening, () => ChannelLogos.Card(channel)).ConfigureAwait(false);
        }
        finally
        {
            await streamCts.CancelAsync().ConfigureAwait(false);
            await guard.ConfigureAwait(false);
            StreamStats.Closed(statsKey);
        }
    }

    /// <summary>
    /// A channel name as Jellyfin lists it, for comparing names. The playlist turns commas into spaces and puts a
    /// no-break space after a leading number ("5 on Plex TV") so Jellyfin doesn't cut it off as a channel number,
    /// so Jellyfin's name has a no-break space where ours has a plain one. Any run of spaces counts as one space.
    /// </summary>
    internal static string Listed(string? n) =>
        string.Join(' ', (n ?? string.Empty).Replace(',', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>How long a stream may run with no one watching its channel and nothing recording.</summary>
    internal static TimeSpan UnwatchedLimit { get; set; } = TimeSpan.FromMinutes(2);

    private async Task StopWhenUnwatchedAsync(string name, CancellationTokenSource stream, ActiveStream running)
    {
        var check = TimeSpan.FromSeconds(30);
        var unwatchedSince = DateTime.UtcNow;
        try
        {
            while (true)
            {
                await Task.Delay(check, stream.Token).ConfigureAwait(false);
                if (await InUseAsync(name, stream.Token).ConfigureAwait(false))
                {
                    unwatchedSince = DateTime.UtcNow;
                    running.IdleSince = null;
                }
                else
                {
                    running.IdleSince ??= unwatchedSince;
                }

                if (running.IdleSince != null && DateTime.UtcNow - unwatchedSince >= UnwatchedLimit)
                {
                    _logger.LogInformation(
                        "Plex stream for {Channel}: no one is watching this channel and nothing is recording; stopping it", name);
                    Activity.Add(ActivityKind.Stream, "Nobody is watching or recording; stopping", name);
                    await stream.CancelAsync().ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<bool> InUseAsync(string name, CancellationToken ct)
    {
        try
        {
            var ours = Listed(name);
            var known = _store.GetVisible(Cfg).Select(v => Listed(v.Channel.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var playing = _sessions.Sessions
                .Where(s => s.NowPlayingItem?.Type == Jellyfin.Data.Enums.BaseItemKind.TvChannel)
                .Select(s => Listed(s.NowPlayingItem.Name));

            // A channel name we don't recognise (renamed in Jellyfin, say) might be this stream: keep it then.
            if (playing.Any(p => string.Equals(p, ours, StringComparison.OrdinalIgnoreCase) || !known.Contains(p)))
            {
                return true;
            }

            // Only a recording of this channel keeps it going (before 1.1.12 any recording kept every stream alive).
            // A recording whose channel we can't name might be this one: keep it then.
            var recordings = await RecordingNowAsync(ct).ConfigureAwait(false);
            return recordings.Any(r => string.Equals(r.Channel, ours, StringComparison.OrdinalIgnoreCase) || !known.Contains(r.Channel));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // If Jellyfin can't tell us, assume the stream is wanted.
            _logger.LogDebug(ex, "Could not check whether Live TV is in use");
            return true;
        }
    }

    /// <summary>Jellyfin's Live TV recordings in progress right now: channel name (as Jellyfin lists it), programme, end.</summary>
    private async Task<List<(string Channel, string Title, DateTime? Ends)>> RecordingNowAsync(CancellationToken ct) =>
        RecordingNow((await _liveTv.GetTimers(new TimerQuery(), ct).ConfigureAwait(false)).Items);

    private static List<(string Channel, string Title, DateTime? Ends)> RecordingNow(IEnumerable<TimerInfoDto> timers) =>
        timers
            .Where(t => t.Status == RecordingStatus.InProgress)
            .Select(t => (
                Channel: Listed(t.ChannelName),
                Title: t.Name ?? string.Empty,
                Ends: t.EndDate == default ? (DateTime?)null : t.EndDate.AddSeconds(Math.Max(0, t.PostPaddingSeconds))))
            .ToList();

    // ---- admin endpoints (settings page) ----

    /// <summary>The plugin's activity log (last 1000 entries), newer than <paramref name="after"/>.</summary>
    [HttpGet("Activity")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult GetActivity([FromQuery] long after = 0) =>
        Ok(Activity.Since(after).Select(e => new { e.Id, e.Time, Kind = e.Kind.ToString(), e.Channel, e.Message }));

    /// <summary>
    /// The Plex streams running right now, with who is watching each (Jellyfin sessions playing that channel).
    /// A stream with no one watching is usually a recording, or one the idle guard is about to stop.
    /// </summary>
    [HttpGet("Streams")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> GetStreams(CancellationToken ct)
    {
        // Only count what is on the plugin's own channels: other Live TV sources (another plugin, an aerial tuner) share the
        // timers and sessions, and can have a channel of the same name.
        var tuner = OwnTuner.Find(_config, LiveTvRegistrar.PlaylistPath);
        List<(string Channel, string Title, DateTime? Ends)>? recordings;
        List<TimerInfoDto>? timers;
        try
        {
            timers = (await _liveTv.GetTimers(new TimerQuery(), ct).ConfigureAwait(false)).Items
                .Where(t => tuner.Has(t.ExternalChannelId))
                .ToList();
            recordings = RecordingNow(timers);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not read Live TV recordings");
            timers = null;
            recordings = null;
        }

        var now0 = DateTime.UtcNow;
        var upcoming = timers?
            .Where(t => t.Status != RecordingStatus.InProgress
                && t.Status != RecordingStatus.Cancelled
                && t.Status != RecordingStatus.Completed
                && t.Status != RecordingStatus.Error
                && t.EndDate > now0)
            .OrderBy(t => t.StartDate)
            .Select(t => new
            {
                Title = t.Name ?? string.Empty,
                Episode = t.ProgramInfo?.EpisodeTitle,
                Channel = t.ChannelName ?? string.Empty,
                Start = t.StartDate,
                End = t.EndDate,
                Series = !string.IsNullOrEmpty(t.SeriesTimerId)
            })
            .ToList();

        var playing = _sessions.Sessions
            .Where(s => s.NowPlayingItem?.Type == Jellyfin.Data.Enums.BaseItemKind.TvChannel
                && tuner.Has(_library.GetItemById(s.NowPlayingItem.Id)?.ExternalId))
            .Select(s => new
            {
                Channel = Listed(s.NowPlayingItem.Name),
                Who = string.IsNullOrEmpty(s.DeviceName) ? (s.UserName ?? "Someone") : $"{s.UserName ?? "Someone"} ({s.DeviceName})",
                Viewer = new
                {
                    User = s.UserName ?? "Someone",
                    Device = s.DeviceName,
                    s.Client,
                    Address = s.RemoteEndPoint,
                    Method = s.PlayState?.PlayMethod?.ToString(),
                    Paused = s.PlayState?.IsPaused ?? false,
                    VideoCodec = s.TranscodingInfo?.VideoCodec,
                    AudioCodec = s.TranscodingInfo?.AudioCodec,
                    VideoDirect = s.TranscodingInfo?.IsVideoDirect,
                    AudioDirect = s.TranscodingInfo?.IsAudioDirect,
                    Bitrate = s.TranscodingInfo?.Bitrate,
                    Height = s.TranscodingInfo?.Height,
                    HwAccel = s.TranscodingInfo?.HardwareAccelerationType?.ToString()
                }
            })
            .ToList();
        var now = DateTime.UtcNow;
        var cpu = CpuUse.Read();
        var playback = CpuUse.Playback(cpu, _sources);
        var counted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var streams = ActiveStreams.List().Select(s =>
        {
            var pid = s.FfmpegPid();
            return new
            {
                s.Name,
                s.Region,
                s.Started,
                Seconds = (long)(now - s.Started).TotalSeconds,
                FfmpegPid = pid,
                Source = s.Picture?.Label,
                SourceDetail = s.Picture?.Detail,
                FeedCpu = cpu.Of(pid),

                // Two streams of one channel can't be told apart here, so its playback counts once.
                PlaybackCpu = counted.Add(s.Key) ? playback.GetValueOrDefault(s.Key) : 0,
                Watchers = playing.Where(p => string.Equals(p.Channel, Listed(s.Name), StringComparison.OrdinalIgnoreCase))
                    .Select(p => p.Who).Distinct().ToList(),
                Viewers = playing.Where(p => string.Equals(p.Channel, Listed(s.Name), StringComparison.OrdinalIgnoreCase))
                    .Select(p => p.Viewer).ToList(),
                Recording = recordings?.Where(r => string.Equals(r.Channel, Listed(s.Name), StringComparison.OrdinalIgnoreCase))
                    .Select(r => new { r.Title, r.Ends }).ToList(),
                IdleSeconds = s.IdleSince is { } idle ? (long?)(now - idle).TotalSeconds : null
            };
        }).ToList();
        return Ok(new
        {
            Streams = streams,
            Refreshing = CurrentRefresh() != null,
            FfmpegCpu = streams.Sum(s => (s.FeedCpu ?? 0) + s.PlaybackCpu),
            CpuReady = cpu.Ready,
            JellyfinCpu = cpu.Jellyfin,
            MachineCpu = cpu.Machine,
            Cores = Environment.ProcessorCount,
            RecordingsKnown = recordings != null,
            IdleLimitSeconds = (long)UnwatchedLimit.TotalSeconds,
            Watching = playing.Count,
            RecordingCount = recordings?.Count,
            Upcoming = upcoming,
            Stats = StreamStats.All()
        });
    }

    [HttpPost("Activity/Clear")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult ClearActivity()
    {
        Activity.Clear();
        return Ok();
    }

    [HttpGet("Defaults")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult Defaults() => Ok(new
    {
        TokenUrl = PlexDefaults.TokenUrl,
        ProviderUrl = PlexDefaults.ProviderUrl,
        KnownRegions = PlexDefaults.KnownRegions,
        UserAgent = PlexDefaults.UserAgent,
        DuplicatePriority = Jellyfin.Plugin.Shared.LiveTvDedupe.DedupeSettings.DefaultPriority
    });

    /// <summary>Tries the currently saved data sources and reports what each one returned.</summary>
    [HttpPost("TestSources")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> TestSources(CancellationToken ct)
    {
        var lines = new List<string>();
        try
        {
            await _client.GetTokenAsync(true, ct).ConfigureAwait(false);
            lines.Add("Anonymous token: OK");
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.Text.Json.JsonException)
        {
            return Ok(new { Ok = false, Lines = new[] { "Anonymous token: FAILED - " + ex.Message } });
        }

        var ok = true;
        try
        {
            var region = ChannelStore.ParseRegions(Cfg.Regions)[0];
            var (channels, lineup) = await _client.FetchChannelsAsync(region, ct).ConfigureAwait(false);
            lines.Add($"Channels ({region.Code}): {lineup}, {channels.Count} channels");
            ok &= channels.Count > 0;
            if (channels.Count > 0)
            {
                var (status, programmes, error) = await _client.FetchGridAsync(channels[0].GridKey, DateOnly.FromDateTime(DateTime.UtcNow), ct).ConfigureAwait(false);
                lines.Add($"Guide for {channels[0].Name} today: " + (status == PlexClient.GridStatus.Ok ? $"{programmes.Count} programmes" : status + " (" + error + ")"));
                lines.Add("Example stream URL: " + PlexClient.Sanitize(await _client.GetStreamUrlAsync(channels[0], false, ct).ConfigureAwait(false)));
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or KeyNotFoundException)
        {
            ok = false;
            lines.Add("Channels: FAILED - " + ex.Message);
        }

        return Ok(new { Ok = ok, Lines = lines });
    }

    [HttpGet("Status")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult Status()
    {
        var cfg = Cfg;
        var health = _store.GetHealth();
        var (_, lastRun) = _store.GetRunInfo();
        var published = _store.GetVisible(cfg);
        var skipped = cfg.DuplicateCheck ? _store.GetSkipped() : new Dictionary<string, Models.SkippedChannel>();
        var noGuide = _guide.NoGuideToday();
        var schemeNumbers = cfg.ShowChannelNumbers ? ChannelNumbers.SchemeNumbers(cfg, published) : new Dictionary<string, string>();
        var customNumbers = ChannelNumbers.Overrides(cfg);
        var subtitles = _subtitles.All();
        var publishedKeys = published.Select(v => v.Channel.Key).ToHashSet(StringComparer.Ordinal);
        var channels = _store.GetViews(cfg).Select(v =>
        {
            health.TryGetValue(v.Channel.Key, out var h);
            string state;
            if (!v.Included)
            {
                state = "available";
            }
            else if (skipped.ContainsKey(v.Channel.Key))
            {
                state = "duplicate";
            }
            else if (ChannelStore.IsHidden(cfg, health, v.Channel.Key))
            {
                state = "hidden";
            }
            else if (h != null && h.LastChecked != null)
            {
                state = h.Healthy ? "working" : "failing";
            }
            else
            {
                state = "pending";
            }

            return new
            {
                v.Channel.Key,
                v.Channel.Name,
                Region = v.Channel.RegionLabel(),
                v.Group,
                Logo = v.Channel.HasLogo ? v.Channel.Logo : null,
                v.Channel.Summary,
                v.Included,
                v.Overridden,
                State = state,
                Subtitles = subtitles.TryGetValue(v.Channel.Key, out var tracks) ? tracks.Select(t => new { t.Format, t.Language, t.Source, t.Seen }) : null,
                Failures = h?.ConsecutiveFailures ?? 0,
                PlexNumber = v.Channel.Number > 0 ? v.Channel.Number : (int?)null,
                NoGuide = noGuide.Contains(v.Channel.GridKey),
                Published = publishedKeys.Contains(v.Channel.Key),
                SchemeNumber = schemeNumbers.TryGetValue(v.Channel.Key, out var scheme) ? scheme : null,
                CustomNumber = customNumbers.TryGetValue(v.Channel.Key, out var custom) ? custom : null,
                Error = !v.Included ? null
                    : skipped.TryGetValue(v.Channel.Key, out var dup) ? "Duplicate of " + dup.Reason
                    : (h?.LastAttemptError ?? h?.LastError)
            };
        }).ToList();

        return Ok(new
        {
            Running = _service.IsRunning,
            InLiveTv = _registrar.IsRegistered(),
            IconVersion = IconGenerator.Version,
            Task = CurrentRefresh(),
            LastRefresh = lastRun?.Finished,
            LastRun = lastRun,
            cfg.ShowChannelNumbers,
            PendingChanges = cfg.PendingChannelChanges ?? Array.Empty<string>(),
            Skipped = skipped.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            Guide = new
            {
                Running = _guide.IsRunning,
                Progress = _guide.Progress,
                LastUpdate = _guide.LastUpdate,
                Note = _guide.LastNote,
                Cached = _guide.Stats().Days,
                NotFound = _guide.Stats().NotFound,
                Failed = _guide.Stats().Failed
            },
            TokenRenews = _client.TokenExpires,
            Channels = channels
        });
    }

    public class SelectRequest
    {
        public List<string> Keys { get; set; } = new();

        /// <summary>true = include, false = exclude, null = follow the filters again.</summary>
        public bool? Include { get; set; }
    }

    /// <summary>Includes/excludes channels from the checked and exported lineup (the checkboxes in the table).</summary>
    [HttpPost("Select")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult Select([FromBody] SelectRequest request)
    {
        var keys = (request.Keys ?? new List<string>()).ToHashSet(StringComparer.Ordinal);
        _store.SetSelection(keys, request.Include);
        if (keys.Count > 0)
        {
            var names = _store.GetChannels().Where(c => keys.Contains(c.Key)).Select(c => c.Name).ToList();
            var what = names.Count is > 0 and <= 5 ? string.Join(", ", names) : keys.Count + " channels";
            var change = request.Include switch
            {
                true => "Included " + what,
                false => "Excluded " + what,
                _ => what + " back to following the filters"
            };
            Activity.Add(ActivityKind.Info, change + "; waiting for a guide refresh");
            PendingChanges.Add(change);
        }

        return Ok(new { Changed = keys.Count });
    }

    public class ChannelNumberRequest
    {
        public string Key { get; set; } = string.Empty;

        /// <summary>The channel's number, or empty to go back to the numbering scheme's.</summary>
        public string? Number { get; set; }
    }

    /// <summary>Sets a channel's number by hand, or puts it back to the numbering scheme's.</summary>
    [HttpPost("ChannelNumber")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult SetChannelNumber([FromBody] ChannelNumberRequest request)
    {
        var plugin = Plugin.Instance!;
        var channel = _store.GetChannels().FirstOrDefault(c => c.Key == request.Key);
        var number = request.Number?.Trim();
        if (channel == null || (!string.IsNullOrEmpty(number) && !ChannelNumbers.IsValid(number)))
        {
            return BadRequest(new { Message = "Channel numbers are a whole number, optionally with a sub-number, such as 101 or 101.1." });
        }

        var cfg = plugin.Configuration;
        var overrides = ChannelNumbers.Overrides(cfg)
            .Where(o => o.Key != channel.Key)
            .Select(o => o.Key + "=" + o.Value)
            .ToList();
        if (!string.IsNullOrEmpty(number))
        {
            overrides.Add(channel.Key + "=" + number);
        }

        cfg.ChannelNumberOverrides = overrides.Order(StringComparer.Ordinal).ToArray();
        var change = string.IsNullOrEmpty(number)
            ? channel.Name + ": number set back to the numbering scheme's"
            : channel.Name + ": number set to " + number;
        Activity.Add(ActivityKind.Info, change + "; waiting for a guide refresh");
        PendingChanges.Add(change);
        var now = ChannelNumbers.For(cfg, _store.GetVisible(cfg));
        return Ok(new { Number = now.TryGetValue(channel.Key, out var n) ? n : null });
    }

    /// <summary>The refresh that is running, as Jellyfin's dashboard shows it, or null. A first use without channels also fetches them outside the task.</summary>
    private RefreshStatus? CurrentRefresh() =>
        RefreshStatus.Of(_taskManager, ScheduledTasks.RefreshTask.TaskKey, _service.IsRunning ? _service.Phase : _guide.IsRunning ? "Downloading the TV guide" : null)
        ?? (_service.IsRunning ? new RefreshStatus(_service.Phase, _service.Progress) : null);

    [HttpPost("Refresh")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult Refresh()
    {
        if (CurrentRefresh() != null)
        {
            return Ok(new { Started = false, Message = "A refresh is already running." });
        }

        // Run it as the scheduled task so it shows with a progress bar on the dashboard and under Scheduled Tasks.
        _taskManager.QueueScheduledTask<ScheduledTasks.RefreshTask>();
        return Ok(new { Started = true, Message = "Refresh started. Channel checks take a few minutes; the guide follows." });
    }
}
