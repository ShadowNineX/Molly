using Molly.Core.Integration;
using Molly.Core.Profiles;

namespace Molly.Core.Tests.Profiles;

public sealed class ModProfileTests
{
    private static readonly ProfileMod Dependent = new(Guid.NewGuid(), "Dependent", "dependent.pak",
        ModIoId: 41, RequiredModIoIds: [42]);
    private static readonly ProfileMod Requirement = new(Guid.NewGuid(), "Requirement", "requirement.pak", ModIoId: 42);

    [Fact]
    public void StagedDownloadsShareOneDependencyWalkAndPreserveUnrelatedMods()
    {
        var shared = Requirement with { Enabled = false, RequiredModIoIds = [100, 999] };
        var second = new ProfileMod(Guid.NewGuid(), "Second", "second.pak", ModIoId: 45, RequiredModIoIds: [42, 101]);
        var disabled = new ProfileMod(Guid.NewGuid(), "Disabled", "disabled.pak", Enabled: false,
            ModIoId: 47, RequiredModIoIds: [102]);
        ProfileMod File(long id) => new(Guid.NewGuid(), "Fixture", $"{id}.pak", Enabled: false, ModIoId: id);
        List<ProfileMod> staged = [shared, Dependent, second, disabled, File(100), File(101), File(102), File(42)];
        var original = staged.ToArray();

        staged.EnableKnownDependenciesFor(staged.Where(mod => mod.Enabled));

        Assert.Equal([42L, 41L, 45L, 100L, 101L], staged.Where(mod => mod.Enabled).Select(mod => mod.ModIoId!.Value));
        Assert.Equal(original.Select(mod => mod.Id), staged.Select(mod => mod.Id));
        Assert.False(original[0].Enabled);
    }

    [Fact]
    public void ChainedEditsEnableTransitiveDependenciesAndPreserveTheSourceProfile()
    {
        var third = new ProfileMod(Guid.NewGuid(), "Third", "third.pak", Enabled: false,
            ModIoId: 43, RequiredModIoIds: [42]);
        var original = new ModProfile("Source", null, [
            Dependent with { Enabled = false }, Requirement with { Enabled = false, RequiredModIoIds = [43] }, third
        ]);
        var edited = original.WithModEnabled(Dependent.Id, true).MoveMod(Dependent.Id, 2);

        Assert.Equal([42L, 43L, 41L], edited.Mods.Select(mod => mod.ModIoId!.Value));
        Assert.All(edited.Mods, mod => Assert.True(mod.Enabled));
        Assert.Equal([41L, 42L, 43L], original.Mods.Select(mod => mod.ModIoId!.Value));
        Assert.All(original.Mods, mod => Assert.False(mod.Enabled));
        Assert.Throws<InvalidOperationException>(() => edited.WithModEnabled(Requirement.Id, false));
        edited.EnsureEnabledDependencies();
    }

    [Fact]
    public void SpareDependencyCanBeDisabledOrRemovedWhileAnEnabledCopyRemains()
    {
        var spare = Requirement with { Id = Guid.NewGuid(), ModIoFileId = 99 };
        var profile = new ModProfile("Legacy", null, [Dependent, spare, Requirement]);

        var disabled = profile.WithModEnabled(spare.Id, false);
        disabled.EnsureEnabledDependencies();
        Assert.False(disabled.Mods[1].Enabled);
        Assert.True(disabled.Mods[2].Enabled);
        Assert.Equal([Dependent, Requirement], disabled.WithoutMods([spare.Id]).Mods);
        Assert.Equal([Dependent, spare], profile.WithoutMods([Requirement.Id]).Mods);
        Assert.Equal([Dependent, spare, Requirement], profile.Mods);
    }

    [Fact]
    public void EnablingADependentKeepsTheEnabledPinAndFollowsItsRequirements()
    {
        var old = Requirement with { Id = Guid.NewGuid(), Enabled = false, ModIoFileId = 1 };
        var current = Requirement with { ModIoFileId = 2, RequiredModIoIds = [43] };
        var child = new ProfileMod(Guid.NewGuid(), "Child", "child.pak", Enabled: false, ModIoId: 43);
        var profile = new ModProfile("Legacy", null, [Dependent with { Enabled = false }, old, current, child]);

        var enabled = profile.WithModEnabled(Dependent.Id, true);

        Assert.Equal([Dependent, old, current, child with { Enabled = true }], enabled.Mods);
        enabled.EnsureEnabledDependencies();
    }

    [Fact]
    public void DisabledCopiesCannotReplaceTheLastEnabledDependency()
    {
        var spare = Requirement with { Id = Guid.NewGuid(), Enabled = false };
        var profile = new ModProfile("Legacy", null, [Dependent, spare, Requirement]);

        Assert.Throws<InvalidOperationException>(() => profile.WithModEnabled(Requirement.Id, false));
        Assert.Throws<InvalidOperationException>(() => profile.WithoutMods([Requirement.Id]));
        Assert.Throws<InvalidOperationException>(() => profile.WithoutMods([spare.Id, Requirement.Id]));
    }

    [Fact]
    public void EnabledRequiredModAllowsApply()
    {
        var profile = new ModProfile("Test", null, [Dependent, Requirement]);

        Assert.Null(Record.Exception(profile.EnsureEnabledDependencies));
    }

    [Fact]
    public void DisabledRequiredModBlocksApply()
    {
        var profile = new ModProfile("Test", null, [Dependent, Requirement with { Enabled = false }]);

        var error = Assert.Throws<InvalidOperationException>(() =>
            new DrgPackageBuilder().Build("unused-stock.pak", profile, "unused-output.pak", TestContext.Current.CancellationToken));

        Assert.Contains("Dependent requires Requirement", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingRequiredModBlocksApply()
    {
        var profile = new ModProfile("Test", null, [Dependent]);

        var error = Assert.Throws<InvalidOperationException>(() =>
            new DrgPackageBuilder().Build("unused-stock.pak", profile, "unused-output.pak", TestContext.Current.CancellationToken));

        Assert.Contains("Dependent requires mod.io mod 42", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DisabledDependentDoesNotBlockApply()
    {
        var profile = new ModProfile("Test", null, [Dependent with { Enabled = false }]);

        Assert.Null(Record.Exception(profile.EnsureEnabledDependencies));
    }

    [Fact]
    public void RemovesSelectedModsAndTheirDependenciesTogether()
    {
        var first = new ProfileMod(Guid.NewGuid(), "First", "first.pak");
        var last = new ProfileMod(Guid.NewGuid(), "Last", "last.pak");
        var profile = new ModProfile("Test", null, [first, Dependent, Requirement, last]);

        var updated = profile.WithoutMods([Dependent.Id, Requirement.Id]);

        Assert.Equal([first, last], updated.Mods);
        Assert.Equal([first, Dependent, Requirement, last], profile.Mods);
    }

    [Fact]
    public void RejectsTheWholeRemovalIfAnEnabledModRequiresASelectedDependency()
    {
        var extra = new ProfileMod(Guid.NewGuid(), "Extra", "extra.pak");
        var profile = new ModProfile("Test", null, [extra, Dependent, Requirement]);

        var error = Assert.Throws<InvalidOperationException>(() => profile.WithoutMods([extra.Id, Requirement.Id]));

        Assert.Contains("Dependent requires Requirement", error.Message, StringComparison.Ordinal);
        Assert.Equal([extra, Dependent, Requirement], profile.Mods);
    }

    [Fact]
    public void UnlistedPrerequisitesUseFirstReferenceOrderAcrossEnabledMods()
    {
        var first = Dependent with { RequiredModIoIds = [73, 42, 61] };
        var second = new ProfileMod(Guid.NewGuid(), "Second dependent", "second.pak", ModIoId: 55,
            RequiredModIoIds: [61, 65, 41]);
        var disabled = new ProfileMod(Guid.NewGuid(), "Disabled dependent", "disabled.pak", Enabled: false,
            ModIoId: 56, RequiredModIoIds: [81]);
        var profile = new ModProfile("Test", null, [first, disabled, Requirement with { Enabled = false }, second]);

        Assert.Equal([73L, 61L, 65L], profile.GetUnlistedDependencyIds());
    }

    [Fact]
    public void ListedPrerequisitesAreExcludedFromRecovery()
    {
        var profile = new ModProfile("Test", null, [Dependent, Requirement]);

        Assert.Empty(profile.GetUnlistedDependencyIds());
    }

    [Fact]
    public void PreparationCanDiscoverUnlistedPrerequisites()
    {
        var profile = new ModProfile("Test", null, [Dependent]);

        Assert.Null(Record.Exception(() => profile.EnsureEnabledDependencies(allowUnlisted: true)));
        Assert.Equal([42L], profile.GetUnlistedDependencyIds());
    }

    [Fact]
    public void PreparationStillRejectsListedDisabledPrerequisites()
    {
        var dependent = Dependent with { RequiredModIoIds = [73, 42] };
        var profile = new ModProfile("Test", null, [dependent, Requirement with { Enabled = false }]);

        var error = Assert.Throws<InvalidOperationException>(() => profile.EnsureEnabledDependencies(allowUnlisted: true));

        Assert.Contains("Dependent requires Requirement", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PreparationDoesNotAttemptToDiscoverInvalidPrerequisiteIds()
    {
        var profile = new ModProfile("Test", null, [Dependent with { RequiredModIoIds = [0, -1] }]);

        Assert.Empty(profile.GetUnlistedDependencyIds());
        Assert.Throws<InvalidOperationException>(() => profile.EnsureEnabledDependencies(allowUnlisted: true));
    }
}
