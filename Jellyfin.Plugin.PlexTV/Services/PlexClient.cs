using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.PlexTV.Configuration;
using Jellyfin.Plugin.PlexTV.Models;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PlexTV.Services;

/// <summary>
/// Talks to Plex's free live TV: an anonymous token from plex.tv (renewed every few hours), the channel list and
/// guide grid from epg.provider.plex.tv, and the stream address of each channel. The lineup Plex serves depends on
/// the IP address the requests come from.
/// </summary>
public class PlexClient
{
    private const string Product = "Plex Web";
    private const string Version = "4.145.0";
    private const string Platform = "Chrome";

    /// <summary>User-Agent to send; configurable in the plugin settings.</summary>
    public static string UserAgent => Pick(Plugin.Instance?.Configuration.UserAgent, PlexDefaults.UserAgent);

    /// <summary>Removes the Plex token (and other secrets) from any message before it is stored or shown.</summary>
    public static string Sanitize(string message) =>
        Regex.Replace(message, "(?i)(x-plex-token|jwt|key)=[^&\\s\"']+", "$1=...");

    private static PluginConfiguration Cfg => Plugin.Instance!.Configuration;

    private static string Pick(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static string Provider => Pick(Cfg.ProviderUrl, PlexDefaults.ProviderUrl).TrimEnd('/');

    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<PlexClient> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public PlexClient(IHttpClientFactory httpFactory, ILogger<PlexClient> logger)
    {
        _httpFactory = httpFactory;
        _logger = logger;
    }

    /// <summary>When the current token was fetched and when it will be replaced (for the settings page).</summary>
    public DateTimeOffset? TokenExpires => _token == null ? null : _tokenExpires;

    // ---------------------------------------------------------------- pacing

    /// <summary>Most requests a minute for stream checks while a stream is running.</summary>
    private const int ChecksWhileWatching = 60;

    /// <summary>
    /// Plex's provider allows about 500 requests a minute from one address, streams included, and answers 429 beyond
    /// that, so every request the plugin makes to it in bulk (guide days, stream checks) waits for its turn here.
    /// </summary>
    private static readonly RequestPacer Pacer = new(
        () => Math.Clamp(Cfg.ProviderRequestsPerMinute, 10, 480), () => ActiveStreams.List().Count > 0, ChecksWhileWatching);

    /// <summary>Waits for a stream check's turn.</summary>
    /// <param name="requests">How many requests the check makes.</param>
    /// <param name="ct">Stops the wait.</param>
    public Task WaitToCheckAsync(int requests, CancellationToken ct) => Pacer.WaitAsync(requests, true, ct);

    /// <summary>Plex refused a request, from a check, the guide or a stream: stop the bulk requests for a minute.</summary>
    public static void TooManyRequests()
    {
        if (Pacer.TooMany())
        {
            Activity.Add(ActivityKind.Warning, "Plex says there were too many requests: the stream checks and guide updates wait a minute");
        }
    }

    // ---------------------------------------------------------------- token

    /// <summary>The anonymous token, fetching a new one when there is none, it is older than the set hours, or <paramref name="force"/>.</summary>
    public async Task<string> GetTokenAsync(bool force, CancellationToken ct)
    {
        if (!force && _token != null && _tokenExpires > DateTimeOffset.UtcNow)
        {
            return _token;
        }

        await _tokenLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!force && _token != null && _tokenExpires > DateTimeOffset.UtcNow)
            {
                return _token;
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, Pick(Cfg.TokenUrl, PlexDefaults.TokenUrl));
            AddPlexHeaders(req);
            var http = _httpFactory.CreateClient(NamedClient.Default);
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"plex.tv refused an anonymous token (HTTP {(int)resp.StatusCode})");
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var token = Str(doc.RootElement, "authToken");
            if (string.IsNullOrEmpty(token))
            {
                throw new InvalidOperationException("plex.tv's answer had no authToken");
            }

            var hours = Math.Clamp(Cfg.TokenHours, 1, 48);
            _token = token;
            _tokenExpires = DateTimeOffset.UtcNow.AddHours(hours);
            _logger.LogInformation("Got a new anonymous Plex token (renewed after {Hours} hours)", hours);
            Activity.Add(ActivityKind.Setup, $"Got a new anonymous Plex token (renewed every {hours} hours)");
            return token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private static void AddPlexHeaders(HttpRequestMessage req)
    {
        req.Headers.TryAddWithoutValidation("Accept", "application/json");
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("X-Plex-Product", Product);
        req.Headers.TryAddWithoutValidation("X-Plex-Version", Version);
        req.Headers.TryAddWithoutValidation("X-Plex-Platform", Platform);
        req.Headers.TryAddWithoutValidation("X-Plex-Device", "Linux");
        req.Headers.TryAddWithoutValidation("X-Plex-Client-Identifier", Cfg.ClientId);
    }

    /// <summary>
    /// GET a provider JSON document with the token, paced by <see cref="Pacer"/>. A 401 gets one retry with a
    /// fresh token, a 429 one retry after the wait Plex asks for (at most a minute).
    /// </summary>
    internal static TimeSpan AnswerTimeout { get; set; } = TimeSpan.FromSeconds(30);

    private async Task<(HttpStatusCode Status, string? Body)> GetAsync(string url, CancellationToken ct, string? forwardedFor = null)
    {
        var renewed = false;
        for (var attempt = 0; ; attempt++)
        {
            await Pacer.WaitAsync(1, false, ct).ConfigureAwait(false);
            var token = await GetTokenAsync(renewed, ct).ConfigureAwait(false);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            AddPlexHeaders(req);
            req.Headers.TryAddWithoutValidation("X-Plex-Token", token);
            if (!string.IsNullOrWhiteSpace(forwardedFor))
            {
                // Plex picks the lineup (and which channels may play) from the viewer's address.
                req.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor.Trim());
            }

            var http = _httpFactory.CreateClient(NamedClient.Default);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(AnswerTimeout);
            HttpResponseMessage answer;
            try
            {
                answer = await http.SendAsync(req, wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                if (attempt >= 2)
                {
                    throw new HttpRequestException($"Plex didn't answer within {AnswerTimeout.TotalSeconds:0} seconds (3 tries)", ex);
                }

                _logger.LogWarning("Plex didn't answer within {Seconds} seconds; trying again", AnswerTimeout.TotalSeconds);
                continue;
            }

            using var resp = answer;
            if (resp.StatusCode == HttpStatusCode.Unauthorized && !renewed)
            {
                renewed = true;
                continue;
            }

            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                TooManyRequests();
            }

            if (resp.StatusCode == HttpStatusCode.TooManyRequests && attempt < 2)
            {
                var retry = resp.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(20);
                _logger.LogDebug("Plex asked us to slow down; waiting {Seconds}s", retry.TotalSeconds);
                await Task.Delay(retry > TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : retry, ct).ConfigureAwait(false);
                continue;
            }

            return (resp.StatusCode, resp.IsSuccessStatusCode ? await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false) : null);
        }
    }

    // ---------------------------------------------------------------- channels

    /// <summary>The genre names Plex uses to group channels, by genre rating key.</summary>
    private async Task<Dictionary<string, string>> FetchGenresAsync(RegionSpec region, CancellationToken ct)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var (status, body) = await GetAsync(Provider + "/", ct, region.Ip).ConfigureAwait(false);
            if (body == null)
            {
                _logger.LogDebug("Plex provider root answered HTTP {Status}", (int)status);
                return map;
            }

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("MediaProvider", out var mp) && mp.TryGetProperty("Feature", out var features)
                && features.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in features.EnumerateArray())
                {
                    foreach (var listName in new[] { "GridChannelFilter", "PromotedGridChannelFilter" })
                    {
                        if (f.TryGetProperty(listName, out var list) && list.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var g in list.EnumerateArray())
                            {
                                var key = Str(g, "genreRatingKey");
                                var title = Str(g, "title");
                                if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(title))
                                {
                                    map.TryAdd(key, title);
                                }
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            _logger.LogDebug(ex, "Could not read Plex's genre list");
        }

        return map;
    }

    /// <summary>Every channel in the lineup Plex serves to this server, with its category, logo and stream path.</summary>
    public async Task<(List<PlexChannel> Channels, string Lineup)> FetchChannelsAsync(RegionSpec region, CancellationToken ct)
    {
        var genres = await FetchGenresAsync(region, ct).ConfigureAwait(false);
        var (status, body) = await GetAsync(Provider + "/lineups/plex/channels", ct, region.Ip).ConfigureAwait(false);
        if (body == null)
        {
            throw new HttpRequestException($"Plex's channel list answered HTTP {(int)status}");
        }

        using var doc = JsonDocument.Parse(body);
        var mc = doc.RootElement.GetProperty("MediaContainer");
        var title = Str(mc, "title") ?? "Plex Channels";
        var country = title.LastIndexOf(" in ", StringComparison.OrdinalIgnoreCase) is var i and > 0 ? title[(i + 4)..].Trim() : string.Empty;
        var result = new List<PlexChannel>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var skippedDrm = 0;
        if (mc.TryGetProperty("Channel", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in list.EnumerateArray())
            {
                var gridKey = Str(c, "gridKey");
                var id = Str(c, "id");
                if (string.IsNullOrEmpty(gridKey) || string.IsNullOrEmpty(id) || !seen.Add(gridKey))
                {
                    continue;
                }

                if (c.TryGetProperty("hidden", out var hidden) && hidden.ValueKind == JsonValueKind.True)
                {
                    continue;
                }

                string? part = null;
                var drm = false;
                if (c.TryGetProperty("Media", out var media) && media.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in media.EnumerateArray())
                    {
                        drm |= m.TryGetProperty("drm", out var d) && d.ValueKind == JsonValueKind.True;
                        if (m.TryGetProperty("Part", out var parts) && parts.ValueKind == JsonValueKind.Array)
                        {
                            part ??= parts.EnumerateArray().Select(p => Str(p, "key")).FirstOrDefault(k => !string.IsNullOrEmpty(k));
                        }
                    }
                }

                if (drm)
                {
                    // DRM-protected streams can't be repackaged; leave them out.
                    skippedDrm++;
                    continue;
                }

                if (string.IsNullOrEmpty(part))
                {
                    continue;
                }

                var group = "Plex TV";
                if (c.TryGetProperty("genreRatingKeys", out var gk) && gk.ValueKind == JsonValueKind.Array)
                {
                    foreach (var k in gk.EnumerateArray())
                    {
                        if (k.GetString() is { } key && genres.TryGetValue(key, out var name))
                        {
                            group = name;
                            break;
                        }
                    }
                }

                result.Add(new PlexChannel
                {
                    Key = gridKey,
                    PlexId = id,
                    GridKey = gridKey,
                    PartKey = part,
                    Slug = Str(c, "slug") ?? string.Empty,
                    CallSign = Str(c, "callSign"),
                    Region = region.Code,
                    Country = country,
                    Name = (Str(c, "title") ?? gridKey).Trim(),
                    Number = int.TryParse(Str(c, "vcn"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0,
                    Group = group,
                    Logo = Str(c, "thumb"),
                    Summary = Str(c, "summary"),
                    IsHd = c.TryGetProperty("isHd", out var hd) && hd.ValueKind == JsonValueKind.True
                });
            }
        }

        _logger.LogInformation("{Lineup}: {Count} channels ({Drm} with DRM left out)", title, result.Count, skippedDrm);
        Activity.Add(ActivityKind.Refresh, $"{title}: {result.Count} channels" + (skippedDrm > 0 ? $" ({skippedDrm} DRM-protected left out)" : string.Empty));
        return (result, title);
    }

    // ---------------------------------------------------------------- guide

    public enum GridStatus
    {
        Ok,
        NotFound,
        Failed
    }

    /// <summary>
    /// One channel's guide for one UTC day. Plex answers 404 for channels it has no guide for, and the day's list runs
    /// a little either side of midnight.
    /// </summary>
    public async Task<(GridStatus Status, List<PlexProgramme> Programmes, string? Error)> FetchGridAsync(
        string gridKey, DateOnly day, CancellationToken ct)
    {
        var url = $"{Provider}/grid?channelGridKey={Uri.EscapeDataString(gridKey)}&date={day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
        try
        {
            var (status, body) = await GetAsync(url, ct).ConfigureAwait(false);
            if (status == HttpStatusCode.NotFound)
            {
                return (GridStatus.NotFound, new List<PlexProgramme>(), "HTTP 404");
            }

            if (body == null)
            {
                return (GridStatus.Failed, new List<PlexProgramme>(), $"HTTP {(int)status}");
            }

            return (GridStatus.Ok, ParseGrid(body), null);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException
                                       || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return (GridStatus.Failed, new List<PlexProgramme>(), ex.Message);
        }
    }

    internal static List<PlexProgramme> ParseGrid(string json)
    {
        var list = new List<PlexProgramme>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("MediaContainer", out var mc)
            || !mc.TryGetProperty("Metadata", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var it in items.EnumerateArray())
        {
            if (!it.TryGetProperty("Media", out var media) || media.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var type = Str(it, "type") ?? string.Empty;
            var title = Str(it, "title") ?? "Untitled";
            var show = Str(it, "grandparentTitle");
            var episode = type == "episode" && !string.IsNullOrEmpty(show);
            var tags = new List<string>();
            if (it.TryGetProperty("Genre", out var genres) && genres.ValueKind == JsonValueKind.Array)
            {
                tags = genres.EnumerateArray().Select(g => Str(g, "tag")).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!).ToList();
            }

            foreach (var m in media.EnumerateArray())
            {
                var begins = Long(m, "beginsAt");
                var ends = Long(m, "endsAt");
                if (begins is not > 0 || ends is not > 0 || ends <= begins)
                {
                    continue;
                }

                list.Add(new PlexProgramme
                {
                    Start = DateTimeOffset.FromUnixTimeSeconds(begins.Value),
                    Stop = DateTimeOffset.FromUnixTimeSeconds(ends.Value),
                    Title = episode ? show! : title,
                    SubTitle = episode && title != show ? title : null,
                    Description = Str(it, "summary"),
                    Season = episode ? IntOf(it, "parentIndex") : null,
                    Episode = episode ? IntOf(it, "index") : null,
                    Year = IntOf(it, "year"),
                    IsMovie = type == "movie",
                    Icon = Str(it, "thumb") ?? Str(it, "grandparentThumb"),
                    Category = tags.FirstOrDefault(),
                    Genres = tags,
                    Rating = Str(it, "contentRating")
                });
            }
        }

        return list;
    }

    // ---------------------------------------------------------------- streams

    /// <summary>The channel's HLS master playlist on Plex, with a current token.</summary>
    public async Task<string> GetStreamUrlAsync(PlexChannel channel, bool freshToken, CancellationToken ct)
    {
        var token = await GetTokenAsync(freshToken, ct).ConfigureAwait(false);
        var path = channel.PartKey.StartsWith('/') ? channel.PartKey : "/" + channel.PartKey;
        var url = Provider + path
               + "?X-Plex-Token=" + Uri.EscapeDataString(token)
               + "&X-Plex-Client-Identifier=" + Uri.EscapeDataString(Cfg.ClientId)
               + "&X-Plex-Product=" + Uri.EscapeDataString(Product)
               + "&X-Plex-Version=" + Version
               + "&X-Plex-Platform=" + Platform
               + "&X-Plex-Device=Linux";

        // A channel from another region's lineup only opens with that region's address.
        RegionRouting.Register(url, ChannelStore.RegionOf(Cfg, channel)?.Ip);
        return url;
    }

    // ---------------------------------------------------------------- JSON helpers

    private static string? Str(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v))
        {
            return null;
        }

        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.ToString(),
            _ => null
        };
    }

    private static long? Long(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)
            ? n
            : null;

    private static int? IntOf(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v))
        {
            return null;
        }

        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n))
        {
            return n;
        }

        return v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var s) ? s : null;
    }
}
