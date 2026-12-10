using System.Text.Json;
using System.Text.Json.Serialization;

namespace Molly.Core.Profiles;

public sealed class ProfileStore(string dataDirectory)
{
    private readonly string _profilePath = Path.Combine(dataDirectory, "profile.json");

    public async Task<ModProfile> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_profilePath))
        {
            return ModProfile.CreateDefault();
        }

        await using var stream = File.OpenRead(_profilePath);
        var profile = await JsonSerializer.DeserializeAsync(stream, ProfileJsonContext.Default.ModProfile, cancellationToken);
        return profile ?? throw new InvalidDataException("The saved profile is empty.");
    }

    public async Task SaveAsync(ModProfile profile, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(dataDirectory);
        var temporaryPath = _profilePath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = File.Create(temporaryPath))
            {
                await JsonSerializer.SerializeAsync(stream, profile, ProfileJsonContext.Default.ModProfile, cancellationToken);
            }

            File.Move(temporaryPath, _profilePath, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(ModProfile))]
internal sealed partial class ProfileJsonContext : JsonSerializerContext;
