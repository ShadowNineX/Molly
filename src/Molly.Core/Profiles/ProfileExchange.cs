using System.Text.Json;
using System.Text.Json.Serialization;

namespace Molly.Core.Profiles;

public sealed record SharedProfile(string Name, IReadOnlyList<SharedProfileMod> Mods);

public sealed record SharedProfileMod(
    [property: JsonRequired] string Name,
    [property: JsonRequired] bool Enabled,
    long? ModIoId,
    long? ModIoFileId,
    string? Version,
    string? ArchiveFileName,
    long[]? RequiredModIoIds,
    string? ArchiveSha256);

public static class ProfileExchange
{
    private const int SchemaVersion = 1;

    public static Task WriteAsync(Stream destination, ModProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var mods = profile.Mods ?? throw new InvalidDataException("The profile needs a mod list.");
        var file = new SharedProfileFile(SchemaVersion, profile.Name, mods.Select(CreateReference).ToArray());
        ValidateAndNormalize(file);
        return JsonSerializer.SerializeAsync(destination, file, SharedProfileJsonContext.Default.SharedProfileFile,
            cancellationToken);
    }

    public static async Task<SharedProfile> ReadAsync(Stream source, CancellationToken cancellationToken = default)
    {
        SharedProfileFile file;
        try
        {
            file = await JsonSerializer.DeserializeAsync(source, SharedProfileJsonContext.Default.SharedProfileFile,
                cancellationToken) ?? throw new InvalidDataException("The shared profile is empty.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The file is missing required fields or contains invalid Molly profile JSON.",
                exception);
        }

        ValidateAndNormalize(file);
        return new SharedProfile(file.Name, file.Mods);
    }

    internal static SharedProfileMod CreateReference(ProfileMod mod)
    {
        if (mod is null) throw new InvalidDataException("The profile contains an empty mod entry.");

        string? fileName = null;
        string? hash = null;
        if (mod.ModIoId is null && mod.ModIoFileId is null)
        {
            var path = mod.ArchivePath ?? string.Empty;
            var cachedFileName = path[(path.LastIndexOfAny(['\\', '/']) + 1)..];
            var extension = Path.GetExtension(cachedFileName);
            var readableFileName = mod.Name + extension;
            fileName = IsArchiveFileName(readableFileName) ? readableFileName : cachedFileName;

            var cachedStem = Path.GetFileNameWithoutExtension(cachedFileName);
            const string cachePrefix = "local-";
            if (cachedStem.StartsWith(cachePrefix, StringComparison.OrdinalIgnoreCase) &&
                cachedStem.Length == cachePrefix.Length + 64)
            {
                var cachedHash = cachedStem[cachePrefix.Length..];
                if (IsSha256(cachedHash)) hash = cachedHash;
            }
        }

        return new SharedProfileMod(mod.Name, mod.Enabled, mod.ModIoId, mod.ModIoFileId, mod.Version, fileName,
            mod.RequiredModIoIds, hash);
    }

    private static void ValidateAndNormalize(SharedProfileFile file)
    {
        if (file.SchemaVersion != SchemaVersion)
        {
            throw new InvalidDataException($"Molly cannot open shared profile format version {file.SchemaVersion}.");
        }

        if (string.IsNullOrWhiteSpace(file.Name) || file.Name.Length > 64 || file.Name.Any(char.IsControl))
        {
            throw new InvalidDataException("A shared profile needs a name with 1 to 64 characters.");
        }

        if (file.Mods is null)
        {
            throw new InvalidDataException("The shared profile needs a mod list.");
        }

        var modIoIds = new HashSet<long>();
        var archiveNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var archiveHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < file.Mods.Length; index++)
        {
            var entry = $"Shared profile mod {index + 1}";
            var mod = ValidateMod(file.Mods[index], entry);
            if (mod.ModIoId is not null || mod.ModIoFileId is not null)
            {
                ValidateModIoReference(mod, entry, modIoIds);
            }
            else
            {
                file.Mods[index] = ValidateLocalReference(mod, entry, archiveNames, archiveHashes);
            }
        }
    }

    private static SharedProfileMod ValidateMod(SharedProfileMod? mod, string entry)
    {
        if (mod is null || string.IsNullOrWhiteSpace(mod.Name) || mod.Name.Any(char.IsControl))
        {
            throw new InvalidDataException($"{entry} needs a name.");
        }

        if (mod.RequiredModIoIds is { } dependencies &&
            (dependencies.Any(id => id <= 0) || dependencies.Distinct().Count() != dependencies.Length))
        {
            throw new InvalidDataException($"{entry} needs unique, positive mod.io dependency IDs.");
        }

        return mod;
    }

    private static void ValidateModIoReference(SharedProfileMod mod, string entry, HashSet<long> modIoIds)
    {
        if (mod.ModIoId is not > 0 || mod.ModIoFileId is not > 0)
        {
            throw new InvalidDataException($"{entry} needs positive mod.io mod and file IDs.");
        }

        if (mod.ArchiveFileName is not null || mod.ArchiveSha256 is not null)
        {
            throw new InvalidDataException($"{entry} includes both a mod.io reference and a local archive reference.");
        }

        if (!modIoIds.Add(mod.ModIoId.Value))
        {
            throw new InvalidDataException($"{entry} repeats mod.io mod {mod.ModIoId.Value}.");
        }
    }

    private static SharedProfileMod ValidateLocalReference(SharedProfileMod mod, string entry,
        HashSet<string> archiveNames, HashSet<string> archiveHashes)
    {
        if (mod.ArchiveFileName is not { } archiveFileName || !IsArchiveFileName(archiveFileName))
        {
            throw new InvalidDataException($"{entry} needs a .pak or .zip filename without directories.");
        }

        if (mod.ArchiveSha256 is not { } hash)
        {
            if (!archiveNames.Add(archiveFileName))
            {
                throw new InvalidDataException($"{entry} repeats a local archive filename without a hash.");
            }

            return mod;
        }

        if (!IsSha256(hash))
        {
            throw new InvalidDataException($"{entry} needs a SHA-256 hash with 64 hexadecimal characters.");
        }

        if (!archiveHashes.Add(hash))
        {
            throw new InvalidDataException($"{entry} repeats a local archive hash.");
        }

        return mod with { ArchiveSha256 = hash.ToLowerInvariant() };
    }

    internal static bool IsSha256(string hash) => hash.Length == 64 && hash.All(char.IsAsciiHexDigit);

    internal static bool IsArchiveFileName(string name)
    {
        if (name.Length is 0 or > 255 || name.Trim() != name || name.Any(char.IsControl) ||
            name.AsSpan().ContainsAny("<>:\"/\\|?*"))
        {
            return false;
        }

        var extension = Path.GetExtension(name);
        if (extension.Length == name.Length ||
            !(extension.Equals(".pak", StringComparison.OrdinalIgnoreCase) ||
              extension.Equals(".zip", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        // Windows treats a device basename as reserved even before an extension.
        var deviceName = name[..name.IndexOf('.')].TrimEnd().ToUpperInvariant();
        return deviceName is not ("CON" or "PRN" or "AUX" or "NUL") &&
            !(deviceName.Length == 4 && deviceName[3] is >= '1' and <= '9' or '¹' or '²' or '³' &&
              (deviceName.StartsWith("COM", StringComparison.Ordinal) || deviceName.StartsWith("LPT", StringComparison.Ordinal)));
    }
}

internal sealed record SharedProfileFile(
    [property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] string Name,
    [property: JsonRequired] SharedProfileMod[] Mods);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(SharedProfileFile))]
internal sealed partial class SharedProfileJsonContext : JsonSerializerContext;
