using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Jellyfin.Plugin.PlexTV.Configuration;
using Jellyfin.Plugin.PlexTV.Models;
using Jellyfin.Plugin.Shared.Guide;

namespace Jellyfin.Plugin.PlexTV.Services;

/// <summary>Produces the M3U playlist and XMLTV guide that Jellyfin's Live TV consumes.</summary>
public class PlaylistBuilder
{
    private readonly ChannelStore _store;
    private readonly GuideCache _guide;

    public PlaylistBuilder(ChannelStore store, GuideCache guide)
    {
        _store = store;
        _guide = guide;
    }

    /// <summary>tvg-id used in both the playlist and the guide so Jellyfin can match them.</summary>
    public static string TvgId(PlexChannel c) => "plextv-" + c.Key;

    /// <summary>A channel's stream address. Jellyfin makes its own channel id from it.</summary>
    public static string StreamUrl(string baseUrl, PluginConfiguration cfg, PlexChannel c) =>
        $"{baseUrl}/PlexTV/live/{Uri.EscapeDataString(c.Key)}.ts?key={Uri.EscapeDataString(cfg.AccessKey)}";

    public string BuildM3u(string baseUrl, PluginConfiguration cfg)
    {
        var guideUrl = $"{baseUrl}/PlexTV/guide.xml?key={Uri.EscapeDataString(cfg.AccessKey)}";
        var sb = new StringBuilder();
        sb.Append("#EXTM3U x-tvg-url=\"").Append(Attr(guideUrl)).Append("\"\n");

        var visible = _store.GetVisible(cfg);
        var numbers = ChannelNumbers.For(cfg, visible);
        foreach (var v in visible)
        {
            var c = v.Channel;
            sb.Append("#EXTINF:-1 tvg-id=\"").Append(Attr(TvgId(c))).Append('"');
            if (numbers.TryGetValue(c.Key, out var number))
            {
                sb.Append(" tvg-chno=\"").Append(Attr(number)).Append('"');
            }

            sb.Append(" tvg-name=\"").Append(Attr(c.Name)).Append('"');
            sb.Append(" tvg-logo=\"").Append(Attr(LogoOf(baseUrl, c))).Append('"');

            sb.Append(" group-title=\"").Append(Attr(v.Group)).Append("\",").Append(M3uName(c.Name)).Append('\n');
            // A continuous .ts feed the plugin builds from Plex's HLS, which Jellyfin can buffer, share and record.
            sb.Append(StreamUrl(baseUrl, cfg, c)).Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>
    /// The name after the comma in #EXTINF. When no channel number is sent, Jellyfin reads a leading number
    /// in the name ("24 Hour Movies") as the channel number and cuts it from the name. A no-break space after
    /// that first word stops it, and looks the same.
    /// </summary>
    private static string M3uName(string name)
    {
        name = name.Replace(',', ' ').Trim();
        var space = name.IndexOf(' ', StringComparison.Ordinal);
        if (space > 0 && double.TryParse(name.AsSpan(0, space).Trim('.'), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out _))
        {
            name = string.Concat(name.AsSpan(0, space), "\u00A0", name.AsSpan(space + 1));
        }

        return name;
    }

    /// <summary>Plex's logo, or a generated one (initials on a colour) when Plex has none.</summary>
    private static string LogoOf(string baseUrl, PlexChannel c) =>
        c.HasLogo
            ? GuideImages.Normalize(c.Logo)!
            : $"{baseUrl}/PlexTV/icon/{Uri.EscapeDataString(c.Key)}.png?v={IconGenerator.Version}";

    /// <summary>The category that puts a programme in Jellyfin's Movies section.</summary>
    private static readonly string FilmWord = new SectionWords().Movie;

    public string BuildXmltv(string baseUrl, PluginConfiguration cfg)
    {
        var tv = new XElement("tv", new XAttribute("generator-info-name", "Jellyfin Plex TV plugin"));
        var visible = _store.GetVisible(cfg);

        foreach (var v in visible)
        {
            var c = v.Channel;
            tv.Add(new XElement(
                "channel",
                new XAttribute("id", Clean(TvgId(c))),
                new XElement("display-name", Clean(c.Name)),
                new XElement("icon", new XAttribute("src", Clean(LogoOf(baseUrl, c))))));
        }

        foreach (var v in visible)
        {
            var c = v.Channel;
            var programmes = _guide.ProgrammesFor(c, cfg);
            var categories = ProgrammeKinds.Categorise(c.Name, v.Group, programmes.Select(Facts).ToList());
            for (var i = 0; i < programmes.Count; i++)
            {
                var p = programmes[i];
                var prog = new XElement(
                    "programme",
                    new XAttribute("start", Stamp(p.Start)),
                    new XAttribute("stop", Stamp(p.Stop)),
                    new XAttribute("channel", Clean(TvgId(c))),
                    new XElement("title", new XAttribute("lang", "en"), Clean(p.Title)));

                if (!string.IsNullOrWhiteSpace(p.SubTitle))
                {
                    prog.Add(new XElement("sub-title", new XAttribute("lang", "en"), Clean(p.SubTitle)));
                }

                if (!string.IsNullOrWhiteSpace(p.Description))
                {
                    prog.Add(new XElement("desc", new XAttribute("lang", "en"), Clean(p.Description)));
                }

                foreach (var category in categories[i])
                {
                    prog.Add(new XElement("category", new XAttribute("lang", "en"), Clean(category)));
                }

                if (p.Year is > 1800)
                {
                    prog.Add(new XElement("date", p.Year.Value.ToString(CultureInfo.InvariantCulture)));
                }

                if (cfg.GuideProgrammePictures && !string.IsNullOrEmpty(p.Icon))
                {
                    // Through /PlexTV/image, with any double escaping undone (see GuideImages).
                    var picture = GuideImages.Normalize(Clean(p.Icon))!;
                    var src = GuideImages.IsWebAddress(picture) && !string.IsNullOrEmpty(cfg.AccessKey)
                        ? GuideImages.ProxyUrl(baseUrl, cfg.AccessKey, picture)
                        : picture;
                    prog.Add(new XElement("icon", new XAttribute("src", src)));
                }
                else if (!cfg.GuideProgrammePictures && ChannelLogos.PathFor(c) is { } logo)
                {
                    // The channel's logo instead of a blank card. A file path, not a web address, so Jellyfin's
                    // Refresh Guide uses the saved file and downloads nothing per programme (see ChannelLogos).
                    // A film's main picture is the tall card, for Jellyfin's Movies list, and the 16:9 one is its
                    // thumbnail ("still"), which Jellyfin uses where it shows wide cards.
                    var tall = categories[i].Contains(FilmWord) ? ChannelLogos.TallPathFor(c) : null;
                    prog.Add(new XElement("icon", new XAttribute("src", tall ?? logo)));
                    if (tall != null)
                    {
                        prog.Add(new XElement("image", new XAttribute("type", "still"), logo));
                    }
                }

                if (p.Season.HasValue && p.Episode.HasValue && p.Season > 0 && p.Episode > 0)
                {
                    // Jellyfin only reads xmltv_ns (zero-based "season.episode.part"); it skips "onscreen".
                    prog.Add(new XElement(
                        "episode-num",
                        new XAttribute("system", "xmltv_ns"),
                        string.Create(CultureInfo.InvariantCulture, $"{p.Season - 1}.{p.Episode - 1}.")));
                    prog.Add(new XElement(
                        "episode-num",
                        new XAttribute("system", "onscreen"),
                        $"S{p.Season}E{p.Episode}"));
                }

                if (!string.IsNullOrWhiteSpace(p.Rating))
                {
                    prog.Add(new XElement("rating", new XElement("value", Clean(p.Rating))));
                }

                tv.Add(prog);
            }
        }

        return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" + tv.ToString();
    }

    private static ProgrammeFacts Facts(PlexProgramme p)
    {
        // Guides saved by an earlier version only have the first genre.
        var genres = p.Genres.Count > 0 ? p.Genres : string.IsNullOrWhiteSpace(p.Category) ? new List<string>() : new List<string> { p.Category };
        return new ProgrammeFacts(p.Title, genres, (p.Stop - p.Start).TotalMinutes, p.IsMovie, !p.IsMovie && (p.Episode.HasValue || !string.IsNullOrWhiteSpace(p.SubTitle)), p.Year);
    }

    private static string Stamp(DateTimeOffset t) =>
        t.UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + " +0000";

    private static string Attr(string value) => value.Replace('"', '\'').Replace('\n', ' ').Replace('\r', ' ');

    /// <summary>Strips characters XML cannot represent.</summary>
    private static string Clean(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (ch == '\t' || ch == '\n' || ch == '\r' || (ch >= 0x20 && ch <= 0xD7FF) || (ch >= 0xE000 && ch <= 0xFFFD)
                || char.IsSurrogate(ch))
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }
}
