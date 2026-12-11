using Molly.Core.Integration;
using Molly.Core.Profiles;

namespace Molly.Core.Tests.Profiles;

public sealed class ModProfileTests
{
    private static readonly ProfileMod Dependent = new(Guid.NewGuid(), "Dependent", "dependent.pak",
        ModIoId: 41, RequiredModIoIds: [42]);
    private static readonly ProfileMod Requirement = new(Guid.NewGuid(), "Requirement", "requirement.pak", ModIoId: 42);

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
