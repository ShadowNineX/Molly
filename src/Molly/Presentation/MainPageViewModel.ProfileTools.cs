using System.Net;
using Molly.Core.ModIo;
using Molly.Core.Profiles;

namespace Molly.Presentation;

public sealed partial class MainPageViewModel
{
    public async Task<ModIoUpdateReviewResult> CheckModUpdatesAsync()
    {
        ModIoUpdateReviewResult result = new([], []);
        await RunAsync(async () =>
        {
            using var client = await OpenModIoClientAsync();
            Status = "Checking this profile for mod updates…";
            result = await ModIoUpdateReview.CheckAsync(CurrentProfile.Mods, client.GetModAsync);
            Status = result.Updates.Count == 0 ? "No mod updates found." : $"Found {result.Updates.Count} mod updates.";
        });
        return result;
    }

    public async Task<IReadOnlyList<string>> UpdateModsAsync(IReadOnlyList<ModIoUpdateCandidate> updates)
    {
        var failures = new List<string>();
        await RunAsync(async () =>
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
                    Status = $"Updating {existing.Name}…";
                    var selection = await client.ResolveAsync(id, update.File.Id);
                    var staged = mods.ToList();
                    await PrepareSelectionAsync(client, selection, staged, savePendingDownload: false);
                    if (existing.Enabled)
                    {
                        (profile with { Mods = staged }).EnsureEnabledDependencies();
                    }

                    mods = staged;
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

            if (completed > 0) await SaveProfileAsync(profile with { Mods = mods });
            Status = completed == 0 ? "No mod versions changed." : $"Updated {completed} {(completed == 1 ? "mod" : "mods")}. Apply mods to update the game.";
        });
        return failures;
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
                path = FindSharedLocalArchive(entry.ArchiveFileName!, entry.ArchiveSha256) ??
                    await CacheSharedArchiveAsync(entry.Name, entry.ArchiveSha256, localArchives[index]);
            }

            mods.Add(new ProfileMod(Guid.NewGuid(), entry.Name, path, entry.Enabled, entry.ModIoId,
                entry.ModIoFileId, entry.Version, RequiredModIoIds: entry.RequiredModIoIds));
        }

        var name = UniqueImportedProfileName(shared.Name);
        var imported = profile with { Name = name, Mods = mods };
        await SaveCollectionAsync(_collection.Create(name, copyCurrent: false).WithBuildProfile(imported));
        Status = $"Imported {name}. Apply mods when you’re ready.";
    });

    public Task ImportModListAsync(IReadOnlyList<SharedModListEntry> entries, IReadOnlyDictionary<int, string> localArchives) => RunAsync(async () =>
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
            if (entry.ArchiveFileName is { } fileName)
            {
                var name = Path.GetFileNameWithoutExtension(fileName);
                var path = FindSharedLocalArchive(fileName, entry.ArchiveSha256) ??
                    await CacheSharedArchiveAsync(name, entry.ArchiveSha256, localArchives[index]);
                if (mods.Any(mod => mod.ArchivePath.Equals(path, StringComparison.OrdinalIgnoreCase))) continue;

                var mod = new ProfileMod(Guid.NewGuid(), name, path);
                mods.Add(mod);
                listed.Add(mod.Id);
                importOrder.Add(mod.Id);
                continue;
            }

            ModIoResolvedMod selection;
            try
            {
                Status = $"Looking up mod {index + 1} of {entries.Count}…";
                selection = entry.ModIoId is long id
                    ? await client!.ResolveAsync(id)
                    : await client!.ResolveAsync(entry.ModIoUrl!);
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
            {
                throw new InvalidDataException($"Molly could not find mod {index + 1} in the list. Check the link or your mod.io access.", exception);
            }

            var existing = mods.FirstOrDefault(mod => mod.ModIoId == selection.Mod.Id);
            if (existing is not null && (originals.Contains(existing.Id) || listed.Contains(existing.Id))) continue;

            if (existing?.ModIoFileId != selection.File.Id)
            {
                await PlanSelectionAsync(client!, selection, mods, downloads);
            }

            var selected = mods.Single(mod => mod.ModIoId == selection.Mod.Id);
            listed.Add(selected.Id);
            importOrder.Add(selected.Id);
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
        Status = pendingDownloads ? "Mod list saved. Add a read-only OAuth token to download the remaining mods."
            : $"Added {importOrder.Count} {(importOrder.Count == 1 ? "mod" : "mods")} to {ActiveProfileName}.";
    });

    private static async Task<string> CacheSharedArchiveAsync(string name, string? hash, string source)
    {
        var cached = await Task.Run(() => CacheLocalArchive(source));
        if (hash is not null &&
            !Path.GetFileNameWithoutExtension(cached).Equals($"local-{hash}", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"The selected archive does not match {name}.");
        }

        return cached;
    }

    private string UniqueImportedProfileName(string name)
    {
        var existing = _collection.Profiles.Select(profile => profile.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidate = name;
        for (var copy = 2; existing.Contains(candidate); copy++)
        {
            var suffix = $" ({copy})";
            candidate = name[..Math.Min(name.Length, 64 - suffix.Length)].TrimEnd() + suffix;
        }

        return candidate;
    }
}
