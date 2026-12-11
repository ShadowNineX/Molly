using System.Text.Json;
using Molly.Core.ModIo;
using Molly.Core.Profiles;

namespace Molly.Core.Tests.Profiles;

public sealed class ProfileStoreTests : IDisposable
{
    private readonly DirectoryInfo _dataDirectory = Directory.CreateTempSubdirectory("molly-profile-tests-");

    [Fact]
    public void CreateRejectsDuplicateProfileNamesAfterTrimming()
    {
        var profiles = ModProfileCollection.CreateDefault().Create("Hazard 5", copyCurrent: false);

        var error = Assert.Throws<InvalidOperationException>(() => profiles.Create(" hazard 5 ", copyCurrent: false));

        Assert.Contains("name already exists", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LegacyProfileMigratesWithDependencies()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var legacyPath = Path.Combine(_dataDirectory.FullName, "profile.json");
        var mod = new ProfileMod(Guid.NewGuid(), "Legacy mod", "legacy.pak", ModIoId: 101, RequiredModIoIds: [102]);
        var legacy = new ModProfile("Before profiles", "stock.pak", [mod]);
        await File.WriteAllTextAsync(legacyPath, JsonSerializer.Serialize(legacy), cancellation);
        var store = new ProfileStore(_dataDirectory.FullName);

        var migrated = await store.LoadAsync(cancellation);
        var reopened = await store.LoadAsync(cancellation);

        Assert.Equal(legacy.GamePakPath, migrated.GamePakPath);
        Assert.Equal(legacy.Name, migrated.ActiveProfile.Name);
        var entry = Assert.Single(migrated.ActiveProfile.Mods);
        Assert.Equal(mod.Id, entry.Id);
        Assert.Equal(mod.RequiredModIoIds, entry.RequiredModIoIds);
        Assert.Equal(migrated.ActiveProfileId, reopened.ActiveProfileId);
        Assert.True(File.Exists(legacyPath));
    }

    [Fact]
    public async Task CopiedProfileAndActiveSelectionPersist()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var mod = new ProfileMod(Guid.NewGuid(), "Pinned mod", "pinned.pak", Enabled: false, ModIoId: 101, ModIoFileId: 11,
            ApprovalCategory: ModIoApprovalCategory.Verified);
        var original = ModProfileCollection.CreateDefault(new ModProfile("Original", null, [mod]));
        var empty = original.Create("Empty", copyCurrent: false);
        var copied = empty.Select(original.ActiveProfileId).Create(" Copy ", copyCurrent: true);
        var store = new ProfileStore(_dataDirectory.FullName);

        await store.SaveAsync(copied, cancellation);
        var reopened = await store.LoadAsync(cancellation);

        Assert.Equal(copied.ActiveProfileId, reopened.ActiveProfileId);
        Assert.Equal("Copy", reopened.ActiveProfile.Name);
        Assert.Empty(reopened.Select(empty.ActiveProfileId).ActiveProfile.Mods);
        Assert.Equal(mod, Assert.Single(reopened.Select(original.ActiveProfileId).ActiveProfile.Mods));
        var clone = Assert.Single(reopened.ActiveProfile.Mods);
        Assert.NotEqual(mod.Id, clone.Id);
        Assert.Equal(mod with { Id = clone.Id }, clone);
    }

    public void Dispose()
    {
        foreach (var file in _dataDirectory.EnumerateFiles()) file.Delete();
        _dataDirectory.Delete();
    }
}
