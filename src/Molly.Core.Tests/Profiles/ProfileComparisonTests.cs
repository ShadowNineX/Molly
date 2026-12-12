using Molly.Core.Profiles;

namespace Molly.Core.Tests.Profiles;

public sealed class ProfileComparisonTests
{
    [Theory]
    [InlineData(ProfileComparisonFilter.All, 1, 2, 3, 4, 5)]
    [InlineData(ProfileComparisonFilter.Differences, 1, 3, 4, 5)]
    [InlineData(ProfileComparisonFilter.LeftOnly, 1)]
    [InlineData(ProfileComparisonFilter.RightOnly, 5)]
    [InlineData(ProfileComparisonFilter.Shared, 2, 3, 4)]
    public void FiltersKeepDisabledModsAndCompareSharedVersions(ProfileComparisonFilter filter, params int[] expected)
    {
        var left = Profile(Remote(1, enabled: false), Remote(2), Remote(3), Remote(4));
        var right = Profile(Remote(5, enabled: false), Remote(4, enabled: false), Remote(3, file: 2), Remote(2));

        var rows = left.CompareWith(right).FilterBy(filter, "");

        Assert.Equal(expected, rows.Select(row => (int)(row.Left ?? row.Right!).ModIoId!.Value));
    }

    [Fact]
    public void SwappingProfilesReversesOnlyTheSides()
    {
        var left = Profile(Remote(1), Remote(2, enabled: false), Remote(3));
        var right = Profile(Remote(4), Remote(2), Remote(1, file: 4));
        var forward = left.CompareWith(right);
        var reverse = right.CompareWith(left);

        Assert.Equal(forward.Count, reverse.Count);
        foreach (var row in forward)
        {
            var match = Assert.Single(reverse, candidate => candidate.Left == row.Right && candidate.Right == row.Left);
            Assert.Equal(row.EnabledDiffers, match.EnabledDiffers);
            Assert.Equal(row.VersionDiffers, match.VersionDiffers);
        }
    }

    [Theory]
    [InlineData("  lantern ")]
    [InlineData("BEAM")]
    [InlineData(" \t")]
    public void SearchFindsEitherNameForRenamedMods(string query)
    {
        var left = Profile(Remote(42) with { Name = "Lantern" });
        var right = Profile(Remote(42) with { Name = "Beam" });
        var comparison = left.CompareWith(right);
        var row = Assert.Single(comparison.FilterBy(ProfileComparisonFilter.Shared, query));
        Assert.False(row.IsDifferent);
        Assert.Empty(comparison.FilterBy(ProfileComparisonFilter.All, "missing"));
        Assert.Empty(comparison.FilterBy(ProfileComparisonFilter.Differences, query));
    }

    [Fact]
    public void IdenticalNamesNeverMergeUnrelatedSources()
    {
        var original = Remote(42) with { Name = "Lamp" };
        var local = new ProfileMod(Guid.NewGuid(), original.Name, original.ArchivePath);
        var renamedId = Remote(43) with { Name = original.Name };

        var rows = Profile(original).CompareWith(Profile(renamedId, local));
        Assert.Equal(3, rows.Count);
        Assert.All(rows, row => Assert.False(row.InBoth));
    }

    [Theory]
    [InlineData(11L, 11L, "1.0", "1.0.0", false)]
    [InlineData(11L, 12L, "1.0", "1.0", true)]
    [InlineData(11L, null, "1.0", "1.0", true)]
    [InlineData(null, 12L, null, null, true)]
    [InlineData(null, null, "1.0", "2.0", true)]
    [InlineData(null, null, "  v1 ", "V1", false)]
    [InlineData(null, null, null, null, false)]
    public void PinIsAuthoritativeWithVersionTextAsFallback(long? leftPin, long? rightPin,
        string? leftVersion, string? rightVersion, bool differs)
    {
        var left = Remote(42) with { ModIoFileId = leftPin, Version = leftVersion };
        var right = Remote(42) with { ModIoFileId = rightPin, Version = rightVersion };
        var row = Assert.Single(Profile(left).CompareWith(Profile(right)));
        Assert.True(row.InBoth);
        Assert.Equal(differs, row.VersionDiffers);
        Assert.Equal(differs, row.IsDifferent);
        Assert.False(row.EnabledDiffers);
    }

    [Fact]
    public void SameModCanDifferInBothStateAndVersion()
    {
        var left = Profile(Remote(42));
        var right = Profile(Remote(42, file: 8, enabled: false));
        var row = Assert.Single(left.CompareWith(right));
        Assert.True(row.EnabledDiffers);
        Assert.True(row.VersionDiffers);
        Assert.True(row.Matches(ProfileComparisonFilter.Shared));
        Assert.True(row.Matches(ProfileComparisonFilter.Differences));
    }

    [Theory]
    [InlineData("A/Lighting.pak", "a/LIGHTING.PAK", true)]
    [InlineData("A/Lighting.pak", "B/Lighting.pak", false)]
    [InlineData("A/Lighting.pak", "A/Lighting.zip", false)]
    public void OlderLocalImportsMatchByFullPath(string first, string second, bool shared)
    {
        var rows = Profile(Local(first)).CompareWith(Profile(Local(second)));
        Assert.Equal(shared ? 1 : 2, rows.Count);
        Assert.All(rows, row => Assert.Equal(shared, row.InBoth));
    }

    [Theory]
    [InlineData('A', true)]
    [InlineData('b', false)]
    public void HashedLocalImportsMatchByContentAcrossDirectories(char second, bool shared)
    {
        var left = Local($"first/local-{new string('a', 64)}.pak");
        var right = Local($"second/local-{new string(second, 64)}.pak");
        var rows = Profile(left).CompareWith(Profile(right));
        Assert.Equal(shared ? 1 : 2, rows.Count);
        Assert.All(rows, row => Assert.Equal(shared, row.InBoth));
    }

    [Fact]
    public void LegacyDuplicatesPairExactPinsBeforeVersionDifferences()
    {
        var left = Profile(Remote(7, 1), Remote(7, 2), Remote(7, 3));
        var right = Profile(Remote(7, 2), Remote(7, 9));
        var rows = left.CompareWith(right);
        Assert.Equal(3, rows.Count);
        Assert.Single(rows, row => row.VersionDiffers);
        Assert.Single(rows, row => row.Right is null);
        Assert.Equal(2, Assert.Single(rows, row => !row.IsDifferent).Left!.ModIoFileId);
        Assert.Equal(2, rows.Where(row => row.Right is not null).Select(row => row.Right!.Id).Distinct().Count());
    }

    [Fact]
    public void DuplicateCopiesWithOppositeEnabledStatesMatchRegardlessOfOrder()
    {
        var left = Profile(Remote(7, enabled: false), Remote(7));
        var right = Profile(Remote(7), Remote(7, enabled: false));
        Assert.Empty(left.CompareWith(right).FilterBy(ProfileComparisonFilter.Differences, ""));
    }

    [Fact]
    public void ComparingClonedProfilesDoesNotChangeTheActiveProfileOrItsMods()
    {
        var original = ModProfileCollection.CreateDefault(new("Solo", null, [Remote(1), Remote(2, enabled: false)]));
        var profiles = original.Create("Team", copyCurrent: true);
        var current = profiles.ActiveProfile;
        var before = current.Mods.ToArray();
        var copy = profiles.Profiles[0];

        var rows = current.CompareWith(copy);

        Assert.All(rows, row =>
        {
            Assert.NotEqual(row.Left!.Id, row.Right!.Id);
            Assert.False(row.IsDifferent);
        });
        Assert.Same(current, profiles.ActiveProfile);
        Assert.Equal(before, current.Mods);
        Assert.Empty(Profile().CompareWith(Profile()));
        Assert.Equal(2, Profile().CompareWith(current).Count(row => row.Left is null));
        Assert.Equal(2, current.CompareWith(Profile()).Count(row => row.Right is null));
    }

    private static SavedModProfile Profile(params ProfileMod[] mods) => new(Guid.NewGuid(), "Fixture", [.. mods]);
    private static ProfileMod Local(string path) => new(Guid.NewGuid(), "Local", path);
    private static ProfileMod Remote(long id, long file = 1, bool enabled = true) =>
        new(Guid.NewGuid(), $"Mod {id}", $"modio-{id}-{file}.zip", enabled, id, file);
}
