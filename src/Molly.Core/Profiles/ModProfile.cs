namespace Molly.Core.Profiles;

public sealed record ModProfile(string Name, string? GamePakPath, List<ProfileMod> Mods)
{
    public static ModProfile CreateDefault() => new("Default profile", null, []);

    public void EnsureEnabledDependencies()
    {
        var known = Mods.Where(mod => mod.ModIoId.HasValue)
            .ToLookup(mod => mod.ModIoId.GetValueOrDefault());
        foreach (var mod in Mods.Where(mod => mod.Enabled && mod.RequiredModIoIds is not null))
        {
            foreach (var id in mod.RequiredModIoIds!)
            {
                if (known[id].Any(dependency => dependency.Enabled)) continue;

                var name = known[id].FirstOrDefault()?.Name ?? $"mod.io mod {id}";
                throw new InvalidOperationException($"{mod.Name} requires {name}. Add or enable that dependency before applying.");
            }
        }
    }
}
