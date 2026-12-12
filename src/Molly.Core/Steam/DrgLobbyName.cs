using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Molly.Core.Steam;

internal static partial class DrgLobbyName
{
    internal const string Prefix = "[MODDED]";
    private const string Section = "/Script/FSD.FSDGameUserSettings";
    private const string SectionGroup = "section";
    private const string NameKey = "LocalGameServerName";
    private const string FilteredNameKey = "LocalGameServerNameFiltered";

    public static void Synchronize(string path, string receiptPath, bool applied)
    {
        var saved = File.Exists(receiptPath)
            ? JsonSerializer.Deserialize(File.ReadAllBytes(receiptPath), DeploymentJsonContext.Default.LobbyNameReceipt)
                ?? throw new InvalidDataException("Molly’s Game Server Name backup is invalid.")
            : null;
        if (!applied && saved is null) return;

        var (original, encoding) = ReadSettings(path);
        var name = FindSetting(original, NameKey)?.Groups["value"].Value;
        var filtered = FindSetting(original, FilteredNameKey)?.Groups["value"].Value;
        if (applied)
        {
            var text = original;
            var next = new LobbyNameReceipt(Own(name, saved?.Name), Own(filtered, saved?.FilteredName),
                saved?.AddedSection ?? FindHeading(original) is null, saved?.CreatedFile ?? !File.Exists(path));
            if (next != saved && (next.Name is not null || next.FilteredName is not null))
            {
                var journal = JsonSerializer.SerializeToUtf8Bytes(next, DeploymentJsonContext.Default.LobbyNameReceipt);
                WriteAtomic(receiptPath, journal);
            }

            // DRG can save an edited name with the prefix already present. Keep the edit intact.
            if (!HasTag(name) && next.Name is { } ownName)
                text = SetSetting(text, NameKey, Tagged(ownName.Original));
            if (!HasTag(filtered) && next.FilteredName is { } ownFiltered)
                text = SetSetting(text, FilteredNameKey, Tagged(ownFiltered.Original));
            WriteIfChanged(path, original, text, encoding);
            if (next.Name is null && next.FilteredName is null && saved is not null) File.Delete(receiptPath);
            return;
        }

        RestoreSettings(path, original, encoding, name, filtered, saved);
        File.Delete(receiptPath);
    }

    private static void RestoreSettings(string path, string original, Encoding encoding, string? name,
        string? filtered, LobbyNameReceipt? saved)
    {
        var text = original;
        if (saved?.Name is { } ownedName && HasTag(name))
            text = SetSetting(text, NameKey, RestoreName(name!, ownedName));
        if (saved?.FilteredName is { } ownedFiltered && HasTag(filtered))
            text = SetSetting(text, FilteredNameKey, RestoreName(filtered!, ownedFiltered));
        if (saved?.AddedSection == true) text = RemoveEmptySection(text);
        if (saved?.CreatedFile == true && original.Length != 0 && text.Length == 0)
            File.Delete(path);
        else
            WriteIfChanged(path, original, text, encoding);
    }

    private static LobbyNameValue? Own(string? current, LobbyNameValue? saved)
    {
        if (saved is not null && (HasTag(current) || current == saved.Original))
            return saved;
        return HasTag(current) ? null : new LobbyNameValue(current);
    }

    private static bool HasTag(string? value) =>
        value is not null && InnerValue(value).TrimStart().StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    private static string? RestoreName(string value, LobbyNameValue owned)
    {
        var current = InnerValue(value).TrimStart();
        if (current.TrimEnd() == InnerValue(Tagged(owned.Original)))
            return owned.Original;
        var editedName = current[Prefix.Length..].TrimStart();
        return value.Trim() is ['"', .., '"'] ? $"\"{editedName}\"" : editedName;
    }

    private static string InnerValue(string value)
    {
        var trimmed = value.Trim();
        return trimmed is ['"', .., '"'] ? trimmed[1..^1] : trimmed;
    }

    private static string Tagged(string? original)
    {
        var value = original?.Trim() ?? "";
        var name = InnerValue(value);
        var tagged = name.Length == 0 ? Prefix : $"{Prefix} {name}";
        return value is ['"', .., '"'] ? $"\"{tagged}\"" : tagged;
    }

    private static Match? FindSetting(string text, string key) =>
        Settings(text, key).LastOrDefault();

    private static IEnumerable<Match> Settings(string text, string key)
    {
        var section = "";
        foreach (Match line in SettingLines().Matches(text))
        {
            if (line.Groups[SectionGroup].Success)
                section = line.Groups[SectionGroup].Value.Trim();
            else if (section.Equals(Section, StringComparison.OrdinalIgnoreCase) &&
                line.Groups["key"].Value.Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                yield return line;
        }
    }

    private static string SetSetting(string text, string key, string? value)
    {
        if (FindSetting(text, key) is { } found)
        {
            var lineValue = found.Groups["value"];
            return value is null
                ? text.Remove(found.Index, found.Length)
                : text[..lineValue.Index] + value + text[(lineValue.Index + lineValue.Length)..];
        }

        if (value is null) return text;
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var heading = FindHeading(text);
        if (heading is null)
        {
            var separator = text.Length == 0 || text.EndsWith('\n') ? "" : newline;
            return text + separator + $"[{Section}]{newline}{key}={value}{newline}";
        }

        var insertion = heading.Index + heading.Length;
        var afterHeader = text[insertion - 1] == '\n' ? "" : newline;
        return text.Insert(insertion, $"{afterHeader}{key}={value}{newline}");
    }

    private static Match? FindHeading(string text) => SettingLines().Matches(text).LastOrDefault(line =>
        line.Groups[SectionGroup].Value.Trim().Equals(Section, StringComparison.OrdinalIgnoreCase));

    private static string RemoveEmptySection(string text)
    {
        if (FindHeading(text) is not { } heading) return text;
        var begin = heading.Index + heading.Length;
        var end = SettingLines().Matches(text).FirstOrDefault(line => line.Index >= begin && line.Groups[SectionGroup].Success)
            ?.Index ?? text.Length;
        return text.AsSpan(begin, end - begin).Trim().IsEmpty ? text.Remove(heading.Index, end - heading.Index) : text;
    }

    private static (string Text, Encoding Encoding) ReadSettings(string path)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        if (!File.Exists(path)) return ("", utf8);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Molly cannot update a linked GameUserSettings.ini.");

        try
        {
            using var reader = new StreamReader(path, utf8, detectEncodingFromByteOrderMarks: true);
            return (reader.ReadToEnd(), reader.CurrentEncoding);
        }
        catch (DecoderFallbackException)
        {
            // A single-byte round trip preserves older Unreal files written with the local Windows code page.
            return (File.ReadAllText(path, Encoding.Latin1), Encoding.Latin1);
        }
    }

    private static void WriteIfChanged(string path, string original, string updated, Encoding encoding)
    {
        if (original == updated) return;
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(updated)).ToArray();
        WriteAtomic(path, bytes);
    }

    private static void WriteAtomic(string path, byte[] contents)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
                FileOptions.WriteThrough))
            {
                stream.Write(contents);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    [GeneratedRegex(@"^(?:[ \t]*\[(?<section>[^\r\n\]]+)\][ \t]*|(?<key>[^\r\n;=]+)=(?<value>[^\r\n]*))(?:\r?\n|$)",
        RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex SettingLines();
}

internal sealed record LobbyNameValue(string? Original);

internal sealed record LobbyNameReceipt(LobbyNameValue? Name, LobbyNameValue? FilteredName,
    bool AddedSection, bool CreatedFile);
