using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Molly.Core.Profiles;

public sealed class ProfileLibraryChangedException() : InvalidOperationException(
    "The profile library changed in another window. Reopen Molly to load the latest changes.");

public sealed class ProfileStore(string dataDirectory)
{
    private readonly string _collectionPath = Path.Combine(dataDirectory, "profiles.json");
    private readonly string _legacyPath = Path.Combine(dataDirectory, "profile.json");
    private byte[] _revision = [];
    private ModProfileCollection? _current;

    // A protocol activation must never migrate, edit or lock the user's profile library.
    internal async Task<ModProfileCollection?> ReadLobbyOptionsAsync(CancellationToken cancellationToken = default)
    {
        await using var library = OpenIfPresent(_collectionPath);
        if (library is null) return null;
        var collection = await ReadAsync<ModProfileCollection>(library, cancellationToken);
        return (collection.ShowLobbyModList || collection.LookupLobbyMods) && collection.AppliedProfile is not null
            ? collection : null;
    }

    public async Task<ModProfileCollection> LoadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _current = null;
        await using var library = OpenIfPresent(_collectionPath);
        if (library is not null)
        {
            var collection = await ReadAsync<ModProfileCollection>(library, cancellationToken);
            Validate(collection);
            _revision = await RevisionAsync(library, cancellationToken);
            _current = collection;
            return collection;
        }

        _revision = [];
        await using var source = OpenIfPresent(_legacyPath);
        var legacy = source is null ? null : await ReadAsync<ModProfile>(source, cancellationToken);
        var migrated = ModProfileCollection.CreateDefault(legacy);
        if (legacy is not null) await SaveAsync(migrated, cancellationToken);
        _current = migrated;
        return migrated;
    }

    // Only a missing file permits fallback. A locked or unreadable library must stay intact.
    private static FileStream? OpenIfPresent(string path)
    {
        try
        {
            return File.OpenRead(path);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static async Task<T> ReadAsync<T>(FileStream stream, CancellationToken cancellationToken) where T : class
    {
        try
        {
            var metadata = ProfileJsonContext.Default.Options.GetTypeInfo<T>();
            return await JsonSerializer.DeserializeAsync(stream, metadata, cancellationToken)
                ?? throw new InvalidDataException($"The saved {Path.GetFileName(stream.Name)} is empty.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"The saved {Path.GetFileName(stream.Name)} contains invalid JSON.", exception);
        }
    }

    private static async Task<byte[]> RevisionAsync(FileStream stream, CancellationToken cancellationToken)
    {
        stream.Position = 0;
        return await SHA256.HashDataAsync(stream, cancellationToken);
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

    public async Task<bool> SaveAsync(ModProfileCollection collection, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var writer = LockLibrary();
        var previous = _current?.ActiveProfile;
        await WriteAsync(collection, cancellationToken);
        if (previous is null || collection.Profiles.Any(profile => profile.Id == previous.Id &&
            SameArchives(previous, profile))) return true;

        // Only a committed change can release files. Finish cleanup even if cancellation arrives after the save.
        return await Task.Run(() => ProfileArchiveCleanup.RemoveUnused(dataDirectory, previous, collection));
    }

    private static bool SameArchives(SavedModProfile before, SavedModProfile after) =>
        ReferenceEquals(before.Mods, after.Mods) ||
        (before.Mods.Count == after.Mods.Count && before.Mods.Select(mod => mod.ArchivePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(after.Mods.Select(mod => mod.ArchivePath)));

    public async Task<(ModProfileCollection Collection, bool CacheCleaned)> DeleteActiveAsync(
        Guid profileId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_current is not { } current || current.ActiveProfileId != profileId)
            throw new InvalidOperationException("The selected profile has changed.");

        var remaining = current.DeleteActive();
        bool cleaned = await SaveAsync(remaining, cancellationToken);
        return (remaining, cleaned);
    }

    public Task<ArchiveCacheUsage> GetCacheUsageAsync()
    {
        var current = _current ?? throw new InvalidOperationException("Load the profile library first.");
        return Task.Run(() => ProfileArchiveCleanup.Scan(dataDirectory, current, CacheAction.Inspect));
    }

    public async Task<ArchiveCacheUsage> ClearUnusedCacheAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var writer = LockLibrary();
        var current = _current ?? throw new InvalidOperationException("Load the profile library first.");
        await CheckRevisionAsync(cancellationToken);
        return await Task.Run(() => ProfileArchiveCleanup.Scan(dataDirectory, current, CacheAction.ClearUnused));
    }

    private FileStream LockLibrary()
    {
        Directory.CreateDirectory(dataDirectory);
        return new FileStream(_collectionPath + ".lock", FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 1, FileOptions.DeleteOnClose);
    }

    private async Task CheckRevisionAsync(CancellationToken cancellationToken)
    {
        // Another window may have added a reference to an archive or removed this profile.
        await using var saved = OpenIfPresent(_collectionPath);
        byte[] revision = saved is null ? [] : await RevisionAsync(saved, cancellationToken);
        if (!_revision.AsSpan().SequenceEqual(revision))
            throw new ProfileLibraryChangedException();
    }

    private async Task WriteAsync(ModProfileCollection collection, CancellationToken cancellationToken)
    {
        Validate(collection);
        await CheckRevisionAsync(cancellationToken);
        var temporaryPath = _collectionPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            byte[] revision;
            await using (var stream = File.Create(temporaryPath))
            {
                await JsonSerializer.SerializeAsync(stream, collection, ProfileJsonContext.Default.ModProfileCollection, cancellationToken);
                revision = await RevisionAsync(stream, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, _collectionPath, overwrite: true);
            _revision = revision;
            _current = collection;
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
