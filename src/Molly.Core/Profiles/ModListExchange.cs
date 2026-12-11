using System.Globalization;
using System.Text;
using Molly.Core.ModIo;

namespace Molly.Core.Profiles;

public sealed record SharedModListEntry(string? ModIoUrl, long? ModIoId, string? ArchiveFileName, string? ArchiveSha256);

public static class ModListExchange
{
    private const string ModIoPrefix = "modio:";
    private const string LocalPrefix = "local:";

    public static async Task WriteAsync(Stream destination, IEnumerable<ProfileMod> mods,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mods);
        cancellationToken.ThrowIfCancellationRequested();
        var lines = mods.Select(FormatEntry).ToArray();
        await using var writer = new StreamWriter(destination, new UTF8Encoding(false, true), leaveOpen: true)
        {
            NewLine = "\n"
        };

        foreach (var line in lines)
        {
            await writer.WriteLineAsync(line.AsMemory(), cancellationToken);
        }

        await writer.FlushAsync(cancellationToken);
    }

    public static async Task<IReadOnlyList<SharedModListEntry>> ReadAsync(Stream source,
        CancellationToken cancellationToken = default)
    {
        using var reader = new StreamReader(source, new UTF8Encoding(true, true), detectEncodingFromByteOrderMarks: false,
            leaveOpen: true);
        try
        {
            return await ReadEntriesAsync(reader, cancellationToken);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("The mod list needs to be a valid UTF-8 text file.", exception);
        }
    }

    public static async Task<IReadOnlyList<SharedModListEntry>> ReadTextAsync(string text,
        CancellationToken cancellationToken = default)
    {
        using var reader = new StringReader(text);
        return await ReadEntriesAsync(reader, cancellationToken);
    }

    private static async Task<IReadOnlyList<SharedModListEntry>> ReadEntriesAsync(TextReader reader,
        CancellationToken cancellationToken)
    {
        var entries = new List<SharedModListEntry>();
        var lineNumber = 0;
        while (await reader.ReadLineAsync(cancellationToken) is { } rawLine)
        {
            lineNumber++;
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#') continue;

            entries.Add(ParseEntry(line, lineNumber));
        }

        return entries;
    }

    private static string FormatEntry(ProfileMod mod, int index)
    {
        if (mod is null) throw new InvalidDataException($"Mod list entry {index + 1} is empty.");

        if (mod.ModIoUrl is { } url && TryParseLink(url, out var link)) return ModIoLink.ModPageUrl(link.Slug);
        if (mod.ModIoId is > 0) return ModIoPrefix + mod.ModIoId.Value.ToString(CultureInfo.InvariantCulture);

        var reference = ProfileExchange.CreateReference(mod);
        if (reference.ArchiveFileName is not { } archiveFileName || !ProfileExchange.IsArchiveFileName(archiveFileName))
        {
            throw new InvalidDataException($"Mod list entry {index + 1} needs a DRG mod.io link, a positive mod.io ID, or a .pak or .zip filename.");
        }

        var hash = reference.ArchiveSha256?.ToLowerInvariant() ?? "-";
        return $"{LocalPrefix}{hash}:{archiveFileName}";
    }

    private static SharedModListEntry ParseEntry(string line, int lineNumber)
    {
        if (line.StartsWith(ModIoPrefix, StringComparison.OrdinalIgnoreCase))
        {
            if (!long.TryParse(line.AsSpan(ModIoPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            {
                throw new InvalidDataException($"Mod list line {lineNumber} needs a positive mod.io ID after modio:.");
            }

            return new SharedModListEntry(null, id, null, null);
        }

        if (line.StartsWith(LocalPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return ParseLocalEntry(line, lineNumber);
        }

        if (!TryParseLink(line, out var link))
        {
            throw new InvalidDataException($"Mod list line {lineNumber} needs a Deep Rock Galactic mod.io link or a Molly archive reference.");
        }

        var url = ModIoLink.ModPageUrl(link.Slug);
        if (link.ModId is long modId) url += string.Create(CultureInfo.InvariantCulture, $"#{modId}");
        if (link.FileId is long fileId) url += string.Create(CultureInfo.InvariantCulture, $"/{fileId}");

        return new SharedModListEntry(url, null, null, null);
    }

    private static SharedModListEntry ParseLocalEntry(string line, int lineNumber)
    {
        var separator = line.IndexOf(':', LocalPrefix.Length);
        if (separator < 0)
        {
            throw new InvalidDataException($"Mod list line {lineNumber} needs an archive reference in local:hash:filename form.");
        }

        var hash = line[LocalPrefix.Length..separator];
        var fileName = line[(separator + 1)..];
        if (!ProfileExchange.IsArchiveFileName(fileName))
        {
            throw new InvalidDataException($"Mod list line {lineNumber} needs a .pak or .zip filename without directories.");
        }

        if (hash != "-" && !ProfileExchange.IsSha256(hash))
        {
            throw new InvalidDataException($"Mod list line {lineNumber} needs a 64-digit hexadecimal SHA-256 hash or a dash.");
        }

        return new SharedModListEntry(null, null, fileName, hash == "-" ? null : hash.ToLowerInvariant());
    }

    private static bool TryParseLink(string value, out ModIoLink link)
    {
        try
        {
            link = ModIoLink.Parse(value);
            return true;
        }
        catch (ArgumentException)
        {
            link = default;
            return false;
        }
    }
}
