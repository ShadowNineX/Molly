namespace Molly.Core.Profiles;

public static class ProfileDependencies
{
    /// <summary>Enable known prerequisites in a staged list before saving a profile edit or download.</summary>
    public static void EnableKnownDependenciesFor(this List<ProfileMod> staged, IEnumerable<ProfileMod> selected)
    {
        // Snapshot the roots before editing. The selection can be a filtered view of staged.
        var pending = new Queue<long>();
        var seen = new HashSet<long>();
        foreach (var mod in selected) EnqueueRequirements(mod);
        if (pending.Count == 0) return;

        var indices = new Dictionary<long, int>();
        for (int i = 0; i < staged.Count; i++)
        {
            // Preserve first-match behavior in older profiles with duplicate mod.io IDs.
            if (staged[i].ModIoId is long id) indices.TryAdd(id, i);
        }

        while (pending.TryDequeue(out var id))
        {
            if (!indices.TryGetValue(id, out var index)) continue;
            var dependency = staged[index];
            if (!dependency.Enabled) staged[index] = dependency with { Enabled = true };
            EnqueueRequirements(dependency);
        }

        void EnqueueRequirements(ProfileMod mod)
        {
            foreach (var id in mod.RequiredModIoIds ?? [])
                if (seen.Add(id)) pending.Enqueue(id);
        }
    }
}
