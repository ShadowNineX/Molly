using System.Globalization;

namespace Molly.Core.Updates;

public sealed record ChangelogEntry(string VersionNumber, string Date, IReadOnlyList<string> Changes)
{
    public string Title => $"Version {VersionNumber}";
}

public sealed record WhatsNew(IReadOnlyList<ChangelogEntry> Releases)
{
    public IReadOnlyList<ChangelogEntry> VisibleReleases(bool includeOlder) =>
        includeOlder ? Releases : [Releases[0]];

    public static WhatsNew? ForVersion(Version version)
    {
        using var stream = typeof(WhatsNew).Assembly.GetManifestResourceStream("Molly.CHANGELOG.md");
        if (stream is null) return null;
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd(), version);
    }

    // CHANGELOG.md uses version headings and one plain Markdown list per release.
    // Begin at the installed version, even if a development build includes upcoming changes.
    internal static WhatsNew? Parse(string markdown, Version installed)
    {
        if (installed.Build < 0) return null;
        var current = new Version(installed.Major, installed.Minor, installed.Build);
        var entries = new List<ChangelogEntry>();
        List<string>? changes = null;
        Version? last = null;
        using var reader = new StringReader(markdown);
        while (reader.ReadLine() is { } line)
        {
            line = line.Trim();
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                changes = null;
                var heading = line[3..].Trim().Split(" - ", 2);
                var number = heading[0].Trim('[', ']').TrimStart('v');
                if (!Version.TryParse(number, out var version) || version.Build < 0 || version.Revision >= 0 ||
                    (last is null ? version != current : version >= last)) continue;

                last = version;
                var date = heading.Length == 2 && DateOnly.TryParseExact(heading[1], "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                    ? day.ToString("MMM d, yyyy", CultureInfo.InvariantCulture) : "";
                changes = [];
                entries.Add(new ChangelogEntry(version.ToString(3), date, changes));
            }
            else if (changes is not null && line is ['-' or '*', ' ', ..] && line.Length > 2)
            {
                changes.Add(line[2..].Trim());
            }
        }

        if (entries.Count == 0 || entries[0].Changes.Count == 0) return null;
        entries.RemoveAll(entry => entry.Changes.Count == 0);
        return new WhatsNew(entries);
    }
}
