using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.PlexTV.Models;
using Jellyfin.Plugin.Shared.Logos;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PlexTV.Services;

/// <summary>
/// Keeps a copy of every channel's logo on disk, in <c>&lt;data&gt;/plextv/logos</c>, so that with programme pictures
/// turned off each programme can show its channel's logo instead of a blank card.
/// <para>
/// The guide gives programmes the logo's file path, not a web address. Jellyfin's Refresh Guide downloads and saves
/// a copy of every programme picture that is a web address (GuideManager.PreCacheImages, one per programme, even
/// when they all share one address), which is what made it slow. A picture that is a file path is used where it is,
/// so a channel's logo is fetched once here and Refresh Guide downloads nothing.
/// </para>
/// Each logo is saved on a 16:9 card with a margin (<see cref="LogoCanvas"/>). File names come from the logo's address
/// (or, for generated logos, the channel name) and the card's version, so a changed logo or look gets a new file and
/// Jellyfin picks it up at its next guide refresh. On Jellyfin 12 a tall card is saved next to it, for films.
/// </summary>
public static class ChannelLogos
{
#if JELLYFIN_10_11
    /// <summary>Jellyfin 10.11 reads only one picture per programme from a guide, so there is no tall card.</summary>
    private static readonly bool[] Shapes = [false];
#else
    private static readonly bool[] Shapes = [false, true];
#endif

    private static readonly ConcurrentDictionary<string, string> Known = new(StringComparer.Ordinal);

    private static string Folder => Path.Combine(Plugin.Instance!.StateFolder, "logos");

    /// <summary>Path of the channel's saved logo, or null when it has not been saved (yet).</summary>
    public static string? PathFor(PlexChannel c) => PathFor(Stem(c, false));

    /// <summary>The channel's logo on its card, or its name when the logo has not been saved (yet).</summary>
    public static byte[] Card(PlexChannel c)
    {
        try
        {
            if (PathFor(c) is { } path)
            {
                return File.ReadAllBytes(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The name will do.
        }

        var name = IconGenerator.GetPng(c.Name);
        return LogoCanvas.Render(name) ?? name;
    }

    /// <summary>Path of the channel's tall card for films, or null when there is none (yet).</summary>
    public static string? TallPathFor(PlexChannel c) => Shapes.Contains(true) ? PathFor(Stem(c, true)) : null;

    private static string? PathFor(string stem)
    {
        if (Known.TryGetValue(stem, out var path))
        {
            return path;
        }

        try
        {
            path = Directory.Exists(Folder) ? Directory.EnumerateFiles(Folder, stem + ".*").FirstOrDefault() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            path = null;
        }

        if (path != null)
        {
            Known[stem] = path;
        }

        return path;
    }

    /// <summary>
    /// Saves any logo not on disk yet and removes logos no channel uses any more. Logos already saved are not
    /// fetched again, so after the first run this costs nothing.
    /// </summary>
    public static async Task SyncAsync(IReadOnlyList<PlexChannel> channels, HttpClient http, ILogger logger, CancellationToken ct)
    {
        Directory.CreateDirectory(Folder);
        var wanted = channels.SelectMany(c => Shapes.Select(tall => Stem(c, tall))).ToHashSet(StringComparer.Ordinal);
        var missing = channels.Where(c => Shapes.Any(tall => PathFor(Stem(c, tall)) == null)).DistinctBy(c => Stem(c, false)).ToList();
        var saved = 0;

        await Parallel.ForEachAsync(
            missing,
            new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
            async (c, token) =>
            {
                var bytes = await GetLogoAsync(c, http, logger, token).ConfigureAwait(false);
                var ext = Extension(bytes);
                if (ext == null)
                {
                    // Plex's logo would not download: the generated one is better than a blank card.
                    bytes = IconGenerator.GetPng(c.Name);
                    ext = ".png";
                }

                foreach (var tall in Shapes)
                {
                    var stem = Stem(c, tall);
                    if (PathFor(stem) != null)
                    {
                        continue;
                    }

                    // On a card with a margin, so every channel's picture looks alike (see LogoCanvas).
                    var card = LogoCanvas.Render(bytes!, tall);
                    var path = Path.Combine(Folder, stem + (card == null ? ext : ".png"));
                    var temp = path + ".tmp";
                    await File.WriteAllBytesAsync(temp, card ?? bytes!, token).ConfigureAwait(false);
                    File.Move(temp, path, true);
                    Known[stem] = path;
                    Interlocked.Increment(ref saved);
                }
            }).ConfigureAwait(false);

        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(Folder))
        {
            var stem = Path.GetFileNameWithoutExtension(file);
            // Kept for two days after they stop being used: Jellyfin's guide points at them until its next refresh.
            var unused = !wanted.Contains(stem) && File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-2);
            if (unused || file.EndsWith(".tmp", StringComparison.Ordinal))
            {
                try
                {
                    File.Delete(file);
                    Known.TryRemove(stem, out _);
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogDebug(ex, "Could not remove old channel logo {File}", file);
                }
            }
        }

        if (saved > 0 || removed > 0)
        {
            logger.LogInformation("Channel logos: saved {Saved}, removed {Removed}", saved, removed);
        }
    }

    private static async Task<byte[]?> GetLogoAsync(PlexChannel c, HttpClient http, ILogger logger, CancellationToken ct)
    {
        var url = c.HasLogo ? GuideImages.Normalize(c.Logo) : null;
        if (!GuideImages.IsWebAddress(url))
        {
            return null;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var resp = await http.GetAsync(url, timeout.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode || resp.Content.Headers.ContentLength is > GuideImages.MaxBytes)
            {
                logger.LogDebug("Channel logo {Url} answered HTTP {Status}", url, (int)resp.StatusCode);
                return null;
            }

            var bytes = await resp.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
            return bytes.Length <= GuideImages.MaxBytes ? bytes : null;
        }
        catch (Exception ex) when ((ex is HttpRequestException or OperationCanceledException) && !ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Could not fetch channel logo {Url}", url);
            return null;
        }
    }

    private static string? Extension(byte[]? bytes)
    {
        if (bytes == null)
        {
            return null;
        }

        return GuideImages.Detect(null, bytes.AsSpan(0, Math.Min(bytes.Length, 16))) switch
        {
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "image/gif" => ".gif",
            "image/webp" => ".webp",
            _ => null,
        };
    }

    /// <summary>File name without extension: from Plex's logo address, or the name for a generated logo.</summary>
    private static string Stem(PlexChannel c, bool tall)
    {
        var source = (c.HasLogo ? "plex|" + GuideImages.Normalize(c.Logo) : $"gen{IconGenerator.Version}|{c.Name}") + $"|card{LogoCanvas.Version}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)), 0, 10).ToLowerInvariant();
        return tall ? hash + "-tall" : hash;
    }
}
