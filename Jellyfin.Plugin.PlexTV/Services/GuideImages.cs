using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.PlexTV.Services;

/// <summary>
/// Programme pictures in Plex's guide come from many partner image hosts, and two kinds of them fail when Jellyfin
/// pre-caches the guide ("Unable to pre-cache ..."):
/// <list type="bullet">
/// <item>Addresses escaped twice: <c>%2520</c> for a space, or <c>url=https%253A%252F%252F...</c> for an image
/// resizer. The host then answers 403 or 400. <see cref="Normalize"/> undoes the extra escaping.</item>
/// <item>Hosts (mostly S3 and CloudFront) that send the picture as <c>binary/octet-stream</c> rather than
/// <c>image/jpeg</c>. Jellyfin refuses anything that is not <c>image/*</c>, so the guide points those pictures at
/// <c>/PlexTV/image</c>, which fetches the picture and sends it with the right type (see <see cref="Detect"/>).</item>
/// </list>
/// Proxied addresses carry a signature made with the plugin's access key, so the endpoint only fetches pictures the
/// plugin itself put in the guide.
/// </summary>
public static partial class GuideImages
{
    /// <summary>Largest picture the proxy will pass on.</summary>
    public const int MaxBytes = 10 * 1024 * 1024;

    [GeneratedRegex("%25(?=[0-9A-Fa-f]{2})")]
    private static partial Regex DoubleEscaped();

    /// <summary>Undoes escaping applied twice ("%2520" becomes "%20"); other addresses come back unchanged.</summary>
    public static string? Normalize(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return url;
        }

        url = url.Trim();
        for (var i = 0; i < 3 && url.Contains("%25", StringComparison.Ordinal) && DoubleEscaped().IsMatch(url); i++)
        {
            url = DoubleEscaped().Replace(url, "%");
        }

        return url;
    }

    /// <summary>True for an absolute http(s) address, the only kind the proxy fetches.</summary>
    public static bool IsWebAddress(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp);

    /// <summary>The guide's address for a programme picture: through the plugin, so Jellyfin always gets an image type.</summary>
    public static string ProxyUrl(string baseUrl, string accessKey, string url) =>
        $"{baseUrl}/PlexTV/image?u={Uri.EscapeDataString(url)}&s={Sign(accessKey, url)}";

    public static string Sign(string accessKey, string url)
    {
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(accessKey ?? string.Empty), Encoding.UTF8.GetBytes(url));
        return Convert.ToHexString(mac, 0, 16).ToLowerInvariant();
    }

    public static bool SignatureOk(string accessKey, string? url, string? signature)
    {
        if (string.IsNullOrEmpty(accessKey) || string.IsNullOrEmpty(url) || string.IsNullOrEmpty(signature))
        {
            return false;
        }

        var expected = Encoding.ASCII.GetBytes(Sign(accessKey, url));
        var actual = Encoding.ASCII.GetBytes(signature.ToLowerInvariant());
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    /// <summary>
    /// The image type to send: the host's own when it is an image type, otherwise read from the picture's first
    /// bytes. Null when the data is not a picture (an error page, say), so Jellyfin skips it.
    /// </summary>
    public static string? Detect(string? hostType, ReadOnlySpan<byte> head)
    {
        if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (head.Length >= 8 && head[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
        {
            return "image/png";
        }

        if (head.Length >= 6 && head[0] == 'G' && head[1] == 'I' && head[2] == 'F' && head[3] == '8')
        {
            return "image/gif";
        }

        if (head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) && head.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            return "image/webp";
        }

        if (head.Length >= 2 && head[0] == 'B' && head[1] == 'M')
        {
            return "image/bmp";
        }

        // AVIF/HEIF and anything else we don't sniff: trust the host if it says it is an image.
        return hostType != null && hostType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? hostType : null;
    }
}
