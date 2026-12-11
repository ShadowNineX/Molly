using System.Globalization;

namespace Molly.Core.ModIo;

internal readonly record struct ModIoLink(string Slug, long? ModId, long? FileId)
{
    private static readonly Uri Site = new UriBuilder(Uri.UriSchemeHttps, "mod.io").Uri;

    public static string ModPageUrl(string slug) => new Uri(Site, $"g/drg/m/{slug}").AbsoluteUri;

    public static ModIoLink Parse(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || uri.IdnHost is not ("mod.io" or "www.mod.io")
            || !uri.IsDefaultPort
            || uri.UserInfo.Length != 0)
        {
            throw InvalidLink();
        }

        var path = uri.AbsolutePath.TrimEnd('/').Split('/');
        if (path.Length != 5 || path[1] != "g" || path[2] != "drg" || path[3] != "m" || !IsSlug(path[4]))
        {
            throw InvalidLink();
        }

        var fragment = uri.Fragment.TrimStart('#');
        if (fragment.Length == 0 || char.IsAsciiLetter(fragment[0]))
        {
            return new(path[4], null, null);
        }

        var pin = fragment.Split('/');
        if (pin.Length is < 1 or > 2 || !TryReadId(pin[0], out var modId))
        {
            throw InvalidLink();
        }

        if (pin.Length == 1)
        {
            return new(path[4], modId, null);
        }

        return TryReadId(pin[1], out var fileId) ? new(path[4], modId, fileId) : throw InvalidLink();
    }

    internal static bool IsSlug(string slug) =>
        slug.Length is > 0 and <= 200
        && slug.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static bool TryReadId(string input, out long value) =>
        long.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > 0;

    private static ArgumentException InvalidLink() =>
        new("Paste a Deep Rock Galactic mod link from https://mod.io/g/drg/m/.");
}
