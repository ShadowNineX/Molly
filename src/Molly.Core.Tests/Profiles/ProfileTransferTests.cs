using Molly.Core.Profiles;

namespace Molly.Core.Tests.Profiles;

public sealed class ProfileTransferTests
{
    private static readonly ProfileMod Dependent = new(Guid.NewGuid(), "Dependent", "dependent.pak",
        ModIoId: 101, ModIoFileId: 1, RequiredModIoIds: [102]);
    private static readonly ProfileMod Requirement = new(Guid.NewGuid(), "Requirement", "requirement.pak",
        ModIoId: 102, ModIoFileId: 2);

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
}
