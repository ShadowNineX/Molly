using System.Text.Json;
using System.Text.Json.Serialization;

namespace Molly.Core.Profiles;

public sealed class ProfileStore(string dataDirectory)
{
    private readonly string _collectionPath = Path.Combine(dataDirectory, "profiles.json");
    private readonly string _legacyPath = Path.Combine(dataDirectory, "profile.json");

    public async Task<ModProfileCollection> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_collectionPath))
        {
            if (!File.Exists(_legacyPath))
            {
                return ModProfileCollection.CreateDefault();
            }

            await using var oldStream = File.OpenRead(_legacyPath);
            var oldProfile = await JsonSerializer.DeserializeAsync(oldStream, ProfileJsonContext.Default.ModProfile, cancellationToken)
                ?? throw new InvalidDataException("The saved profile is empty.");
            var migrated = ModProfileCollection.CreateDefault(oldProfile);
            await SaveAsync(migrated, cancellationToken);
            return migrated;
        }

        await using var stream = File.OpenRead(_collectionPath);
        var collection = await JsonSerializer.DeserializeAsync(stream, ProfileJsonContext.Default.ModProfileCollection, cancellationToken);
        if (collection?.Profiles is null || collection.Profiles.Count == 0 ||
            collection.Profiles.Any(profile => profile.Id == Guid.Empty || profile.Mods is null || string.IsNullOrWhiteSpace(profile.Name)) ||
            collection.Profiles.Select(profile => profile.Id).Distinct().Count() != collection.Profiles.Count ||
            !collection.Profiles.Any(profile => profile.Id == collection.ActiveProfileId))
        {
            throw new InvalidDataException("The saved profile library is invalid.");
        }

        return collection;
    }

    public async Task SaveAsync(ModProfileCollection collection, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(dataDirectory);
        var temporaryPath = _collectionPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = File.Create(temporaryPath))
            {
                await JsonSerializer.SerializeAsync(stream, collection, ProfileJsonContext.Default.ModProfileCollection, cancellationToken);
            }

            File.Move(temporaryPath, _collectionPath, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(ModProfile))]
[JsonSerializable(typeof(ModProfileCollection))]
internal sealed partial class ProfileJsonContext : JsonSerializerContext;
