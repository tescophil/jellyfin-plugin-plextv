using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.PlexTV.Configuration;

namespace Jellyfin.Plugin.PlexTV.Services;

/// <summary>Works out the channel numbers sent to Jellyfin, following the numbering settings on the Lineup tab.</summary>
public static partial class ChannelNumbers
{
    /// <summary>
    /// The number of each published channel, by channel key, or an empty map when numbers are off. Numbers set by hand
    /// replace the scheme's.
    /// </summary>
    public static Dictionary<string, string> For(PluginConfiguration cfg, IReadOnlyList<ChannelView> published)
    {
        if (!cfg.ShowChannelNumbers)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        var numbers = SchemeNumbers(cfg, published);
        foreach (var (key, number) in Overrides(cfg))
        {
            if (published.Any(v => v.Channel.Key == key))
            {
                numbers[key] = number;
            }
        }

        return numbers;
    }

    /// <summary>
    /// The numbers the numbering scheme gives the published channels, without numbers set by hand. When two
    /// published channels would get the same Plex number, the first by name keeps it and the others get a sub-number
    /// (50, 50.1, 50.2). Channels Plex gives no number get none.
    /// </summary>
    public static Dictionary<string, string> SchemeNumbers(PluginConfiguration cfg, IReadOnlyList<ChannelView> published)
    {
        var numbers = new Dictionary<string, string>(StringComparer.Ordinal);
        var offset = Math.Max(0, cfg.ChannelNumberOffset);

        if (string.Equals(cfg.ChannelNumbering, ChannelNumberings.Sequential, StringComparison.OrdinalIgnoreCase))
        {
            var i = 0;
            foreach (var v in published
                         .OrderBy(v => v.Channel.Name, StringComparer.InvariantCultureIgnoreCase)
                         .ThenBy(v => v.Channel.Key, StringComparer.Ordinal))
            {
                numbers[v.Channel.Key] = (++i + offset).ToString(CultureInfo.InvariantCulture);
            }

            return numbers;
        }

        foreach (var group in published
                     .Where(v => v.Channel.Number > 0)
                     .GroupBy(v => v.Channel.Number + offset))
        {
            var sub = 0;
            foreach (var v in group
                         .OrderBy(v => v.Channel.Name, StringComparer.InvariantCultureIgnoreCase)
                         .ThenBy(v => v.Channel.Key, StringComparer.Ordinal))
            {
                var main = group.Key.ToString(CultureInfo.InvariantCulture);
                numbers[v.Channel.Key] = sub == 0 ? main : main + "." + sub.ToString(CultureInfo.InvariantCulture);
                sub++;
            }
        }

        return numbers;
    }

    /// <summary>The numbers set by hand, by channel key.</summary>
    public static Dictionary<string, string> Overrides(PluginConfiguration cfg)
    {
        var overrides = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in cfg.ChannelNumberOverrides ?? Array.Empty<string>())
        {
            var eq = (entry ?? string.Empty).LastIndexOf('=');
            if (eq > 0 && IsValid(entry![(eq + 1)..]))
            {
                overrides[entry[..eq].Trim()] = entry[(eq + 1)..].Trim();
            }
        }

        return overrides;
    }

    /// <summary>A channel number typed by hand: a whole number, optionally with a sub-number such as 101.1.</summary>
    public static bool IsValid(string? number) => number is not null && NumberRx().IsMatch(number.Trim());

    [GeneratedRegex(@"^\d{1,5}(\.\d{1,3})?$")]
    private static partial Regex NumberRx();
}
