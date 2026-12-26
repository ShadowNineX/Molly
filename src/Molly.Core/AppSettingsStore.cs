using System.Text.Json;
using System.Text.Json.Serialization;

namespace Molly.Core;

public sealed class AppSettingsChangedException() : InvalidOperationException(
    "Settings changed in another window. Reopen Molly to load the latest settings.");

public sealed class AppSettingsStore(string dataDirectory)
{
    private readonly string _path = Path.Combine(dataDirectory, "settings.json");
    private AppSettings? _saved;
    public bool MigratedLegacySettings { get; private set; }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        MigratedLegacySettings = false;
        _saved = await ReadAsync(_path, cancellationToken);
        if (_saved is not null) return _saved;

        // Import the old top-level preferences before ProfileStore can convert a single profile.
        var legacy = await ReadAsync(Path.Combine(dataDirectory, "profiles.json"), cancellationToken)
            ?? await ReadAsync(Path.Combine(dataDirectory, "profile.json"), cancellationToken);
        // Only fresh installs opt in. Older files can omit either lobby preference.
        if (legacy is null) return new AppSettings { ShowLobbyModList = true, LookupLobbyMods = true };
        await SaveAsync(legacy, cancellationToken);
        MigratedLegacySettings = true;
        return legacy;
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Validate(settings);
        Directory.CreateDirectory(dataDirectory);
        using var writer = new FileStream(_path + ".lock", FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 1, FileOptions.DeleteOnClose);
        if (_saved != await ReadAsync(_path, cancellationToken)) throw new AppSettingsChangedException();

        var temporary = _path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = File.Create(temporary))
                await JsonSerializer.SerializeAsync(stream, settings, SettingsJsonContext.Default.AppSettings, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, _path, overwrite: _saved is not null);
            _saved = settings;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static async Task<AppSettings?> ReadAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await using var stream = File.OpenRead(path);
            var settings = await JsonSerializer.DeserializeAsync(stream, SettingsJsonContext.Default.AppSettings, cancellationToken)
                ?? throw new InvalidDataException($"The saved {Path.GetFileName(path)} is empty.");
            Validate(settings);
            return settings;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"The saved {Path.GetFileName(path)} contains invalid JSON.", ex);
        }
    }

    private static void Validate(AppSettings settings)
    {
        if (!Enum.IsDefined(settings.ShowWhatsNew) || settings.LastOpenedVersion is { Build: < 0 })
            throw new InvalidDataException("Molly’s settings are invalid.");
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;
