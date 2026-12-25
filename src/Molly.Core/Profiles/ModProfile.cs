namespace Molly.Core.Profiles;

public sealed record ModProfile(string Name, string? GamePakPath, List<ProfileMod> Mods)
{
    public static ModProfile CreateDefault() => new("Default profile", null, []);

    public ModProfile WithModEnabled(Guid modId, bool enabled)
    {
        var index = Mods.FindIndex(mod => mod.Id == modId);
        if (index < 0) return this;
        if (!enabled) EnsureModIsNotRequired(Mods[index]);

        var staged = Mods.ToList();
        staged[index] = staged[index] with { Enabled = enabled };
        if (enabled) staged.EnableKnownDependenciesFor([staged[index]]);
        return this with { Mods = staged };
    }

    public ModProfile MoveMod(Guid modId, int offset)
    {
        var index = Mods.FindIndex(mod => mod.Id == modId);
        var destination = index + offset;
        if (index < 0 || destination < 0 || destination >= Mods.Count) return this;

        var staged = Mods.ToList();
        staged.RemoveAt(index);
        staged.Insert(destination, Mods[index]);
        return this with { Mods = staged };
    }

    public ModProfile WithoutMods(IReadOnlyCollection<Guid> modIds)
    {
        var removedIds = modIds.ToHashSet();
        var remaining = this with { Mods = Mods.Where(mod => !removedIds.Contains(mod.Id)).ToList() };
        foreach (var removed in Mods.Where(mod => removedIds.Contains(mod.Id)))
        {
            remaining.EnsureModIsNotRequired(removed);
        }

        return remaining;
    }

    public void EnsureModIsNotRequired(ProfileMod selected)
    {
        if (selected.ModIoId is not long id) return;
        if (Mods.Any(mod => mod.Id != selected.Id && mod.Enabled && mod.ModIoId == id)) return;

        var dependent = Mods.FirstOrDefault(mod => mod.Id != selected.Id && mod.Enabled &&
            mod.RequiredModIoIds?.Contains(id) == true);
        if (dependent is not null)
        {
            throw new InvalidOperationException($"{dependent.Name} requires {selected.Name}. Disable the dependent mod or remove both together.");
        }
    }

    public IReadOnlyList<long> GetUnlistedDependencyIds()
    {
        var seen = Mods.Where(mod => mod.ModIoId.HasValue)
            .Select(mod => mod.ModIoId.GetValueOrDefault()).ToHashSet();
        var unlisted = new List<long>();
        foreach (var mod in Mods.Where(mod => mod.Enabled))
        {
            foreach (var id in mod.RequiredModIoIds ?? [])
            {
                if (id > 0 && seen.Add(id)) unlisted.Add(id);
            }
        }

        return unlisted;
    }

    public void EnsureEnabledDependencies() => EnsureEnabledDependencies(allowUnlisted: false);

    public void EnsureEnabledDependencies(bool allowUnlisted)
    {
        var known = Mods.Where(mod => mod.ModIoId.HasValue)
            .ToLookup(mod => mod.ModIoId.GetValueOrDefault());
        foreach (var mod in Mods.Where(mod => mod.Enabled && mod.RequiredModIoIds is not null))
        {
            foreach (var id in mod.RequiredModIoIds!)
            {
                if (known[id].Any(dependency => dependency.Enabled) ||
                    (allowUnlisted && id > 0 && !known.Contains(id))) continue;

                var name = known[id].FirstOrDefault()?.Name ?? $"mod.io mod {id}";
                throw new InvalidOperationException($"{mod.Name} requires {name}. Add or enable that dependency before applying.");
            }
        }
    }
}
