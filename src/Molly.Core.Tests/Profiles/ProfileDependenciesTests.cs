using Molly.Core.Profiles;

namespace Molly.Core.Tests.Profiles;

public sealed class ProfileDependenciesTests
{
    [Fact]
    public void DeepCycleEnablesEveryRequiredModWithoutChangingLoadOrderOrSource()
    {
        const int count = 5000;
        var entries = Enumerable.Range(1, count).Reverse()
            .Select(i => Mod(i, i == count ? 1 : i + 1)).ToList();
        var profile = new ModProfile("Long chain", null, entries);

        var enabled = profile.WithModEnabled(entries[^1].Id, true);

        enabled.EnsureEnabledDependencies();
        Assert.Equal(entries.Select(mod => mod.Id), enabled.Mods.Select(mod => mod.Id));
        Assert.All(enabled.Mods, mod => Assert.True(mod.Enabled));
        Assert.All(entries, mod => Assert.False(mod.Enabled));
    }

    [Fact]
    public void EnablingThroughAnAlreadyEnabledParentRepairsItsMissingDescendantOnly()
    {
        var root = Mod(1, 2, 2, 1) with { Enabled = true };
        var parent = Mod(2, 3) with { Enabled = true };
        var leaf = Mod(3, 3);
        List<ProfileMod> staged = [leaf, Mod(4, 5), parent, Mod(5, 4), root];
        staged.EnableKnownDependenciesFor([root, root]);

        Assert.Equal([true, false, true, false, true], staged.Select(mod => mod.Enabled));
        Assert.Same(parent, staged[2]);
        Assert.Same(root, staged[4]);
        Assert.False(leaf.Enabled);
    }

    [Fact]
    public void EmptySelectionDoesNotRepairUnrelatedIncompleteProfiles()
    {
        List<ProfileMod> staged = [Mod(1, 2) with { Enabled = true }, Mod(2)];
        var before = staged.ToArray();
        staged.EnableKnownDependenciesFor([]);
        Assert.Equal(before, staged);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(42, 2)]
    [InlineData(1009, 6)]
    public void GeneratedGraphsMatchIndependentReachabilityCheck(int seed, int fanout)
    {
        // A simple fixed point calculation provides an independent check for cycles, shared
        // prerequisites and references to IDs that have not yet been downloaded.
        const int count = 64;
        var random = new Random(seed);
        var graph = Enumerable.Range(1, count).Select(i => Mod(i, Enumerable.Range(0, fanout)
            .Select(_ => random.NextInt64(1, count + 10)).ToArray())).ToList();
        var root = graph[0];
        var expected = new HashSet<long> { 1 };
        int before;
        do
        {
            before = expected.Count;
            foreach (var mod in graph)
                if (expected.Contains(mod.ModIoId!.Value)) expected.UnionWith(mod.RequiredModIoIds!);
        } while (expected.Count != before);

        var reversed = new ModProfile("Reversed", null, graph.AsEnumerable().Reverse().ToList());
        var result = reversed.WithModEnabled(root.Id, true);

        Assert.All(result.Mods, mod => Assert.Equal(expected.Contains(mod.ModIoId!.Value), mod.Enabled));
        Assert.Equal(expected.Where(id => id > count).Order(), result.GetUnlistedDependencyIds().Order());
        result.EnsureEnabledDependencies(allowUnlisted: true);
        Assert.All(graph, mod => Assert.False(mod.Enabled));
    }

    [Theory]
    [InlineData(0, 2, 2, 3, 1)]
    [InlineData(2, -2, 3, 1, 2)]
    [InlineData(1, 0, 1, 2, 3)]
    [InlineData(0, -1, 1, 2, 3)]
    [InlineData(2, 1, 1, 2, 3)]
    [InlineData(1, int.MaxValue, 1, 2, 3)]
    [InlineData(1, int.MinValue, 1, 2, 3)]
    public void RelativeMovesKeepPinsAndLeaveTheSourceUntouched(int index, int offset, int first, int second, int third)
    {
        var profile = new ModProfile("Original", null, [Mod(1), Mod(2), Mod(3)]);
        var moved = profile.MoveMod(profile.Mods[index].Id, offset);
        Assert.Equal([first, second, third], moved.Mods.Select(mod => (int)mod.ModIoId!.Value));
        Assert.Equal([1L, 2L, 3L], profile.Mods.Select(mod => mod.ModIoId!.Value));
        foreach (var mod in moved.Mods) Assert.Contains(mod, profile.Mods);
    }

    [Fact]
    public void StaleSelectionDoesNotMoveOrEnableAnotherRow()
    {
        var profile = new ModProfile("Original", null, [Mod(1), Mod(2)]);
        Assert.Same(profile, profile.MoveMod(Guid.NewGuid(), 1));
        Assert.Same(profile, profile.WithModEnabled(Guid.NewGuid(), true));
        Assert.All(profile.Mods, mod => Assert.False(mod.Enabled));
    }

    private static ProfileMod Mod(long id, params long[] dependencies) =>
        new(Guid.NewGuid(), $"Mod {id}", $"{id}.pak", Enabled: false,
            ModIoId: id, ModIoFileId: id + 100, RequiredModIoIds: dependencies);
}
