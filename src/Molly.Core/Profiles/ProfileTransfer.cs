namespace Molly.Core.Profiles;

public sealed record ProfileTransferResult(ModProfileCollection Collection, int SelectedCount, int AddedCount);

public static class ProfileTransfer
{
    public static ProfileTransferResult CopyModsTo(this ModProfileCollection collection, Guid destinationId,
        IReadOnlyCollection<Guid> modIds) => Transfer(collection, modIds, destinationId, move: false);

    public static ProfileTransferResult MoveModsTo(this ModProfileCollection collection, Guid destinationId,
        IReadOnlyCollection<Guid> modIds) => Transfer(collection, modIds, destinationId, move: true);

    public static ProfileTransferResult Transfer(ModProfileCollection collection, IReadOnlyCollection<Guid> modIds,
        Guid destinationId, bool move)
    {
        var source = collection.ActiveProfile;
        var destination = collection.Profiles.SingleOrDefault(profile => profile.Id == destinationId);
        if (destination is null || destination.Id == source.Id)
        {
            throw new InvalidOperationException("Choose a different destination profile.");
        }

        var selectedIds = modIds.ToHashSet();
        var selected = source.Mods.Where(mod => selectedIds.Contains(mod.Id)).ToList();
        if (selected.Count == 0 || selected.Count != selectedIds.Count)
        {
            throw new InvalidOperationException("Select mods that are still in the active profile.");
        }

        var remaining = move ? source.Mods.Where(mod => !selectedIds.Contains(mod.Id)).ToList() : source.Mods;
        if (move)
        {
            EnsureMoveIsAllowed(selected, remaining);
        }

        var destinationMods = destination.Mods.ToList();
        var pending = MergeSelectedMods(destinationMods, selected, destination.Name);
        IncludeDependencies(source.Mods, destinationMods, pending);
        var existingCount = destination.Mods.Count;
        var addedBySourceId = destinationMods.Skip(existingCount).ToDictionary(mod => mod.Id);
        destinationMods.RemoveRange(existingCount, addedBySourceId.Count);
        foreach (var original in source.Mods)
        {
            if (addedBySourceId.TryGetValue(original.Id, out var added))
            {
                destinationMods.Add(added.CopyForProfile());
            }
        }

        var profiles = collection.Profiles.Select(profile => profile.Id switch
        {
            var id when id == destination.Id => profile with { Mods = destinationMods },
            var id when move && id == source.Id => profile with { Mods = remaining },
            _ => profile,
        }).ToList();
        return new ProfileTransferResult(collection with { Profiles = profiles }, selected.Count, addedBySourceId.Count);
    }

    private static void EnsureMoveIsAllowed(List<ProfileMod> selected, List<ProfileMod> remaining)
    {
        var removedIds = selected.Where(mod => mod.ModIoId.HasValue)
            .Select(mod => mod.ModIoId.GetValueOrDefault())
            .ToHashSet();
        foreach (var mod in remaining)
            if (mod.Enabled && mod.ModIoId is long id) removedIds.Remove(id);
        var dependent = remaining.FirstOrDefault(mod => mod.Enabled &&
            mod.RequiredModIoIds?.Any(removedIds.Contains) == true);
        if (dependent is not null)
        {
            throw new InvalidOperationException($"{dependent.Name} still needs a selected dependency. Copy it instead, or also move the dependent mod.");
        }
    }

    private static Queue<ProfileMod> MergeSelectedMods(List<ProfileMod> destination, List<ProfileMod> selected,
        string destinationName)
    {
        var pending = new Queue<ProfileMod>();
        foreach (var selection in selected)
        {
            var index = destination.FindIndex(mod => SameSource(mod, selection));
            if (index < 0)
            {
                destination.Add(selection);
                pending.Enqueue(selection);
                continue;
            }

            var existing = destination[index];
            if (existing.ModIoFileId != selection.ModIoFileId)
            {
                throw new InvalidOperationException($"{destinationName} already has a different version of {selection.Name}.");
            }

            pending.Enqueue(existing);
        }

        return pending;
    }

    private static void IncludeDependencies(List<ProfileMod> source, List<ProfileMod> destination, Queue<ProfileMod> pending)
    {
        var sourceIndices = source.DependencyIndices();
        var destinationIndices = destination.DependencyIndices();
        var visited = new Dictionary<Guid, bool>();
        while (pending.TryDequeue(out var mod))
        {
            if (visited.TryGetValue(mod.Id, out var previouslyEnabled) && (previouslyEnabled || !mod.Enabled))
            {
                continue;
            }

            visited[mod.Id] = mod.Enabled;
            foreach (var id in mod.RequiredModIoIds ?? [])
            {
                if (!destinationIndices.TryGetValue(id, out var index))
                {
                    if (!sourceIndices.TryGetValue(id, out var sourceIndex))
                        throw new InvalidOperationException($"{mod.Name} requires mod.io mod {id}. Add it to the active profile first.");
                    var copied = source[sourceIndex] with { Enabled = mod.Enabled };
                    destinationIndices.Add(id, destination.Count);
                    destination.Add(copied);
                    pending.Enqueue(copied);
                    continue;
                }

                var existing = destination[index];
                if (mod.Enabled && !existing.Enabled)
                {
                    existing = existing with { Enabled = true };
                    destination[index] = existing;
                }

                pending.Enqueue(existing);
            }
        }
    }

    private static bool SameSource(ProfileMod first, ProfileMod second) => first.ModIoId is long modId
        ? modId == second.ModIoId
        : second.ModIoId is null && first.ArchivePath.Equals(second.ArchivePath, StringComparison.OrdinalIgnoreCase);
}
