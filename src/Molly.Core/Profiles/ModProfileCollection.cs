using System.Text.Json.Serialization;

namespace Molly.Core.Profiles;

public sealed record ModProfileOption(Guid Id, string Name);

public sealed record SavedModProfile(Guid Id, string Name, List<ProfileMod> Mods);

public sealed record AppliedModProfile(string GamePakPath, string Name);

public sealed record ModProfileCollection(
    string? GamePakPath,
    Guid ActiveProfileId,
    List<SavedModProfile> Profiles,
    AppliedModProfile? AppliedProfile = null)
{
    public bool DisableBuiltInModdingOnApply { get; init; } = true;
    public bool ShowLobbyModList { get; init; }
    public bool LookupLobbyMods { get; init; }

    [JsonIgnore]
    public bool UsesRuntime => DisableBuiltInModdingOnApply || ShowLobbyModList || LookupLobbyMods;

    [JsonIgnore]
    public SavedModProfile ActiveProfile => Profiles.Single(profile => profile.Id == ActiveProfileId);

    public static ModProfileCollection CreateDefault(ModProfile? previous = null)
    {
        var profile = previous ?? ModProfile.CreateDefault();
        var first = new SavedModProfile(Guid.NewGuid(), profile.Name, profile.Mods);
        return new ModProfileCollection(profile.GamePakPath, first.Id, [first]);
    }

    public ModProfile BuildProfile() => new(ActiveProfile.Name, GamePakPath, ActiveProfile.Mods);

    public ModProfileCollection WithBuildProfile(ModProfile profile)
    {
        var replacement = ActiveProfile with { Name = profile.Name, Mods = profile.Mods };
        var profiles = Profiles.Select(item => item.Id == replacement.Id ? replacement : item).ToList();
        return this with { GamePakPath = profile.GamePakPath, Profiles = profiles };
    }

    public ModProfileCollection Select(Guid profileId)
    {
        if (!Profiles.Any(profile => profile.Id == profileId))
        {
            throw new InvalidOperationException("That profile is no longer available.");
        }

        return this with { ActiveProfileId = profileId };
    }

    public ModProfileCollection Create(string name, bool copyCurrent)
    {
        name = ValidateName(name);
        var mods = copyCurrent
            ? ActiveProfile.Mods.Select(mod => mod.CopyForProfile()).ToList()
            : [];
        var created = new SavedModProfile(Guid.NewGuid(), name, mods);
        return this with { ActiveProfileId = created.Id, Profiles = [..Profiles, created] };
    }

    public ModProfileCollection RenameActive(string name) =>
        WithBuildProfile(BuildProfile() with { Name = ValidateName(name, ActiveProfileId) });

    internal ModProfileCollection DeleteActive()
    {
        var remaining = Profiles.ToList();
        int index = remaining.FindIndex(profile => profile.Id == ActiveProfileId);
        if (index < 0) throw new InvalidOperationException("That profile is no longer available.");

        remaining.RemoveAt(index);
        if (remaining.Count == 0)
        {
            var fallback = CreateDefault();
            return this with { ActiveProfileId = fallback.ActiveProfileId, Profiles = fallback.Profiles };
        }

        var next = remaining[Math.Min(index, remaining.Count - 1)];
        return this with { ActiveProfileId = next.Id, Profiles = remaining };
    }

    private string ValidateName(string name, Guid? except = null)
    {
        name = name.Trim();
        if (name.Length is 0 or > 64 || name.Any(char.IsControl))
        {
            throw new ArgumentException("Enter a profile name with 1 to 64 characters.");
        }

        if (Profiles.Any(profile => profile.Id != except && profile.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("A profile with that name already exists.");
        }

        return name;
    }
}
