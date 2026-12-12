using System.Net;
using Molly.Core.ModIo;
using Molly.Core.Profiles;

namespace Molly.Presentation;

public sealed partial class MainPageViewModel
{
    public Task RenameProfileAsync(string name) => RunAsync(async () =>
    {
        await SaveCollectionAsync(_collection.RenameActive(name));
        Status = $"Renamed the profile to {ActiveProfileName}.";
    });

    public Task DeleteProfileAsync(Guid profileId) => RunAsync(async () =>
    {
        var name = ActiveProfileName;
        Status = $"Deleting {name}…";
        await _profileArtwork.WaitAsync();
        try
        {
            var (remaining, cleaned) = await _profiles.DeleteActiveAsync(profileId);
            UpdateCollection(remaining);
            _cacheCleanupIncomplete = !cleaned;
            Status = $"Deleted {name}. Selected {ActiveProfileName}.";
        }
        finally
        {
            _profileArtwork.Release();
        }
    });

    internal Task<ArchiveCacheUsage> GetCacheUsageAsync() => _profiles.GetCacheUsageAsync();

    internal Task ClearUnusedCacheAsync() => RunAsync(async () =>
    {
        Status = "Clearing unused mod files…";
        var result = await _profiles.ClearUnusedCacheAsync();
        Status = result.UnusedFiles == 0
            ? "Cleared unused mod files."
            : "Some files couldn’t be removed. Close any apps using them and try again.";
    });

    public async Task<ModIoUpdateReviewResult> CheckModUpdatesAsync()
    {
        ModIoUpdateReviewResult result = new([], []);
        await RunAsync(async () =>
        {
            using var client = await OpenModIoClientAsync();
            Status = "Checking this profile for mod updates…";
            var mods = CurrentProfile.Mods;
            var ids = mods.Where(mod => mod is { ModIoId: > 0, ModIoFileId: > 0 }).Select(mod => mod.ModIoId!.Value);
            result = await ModIoUpdateReview.CheckAsync(mods, client.CreateBatchLookup(ids));
            Status = result.Updates.Count == 0 ? "No mod updates found." : $"Found {result.Updates.Count} mod updates.";
        });
        return result;
    }

    public async Task<IReadOnlyList<string>> UpdateModsAsync(IReadOnlyList<ModIoUpdateCandidate> updates)
    {
        var failures = new List<string>();
        await RunAsync(() => ApplyModUpdatesAsync(updates, failures));
        return failures;
    }

    private async Task ApplyModUpdatesAsync(IReadOnlyList<ModIoUpdateCandidate> updates, List<string> failures)
    {
        using var client = await OpenModIoClientAsync();
        var profile = CurrentProfile;
        var mods = profile.Mods.ToList();
        var completed = 0;
        foreach (var update in updates)
        {
            var existing = mods.FirstOrDefault(mod => mod.Id == update.Mod.Id);
            if (existing?.ModIoId is not long id || existing.ModIoFileId != update.Mod.ModIoFileId)
            {
                failures.Add($"{update.Mod.Name} changed after the check. Check again.");
                continue;
            }

            try
            {
                mods = await PrepareModUpdateAsync(client, profile, mods, existing, id, update.File.Id);
                completed++;
            }
            catch (ModIoException exception) when (exception.StatusCode == HttpStatusCode.TooManyRequests)
            {
                failures.Add("mod.io rate-limited the remaining updates. Check again later.");
                break;
            }
            catch (ModIoException exception) when (!HasOAuthToken &&
                exception.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                failures.Add($"{existing.Name} needs a read-only mod.io OAuth token. Its selected version was kept.");
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidOperationException or TaskCanceledException)
            {
                failures.Add($"{existing.Name} could not be updated. Its selected version was kept.");
            }
        }

        if (completed == 0)
        {
            Status = "No mod versions changed.";
            return;
        }

        await SaveProfileAsync(profile with { Mods = mods });
        var modLabel = completed == 1 ? "mod" : "mods";
        Status = $"Updated {completed} {modLabel}. Apply mods to update the game.";
    }

    private async Task<List<ProfileMod>> PrepareModUpdateAsync(ModIoClient client, ModProfile profile, List<ProfileMod> mods,
        ProfileMod existing, long modId, long fileId)
    {
        Status = $"Updating {existing.Name}…";
        var selection = await client.ResolveAsync(modId, fileId);
        var staged = mods.ToList();
        await PrepareSelectionAsync(client, selection, staged, savePendingDownload: false);
        if (existing.Enabled)
        {
            (profile with { Mods = staged }).EnsureEnabledDependencies();
        }

        return staged;
    }

    public Task ExportProfileAsync(string path) => ExportSharedFileAsync(path,
        output => ProfileExchange.WriteAsync(output, CurrentProfile), $"Exported {ActiveProfileName}.");

    public Task ExportModListAsync(string path) => ExportSharedFileAsync(path,
        output => ModListExchange.WriteAsync(output, CurrentProfile.Mods), $"Exported the mod list for {ActiveProfileName}.");

    private Task ExportSharedFileAsync(string path, Func<Stream, Task> write, string success) => RunAsync(async () =>
    {
        var temporaryPath = Path.Combine(Path.GetDirectoryName(path)!, $".molly-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var output = File.Create(temporaryPath))
            {
                await write(output);
            }

            File.Move(temporaryPath, path, overwrite: true);
            Status = success;
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    });

    internal static string? FindSharedLocalArchive(string name, string? hash)
    {
        if (hash is null) return null;

        var path = Path.Combine(CacheDirectory, $"local-{hash}{ArchiveExtension(name)}");
        return File.Exists(path) ? path : null;
    }

    public Task ImportProfileAsync(SharedProfile shared, IReadOnlyDictionary<int, string> localArchives) => RunAsync(async () =>
    {
        var profile = CurrentProfile;
        var mods = new List<ProfileMod>(shared.Mods.Count);
        Directory.CreateDirectory(CacheDirectory);
        for (var index = 0; index < shared.Mods.Count; index++)
        {
            var entry = shared.Mods[index];
            string path;
            if (entry.ModIoId is long modId && entry.ModIoFileId is long fileId)
            {
                var stem = Path.Combine(CacheDirectory, $"modio-{modId}-{fileId}");
                path = File.Exists(stem + ".pak") ? stem + ".pak" : stem + ".zip";
            }
            else
            {
                path = await ResolveSharedArchiveAsync(entry.ArchiveFileName!, entry.ArchiveSha256,
                    localArchives.GetValueOrDefault(index));
            }

            mods.Add(new ProfileMod(Guid.NewGuid(), entry.Name, path, entry.Enabled, entry.ModIoId,
                entry.ModIoFileId, entry.Version, RequiredModIoIds: entry.RequiredModIoIds));
        }

        var name = UniqueProfileName(shared.Name);
        var imported = profile with { Name = name, Mods = mods };
        await SaveCollectionAsync(_collection.Create(name, copyCurrent: false).WithBuildProfile(imported));
        Status = $"Imported {name}. Apply mods when you’re ready.";
    });

    public Task ImportModListAsync(IReadOnlyList<SharedModListEntry> entries, IReadOnlyDictionary<int, string> localArchives) =>
        RunAsync(() => ImportModListIntoProfileAsync(entries, localArchives));

    private async Task ImportModListIntoProfileAsync(IReadOnlyList<SharedModListEntry> entries,
        IReadOnlyDictionary<int, string> localArchives)
    {
        var profile = CurrentProfile;
        var mods = profile.Mods.ToList();
        var originals = mods.Select(mod => mod.Id).ToHashSet();
        var listed = new HashSet<Guid>();
        var importOrder = new List<Guid>();
        var downloads = new Dictionary<string, ModIoResolvedMod>(StringComparer.OrdinalIgnoreCase);
        Directory.CreateDirectory(CacheDirectory);
        using var client = entries.Any(entry => entry.ArchiveFileName is null) ? await OpenModIoClientAsync() : null;

        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            ProfileMod? imported;
            if (entry.ArchiveFileName is { } fileName)
            {
                imported = await ImportLocalModListEntryAsync(fileName, entry.ArchiveSha256, localArchives, index, mods);
            }
            else
            {
                var selection = await ResolveModListEntryAsync(client!, entry, index + 1, entries.Count);
                imported = await ImportRemoteModListEntryAsync(client!, selection, mods, downloads, originals, listed);
            }

            if (imported is null) continue;
            listed.Add(imported.Id);
            importOrder.Add(imported.Id);
        }

        if (importOrder.Count == 0)
        {
            Status = entries.Count == 0 ? "The mod list is empty." : "Those mods are already in this profile.";
            return;
        }

        var byId = mods.ToDictionary(mod => mod.Id);
        var ordered = new List<ProfileMod>(mods.Count);
        ordered.AddRange(mods.Take(profile.Mods.Count));
        ordered.AddRange(importOrder.Select(id => byId[id]));
        ordered.AddRange(mods.Skip(profile.Mods.Count).Where(mod => !listed.Contains(mod.Id)));
        var pendingDownloads = client is not null && !await CacheSelectionsAsync(client, downloads, savePendingDownload: true);
        await SaveProfileAsync(profile with { Mods = ordered });
        var modLabel = importOrder.Count == 1 ? "mod" : "mods";
        Status = pendingDownloads ? "Mod list saved. Add a read-only OAuth token to download the remaining mods."
            : $"Added {importOrder.Count} {modLabel} to {ActiveProfileName}.";
    }

    private static async Task<ProfileMod?> ImportLocalModListEntryAsync(string fileName, string? hash,
        IReadOnlyDictionary<int, string> localArchives, int index, List<ProfileMod> mods)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        var path = await ResolveSharedArchiveAsync(fileName, hash, localArchives.GetValueOrDefault(index));
        if (mods.Any(mod => mod.ArchivePath.Equals(path, StringComparison.OrdinalIgnoreCase))) return null;

        var mod = new ProfileMod(Guid.NewGuid(), name, path);
        mods.Add(mod);
        return mod;
    }

    private async Task<ModIoResolvedMod> ResolveModListEntryAsync(ModIoClient client, SharedModListEntry entry,
        int position, int total)
    {
        try
        {
            Status = $"Looking up mod {position} of {total}…";
            return entry.ModIoId is long id ? await client.ResolveAsync(id) : await client.ResolveAsync(entry.ModIoUrl!);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            throw new InvalidDataException($"Molly could not find mod {position} in the list. Check the link or your mod.io access.", exception);
        }
    }

    private async Task<ProfileMod?> ImportRemoteModListEntryAsync(ModIoClient client, ModIoResolvedMod selection,
        List<ProfileMod> mods, Dictionary<string, ModIoResolvedMod> downloads, HashSet<Guid> originals, HashSet<Guid> listed)
    {
        var existing = mods.FirstOrDefault(mod => mod.ModIoId == selection.Mod.Id);
        if (existing is not null && (originals.Contains(existing.Id) || listed.Contains(existing.Id))) return null;

        if (existing?.ModIoFileId != selection.File.Id)
        {
            await PlanSelectionAsync(client, selection, mods, downloads);
        }

        return mods.Single(mod => mod.ModIoId == selection.Mod.Id);
    }

    private static async Task<string> ResolveSharedArchiveAsync(string name, string? hash, string? source)
    {
        if (source is null)
        {
            return FindSharedLocalArchive(name, hash) ??
                throw new InvalidDataException($"The cached archive for {name} disappeared. Import it again.");
        }

        var cached = await Task.Run(() => CacheLocalArchive(source));
        if (hash is not null &&
            !Path.GetFileNameWithoutExtension(cached).Equals($"local-{hash}", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"The selected archive does not match {name}.");
        }

        return cached;
    }

    internal string UniqueProfileName(string name)
    {
        var existing = _collection.Profiles.Select(profile => profile.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidate = name;
        var copy = 2;
        while (existing.Contains(candidate))
        {
            var suffix = $" ({copy})";
            candidate = name[..Math.Min(name.Length, 64 - suffix.Length)].TrimEnd() + suffix;
            copy++;
        }

        return candidate;
    }
}
