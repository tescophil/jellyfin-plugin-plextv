using System.Collections.Concurrent;

namespace Jellyfin.Plugin.PlexTV.Services;

/// <summary>
/// Plex only opens a channel's playlists for viewers in a country whose lineup has it ("Channel not available in
/// current location"). For channels from another region the plugin sends that region's IP address as
/// X-Forwarded-For, as it does for the lineup. The stream URL is made in one place but fetched in several (stream
/// checks, the feeder's master and variant playlists), so the address is remembered here per Plex part and added
/// to every request for that part's playlists. Segments come from other hosts and get nothing.
/// </summary>
public static class RegionRouting
{
    private const string PartsPath = "/library/parts/";

    private static readonly ConcurrentDictionary<string, string> Ips = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Remembers the address to send for this stream URL's part; null = this server's own location.</summary>
    public static void Register(string url, string? ip)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || KeyOf(uri) is not { } key)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(ip))
        {
            Ips.TryRemove(key, out _);
        }
        else
        {
            Ips[key] = ip.Trim();
        }
    }

    /// <summary>Adds X-Forwarded-For when the request is for a part registered with another region's address.</summary>
    public static void Apply(HttpRequestMessage req)
    {
        if (req.RequestUri is { IsAbsoluteUri: true } uri && KeyOf(uri) is { } key && Ips.TryGetValue(key, out var ip))
        {
            req.Headers.Remove("X-Forwarded-For");
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", ip);
        }
    }

    /// <summary>"host|part id" for /library/parts/{id}.m3u8 and /library/parts/{id}/variant.m3u8.</summary>
    private static string? KeyOf(Uri uri)
    {
        var path = uri.AbsolutePath;
        if (!path.StartsWith(PartsPath, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var rest = path[PartsPath.Length..];
        var end = rest.IndexOfAny(new[] { '/', '.' });
        var id = end < 0 ? rest : rest[..end];
        return id.Length == 0 ? null : uri.Host + "|" + id;
    }
}
