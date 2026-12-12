using Molly.Core.Profiles;
using Xunit;

namespace Molly.Core.Tests.Profiles;

public sealed class ProfileModViewTests
{
    [Fact]
    public void SortingChangesTheViewAndPreservesSavedLoadOrder()
    {
        ProfileMod[] mods = [Mod("Zulu", false), Mod("Alpha"), Mod("Bravo")];

        Assert.Equal(["Alpha", "Bravo", "Zulu"], Names(ProfileModView.Select(mods, "", ProfileModSort.NameAscending)));
        Assert.Equal(["Zulu", "Bravo", "Alpha"], Names(ProfileModView.Select(mods, "", ProfileModSort.NameDescending)));
        Assert.Equal(["Zulu", "Alpha", "Bravo"], Names(mods));
        Assert.Equal(mods, ProfileModView.Select(mods, "", ProfileModSort.LoadOrder));
    }

    [Fact]
    public void SearchMatchesInstalledNamesWithoutChangingPriority()
    {
        ProfileMod[] mods = [Mod("Zebra Lamps", false), Mod("Extra Ammo"), Mod("Alpha Lamps")];

        Assert.Equal(["Zebra Lamps", "Alpha Lamps"], Names(ProfileModView.Select(mods, "  LAMPS  ", ProfileModSort.LoadOrder)));
        Assert.Equal(["Alpha Lamps", "Zebra Lamps"], Names(ProfileModView.Select(mods, "lamps", ProfileModSort.EnabledFirst)));
        Assert.Empty(ProfileModView.Select(mods, "Bosco", ProfileModSort.LoadOrder));
        Assert.Equal(["Extra Ammo", "Alpha Lamps", "Zebra Lamps"], Names(ProfileModView.Select(mods, "", ProfileModSort.EnabledFirst)));
    }

    [Fact]
    public void FilteringAndSortingComposeWithTheExistingViewAndKeepTiesInLoadOrder()
    {
        ProfileMod[] mods = [Mod("Lamp Z"), Mod("Lamp B", false), Mod("Lamp A"), Mod("Other")];
        var visible = mods.MatchingName(" lamp ").SortBy(ProfileModSort.EnabledFirst);
        Assert.Equal(["Lamp Z", "Lamp A", "Lamp B"], Names(visible));
        Assert.Equal(ProfileModView.Select(mods, "lamp", ProfileModSort.EnabledFirst), visible);
        Assert.Equal(["Lamp Z", "Lamp B", "Lamp A", "Other"], Names(mods));
    }

    private static ProfileMod Mod(string name, bool enabled = true) => new(Guid.NewGuid(), name, name + ".pak", enabled);

    private static string[] Names(IEnumerable<ProfileMod> mods) => mods.Select(mod => mod.Name).ToArray();
}
