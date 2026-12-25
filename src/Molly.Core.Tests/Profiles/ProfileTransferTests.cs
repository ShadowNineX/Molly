using Molly.Core.Profiles;

namespace Molly.Core.Tests.Profiles;

public sealed class ProfileTransferTests
{
    private static readonly ProfileMod Dependent = new(Guid.NewGuid(), "Dependent", "dependent.pak",
        ModIoId: 101, ModIoFileId: 1, RequiredModIoIds: [102]);
    private static readonly ProfileMod Requirement = new(Guid.NewGuid(), "Requirement", "requirement.pak",
        ModIoId: 102, ModIoFileId: 2);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FluentTransfersPreserveDependencyAndSourceRules(bool move)
    {
        var (profiles, destination) = CreateProfiles([Dependent, Requirement]);
        var expected = ProfileTransfer.Transfer(profiles, [Dependent.Id], destination, move);
        var result = move
            ? profiles.MoveModsTo(destination, [Dependent.Id])
            : profiles.CopyModsTo(destination, [Dependent.Id]);

        Assert.Equal(expected.AddedCount, result.AddedCount);
        Assert.Equal(expected.Collection.ActiveProfile.Mods, result.Collection.ActiveProfile.Mods);
        Assert.Equal([Dependent.ModIoId, Requirement.ModIoId],
            result.Collection.Select(destination).ActiveProfile.Mods.Select(mod => mod.ModIoId));
        Assert.Empty(profiles.Select(destination).ActiveProfile.Mods);
        Assert.Throws<InvalidOperationException>(() => profiles.MoveModsTo(destination, [Requirement.Id]));
    }

    [Fact]
    public void CopyCarriesDependencyAndKeepsSource()
    {
        var (profiles, destination) = CreateProfiles([Dependent, Requirement]);

        var result = ProfileTransfer.Transfer(profiles, [Dependent.Id], destination, move: false);

        Assert.Equal(2, result.AddedCount);
        Assert.Equal([Dependent, Requirement], result.Collection.ActiveProfile.Mods);
        Assert.Collection(result.Collection.Select(destination).ActiveProfile.Mods,
            mod =>
            {
                Assert.Equal(Dependent.RequiredModIoIds, mod.RequiredModIoIds);
                Assert.NotSame(Dependent.RequiredModIoIds, mod.RequiredModIoIds);
                Assert.Equal(Dependent with { Id = mod.Id, RequiredModIoIds = mod.RequiredModIoIds }, mod);
            },
            mod => Assert.Equal(Requirement with { Id = mod.Id }, mod));
        Assert.DoesNotContain(result.Collection.Select(destination).ActiveProfile.Mods,
            mod => mod.Id == Dependent.Id || mod.Id == Requirement.Id);
    }

    [Fact]
    public void CopiedDependenciesKeepRelativeLoadOrder()
    {
        var (profiles, destination) = CreateProfiles([Requirement, Dependent]);

        var result = ProfileTransfer.Transfer(profiles, [Dependent.Id], destination, move: false);

        Assert.Equal([Requirement.ModIoId, Dependent.ModIoId],
            result.Collection.Select(destination).ActiveProfile.Mods.Select(mod => mod.ModIoId));
    }

    [Fact]
    public void CopyEnablesExistingTransitiveDependencies()
    {
        var transitive = new ProfileMod(Guid.NewGuid(), "Transitively required", "transitive.pak", ModIoId: 103);
        var requirement = Requirement with { RequiredModIoIds = [103] };
        var (profiles, destination) = CreateProfiles([Dependent, requirement, transitive]);
        var target = profiles.Select(destination);
        var disabled = requirement with { Id = Guid.NewGuid(), Enabled = false };
        profiles = target.WithBuildProfile(target.BuildProfile() with { Mods = [disabled] }).Select(profiles.ActiveProfileId);

        var result = ProfileTransfer.Transfer(profiles, [Dependent.Id], destination, move: false);

        var copied = result.Collection.Select(destination).ActiveProfile.Mods;
        Assert.Equal(2, result.AddedCount);
        Assert.Equal([requirement.ModIoId, Dependent.ModIoId, transitive.ModIoId], copied.Select(mod => mod.ModIoId));
        Assert.Equal(disabled with { Enabled = true }, copied[0]);
        Assert.All(copied, mod => Assert.True(mod.Enabled));
    }

    [Fact]
    public void RepeatedCopyDoesNotDuplicateMods()
    {
        var (profiles, destination) = CreateProfiles([Dependent, Requirement]);
        var copied = ProfileTransfer.Transfer(profiles, [Dependent.Id], destination, move: false);

        var result = ProfileTransfer.Transfer(copied.Collection, [Dependent.Id], destination, move: false);

        Assert.Equal(0, result.AddedCount);
        Assert.Equal(copied.Collection.Select(destination).ActiveProfile.Mods,
            result.Collection.Select(destination).ActiveProfile.Mods);
    }

    [Fact]
    public void MoveRefusesToBreakSourceProfile()
    {
        var (profiles, destination) = CreateProfiles([Dependent, Requirement]);

        var error = Assert.Throws<InvalidOperationException>(() =>
            ProfileTransfer.Transfer(profiles, [Requirement.Id], destination, move: true));

        Assert.Contains("Dependent still needs", error.Message, StringComparison.Ordinal);
        Assert.Equal([Dependent, Requirement], profiles.ActiveProfile.Mods);
        Assert.Empty(profiles.Select(destination).ActiveProfile.Mods);
    }

    [Fact]
    public void TransferUsesTheEnabledDependencyPinInEitherProfile()
    {
        var disabled = Requirement with { Id = Guid.NewGuid(), Enabled = false, ModIoFileId = 99 };
        var (profiles, destination) = CreateProfiles([Dependent, disabled, Requirement]);
        var copied = profiles.CopyModsTo(destination, [Dependent.Id]).Collection.Select(destination);
        Assert.Equal([1L, 2L], copied.ActiveProfile.Mods.Select(mod => mod.ModIoFileId!.Value));

        var target = profiles.Select(destination);
        var withPins = target.WithBuildProfile(target.BuildProfile() with { Mods = [disabled, Requirement] });
        var moved = withPins.Select(profiles.ActiveProfileId).MoveModsTo(destination, [Dependent.Id]);
        var mods = moved.Collection.Select(destination).ActiveProfile.Mods;
        Assert.Equal([disabled, Requirement], mods.Take(2));
        Assert.Equal(Dependent.ModIoId, mods[2].ModIoId);
    }

    [Fact]
    public void MovingASpareDependencyRequiresAnEnabledCopyInTheSource()
    {
        var spare = Requirement with { Id = Guid.NewGuid(), ModIoFileId = 99 };
        var (profiles, destination) = CreateProfiles([Dependent, spare, Requirement]);

        var moved = profiles.MoveModsTo(destination, [spare.Id]).Collection;
        Assert.Equal([Dependent, Requirement], moved.ActiveProfile.Mods);
        moved.BuildProfile().EnsureEnabledDependencies();
        Assert.Equal(99, Assert.Single(moved.Select(destination).ActiveProfile.Mods).ModIoFileId);

        var (disabled, other) = CreateProfiles([Dependent, spare, Requirement with { Enabled = false }]);
        Assert.Throws<InvalidOperationException>(() => disabled.MoveModsTo(other, [spare.Id]));
        Assert.Throws<InvalidOperationException>(() => profiles.MoveModsTo(destination, [spare.Id, Requirement.Id]));
    }

    [Fact]
    public void MovePreservesSourceDependencies()
    {
        var (profiles, destination) = CreateProfiles([Dependent, Requirement]);

        var result = ProfileTransfer.Transfer(profiles, [Dependent.Id], destination, move: true);

        Assert.Equal(Requirement, Assert.Single(result.Collection.ActiveProfile.Mods));
        Assert.Equal([Dependent.ModIoId, Requirement.ModIoId],
            result.Collection.Select(destination).ActiveProfile.Mods.Select(mod => mod.ModIoId));
    }

    [Fact]
    public void MoveRefusesConflictingPinnedVersion()
    {
        var (profiles, destination) = CreateProfiles([Dependent, Requirement]);
        var existing = Dependent with { Id = Guid.NewGuid(), ModIoFileId = 99 };
        var target = profiles.Select(destination);
        profiles = target.WithBuildProfile(target.BuildProfile() with { Mods = [existing] })
            .Select(profiles.ActiveProfileId);

        var error = Assert.Throws<InvalidOperationException>(() =>
            ProfileTransfer.Transfer(profiles, [Dependent.Id], destination, move: true));

        Assert.Contains("already has a different version of Dependent", error.Message, StringComparison.Ordinal);
        Assert.Equal([Dependent, Requirement], profiles.ActiveProfile.Mods);
        Assert.Equal(existing, Assert.Single(profiles.Select(destination).ActiveProfile.Mods));
    }

    private static (ModProfileCollection Profiles, Guid Destination) CreateProfiles(List<ProfileMod> mods)
    {
        var source = ModProfileCollection.CreateDefault(new ModProfile("Source", null, mods));
        var destination = source.Create("Destination", copyCurrent: false);
        return (destination.Select(source.ActiveProfileId), destination.ActiveProfileId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InvalidSelectionsRejectTheEntireTransferWithoutChangingEitherProfile(bool move)
    {
        var (profiles, destination) = CreateProfiles([Dependent, Requirement]);
        void Transfer(Guid target, params Guid[] selection) =>
            ProfileTransfer.Transfer(profiles, selection, target, move);
        Assert.Throws<InvalidOperationException>(() => Transfer(destination));
        Assert.Throws<InvalidOperationException>(() => Transfer(destination, Dependent.Id, Guid.NewGuid()));
        Assert.Throws<InvalidOperationException>(() => Transfer(profiles.ActiveProfileId, Dependent.Id));
        Assert.Throws<InvalidOperationException>(() => Transfer(Guid.NewGuid(), Dependent.Id));
        Assert.Equal([Dependent, Requirement], profiles.ActiveProfile.Mods);
        Assert.Empty(profiles.Select(destination).ActiveProfile.Mods);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingTransitiveDependencyLeavesNoPartialCopyOrMove(bool move)
    {
        var broken = Requirement with { RequiredModIoIds = [103] };
        var (profiles, destination) = CreateProfiles([Dependent, broken]);
        var failure = Assert.Throws<InvalidOperationException>(() =>
            ProfileTransfer.Transfer(profiles, [Dependent.Id], destination, move));
        Assert.Contains("103", failure.Message, StringComparison.Ordinal);
        Assert.Equal([Dependent, broken], profiles.ActiveProfile.Mods);
        Assert.Empty(profiles.Select(destination).ActiveProfile.Mods);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CycleTransferredTogetherKeepsUniqueIdsAndLoadOrder(bool move)
    {
        var cycle = Requirement with { RequiredModIoIds = [101] };
        var (profiles, destination) = CreateProfiles([cycle, Dependent]);
        var result = ProfileTransfer.Transfer(profiles, [Dependent.Id, cycle.Id, Dependent.Id], destination, move);
        Assert.Equal(2, result.SelectedCount);
        Assert.Equal(2, result.AddedCount);
        Assert.Equal(move ? 0 : 2, result.Collection.ActiveProfile.Mods.Count);
        var target = result.Collection.Select(destination).BuildProfile();
        Assert.Equal([102L, 101L], target.Mods.Select(mod => mod.ModIoId!.Value));
        Assert.Equal(2, target.Mods.Select(mod => mod.Id).Distinct().Count());
        target.EnsureEnabledDependencies();
    }
}
