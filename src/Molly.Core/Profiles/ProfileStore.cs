using System.Text.Json;
using System.Text.Json.Serialization;

namespace Molly.Core.Profiles;

public sealed class ProfileStore(string dataDirectory)
{
    private readonly string _collectionPath = Path.Combine(dataDirectory, "profiles.json");
    private readonly string _legacyPath = Path.Combine(dataDirectory, "profile.json");

    public async Task<ModProfileCollection> LoadAsync(CancellationToken cancellationToken = default)
    {
        var collection = await ReadAsync<ModProfileCollection>(_collectionPath, cancellationToken);
        if (collection is not null)
        {
            Validate(collection);
            return collection;
        }

        var legacy = await ReadAsync<ModProfile>(_legacyPath, cancellationToken);
        var migrated = ModProfileCollection.CreateDefault(legacy);
        if (legacy is not null) await SaveAsync(migrated, cancellationToken);
        return migrated;
    }

    // Only a missing file permits fallback. A locked or unreadable library must stay intact.
    private static async Task<T?> ReadAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await using var stream = File.OpenRead(path);
            var metadata = ProfileJsonContext.Default.Options.GetTypeInfo<T>();
            return await JsonSerializer.DeserializeAsync(stream, metadata, cancellationToken)
                ?? throw new InvalidDataException($"The saved {Path.GetFileName(path)} is empty.");
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"The saved {Path.GetFileName(path)} contains invalid JSON.", exception);
        }
    }

    private static void Validate(ModProfileCollection collection)
    {
        if (collection.Profiles is null || collection.AppliedProfile is { } applied &&
            (string.IsNullOrWhiteSpace(applied.GamePakPath) || string.IsNullOrWhiteSpace(applied.Name)))
        {
            throw new InvalidDataException("The saved profile library is invalid.");
        }

        var profiles = new HashSet<Guid>();
        foreach (var profile in collection.Profiles)
        {
            if (profile is null || profile.Id == Guid.Empty || !profiles.Add(profile.Id) ||
                string.IsNullOrWhiteSpace(profile.Name) || profile.Mods is null)
                throw new InvalidDataException("The library contains an invalid profile.");

            var mods = new HashSet<Guid>();
            foreach (var mod in profile.Mods)
            {
                if (mod is null || mod.Id == Guid.Empty || !mods.Add(mod.Id) ||
                    string.IsNullOrWhiteSpace(mod.Name) || string.IsNullOrWhiteSpace(mod.ArchivePath))
                    throw new InvalidDataException("The saved profile contains an invalid mod.");
            }
        }

        if (!profiles.Contains(collection.ActiveProfileId))
            throw new InvalidDataException("The active profile is missing from the library.");
    }

    public async Task SaveAsync(ModProfileCollection collection, CancellationToken cancellationToken = default)
    {
        Validate(collection);
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(dataDirectory);
        var temporaryPath = _collectionPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = File.Create(temporaryPath))
            {
                await JsonSerializer.SerializeAsync(stream, collection, ProfileJsonContext.Default.ModProfileCollection, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, _collectionPath, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(ModProfile))]
[JsonSerializable(typeof(ModProfileCollection))]
internal sealed partial class ProfileJsonContext : JsonSerializerContext;
