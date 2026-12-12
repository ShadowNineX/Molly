using System.Text.Json;
using Molly.Core.ModIo;
using Molly.Core.Profiles;

namespace Molly.Core.Tests.Profiles;

public sealed class ProfileStoreTests : IDisposable
{
    private readonly DirectoryInfo _dataDirectory = Directory.CreateTempSubdirectory("molly-profile-tests-");

    [Fact]
    public async Task LobbyActivationRequiresOptInAndUsesTheAppliedGameEvenAfterProfileChanges()
    {
        var token = TestContext.Current.CancellationToken;
        var store = new ProfileStore(_dataDirectory.FullName);
        var initial = await store.LoadAsync(token);
        Assert.False(initial.ShowLobbyModList);
        var applied = initial with { AppliedProfile = new AppliedModProfile("applied.pak", "Default") };
        await store.SaveAsync(applied, token);
        Assert.Null(await store.ReadLobbyOptionsAsync(token));

        var other = applied.Create("Other", copyCurrent: false) with { ShowLobbyModList = true, GamePakPath = "other.pak" };
        await store.SaveAsync(other, token);
        var reader = new ProfileStore(_dataDirectory.FullName);
        Assert.Equal("applied.pak", (await reader.ReadLobbyOptionsAsync(token))?.AppliedProfile?.GamePakPath);
        await store.SaveAsync(applied with { LookupLobbyMods = true }, token);
        var lookup = await reader.ReadLobbyOptionsAsync(token);
        Assert.True(lookup?.LookupLobbyMods);
        Assert.False(lookup?.ShowLobbyModList);
        await store.SaveAsync(other with { AppliedProfile = null }, token);
        Assert.Null(await reader.ReadLobbyOptionsAsync(token));
    }

    [Fact]
    public async Task LobbyActivationNeverMigratesOrCreatesProfiles()
    {
        var token = TestContext.Current.CancellationToken;
        var store = new ProfileStore(_dataDirectory.FullName);
        Assert.Null(await store.ReadLobbyOptionsAsync(token));
        await File.WriteAllTextAsync(Path.Combine(_dataDirectory.FullName, "profile.json"), "{}", token);
        Assert.Null(await store.ReadLobbyOptionsAsync(token));
        Assert.False(File.Exists(Path.Combine(_dataDirectory.FullName, "profiles.json")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PatchDefaultsOnIndependentlyOfLegacyLaunchFlagsAndHonorsOptOut(bool oldFlag)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var store = new ProfileStore(_dataDirectory.FullName);
        Assert.True((await store.LoadAsync(cancellation)).DisableBuiltInModdingOnApply);
        var id = Guid.NewGuid();
        var legacy = $$"""
            {"ActiveProfileId":"{{id}}","DisableBuiltInModding":{{JsonSerializer.Serialize(oldFlag)}},"Profiles":[{"Id":"{{id}}","Name":"Existing","Mods":[]}]}
            """;
        await File.WriteAllTextAsync(Path.Combine(_dataDirectory.FullName, "profiles.json"), legacy, cancellation);
        var existing = await store.LoadAsync(cancellation);
        Assert.True(existing.DisableBuiltInModdingOnApply);

        var optedOut = existing with { DisableBuiltInModdingOnApply = false };
        await store.SaveAsync(optedOut.Create("Second", copyCurrent: false), cancellation);
        var reopened = new ProfileStore(_dataDirectory.FullName);
        var saved = await reopened.LoadAsync(cancellation);
        Assert.False(saved.DisableBuiltInModdingOnApply);
        Assert.False(saved.Select(id).DisableBuiltInModdingOnApply);

        await reopened.SaveAsync(saved with { DisableBuiltInModdingOnApply = true }, cancellation);
        Assert.True((await store.LoadAsync(cancellation)).DisableBuiltInModdingOnApply);
    }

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

    [Theory]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("""{"Name":"Legacy","Mods":null}""")]
    [InlineData("""{"Name":"Legacy","Mods":[null]}""")]
    [InlineData("""{"Name":"Legacy","Mods":[],"Mods":[]}""")]
    public async Task InvalidLegacyProfileIsNeverMigrated(string json)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var legacyPath = Path.Combine(_dataDirectory.FullName, "profile.json");
        await File.WriteAllTextAsync(legacyPath, json, cancellation);
        var store = new ProfileStore(_dataDirectory.FullName);

        await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(cancellation));

        Assert.False(File.Exists(Path.Combine(_dataDirectory.FullName, "profiles.json")));
        Assert.Equal(json, await File.ReadAllTextAsync(legacyPath, cancellation));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"Id":"1560b1c9-f367-41cf-b8ed-d45a32a91812","Name":"Test","Mods":[null]}""")]
    [InlineData("""{"Id":"1560b1c9-f367-41cf-b8ed-d45a32a91812","Name":"Test","Mods":[{}]}""")]
    public async Task InvalidLibraryDoesNotFallBackToLegacyAndCanBeRetried(string profile)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var path = Path.Combine(_dataDirectory.FullName, "profiles.json");
        var json = $$"""
            {"ActiveProfileId":"1560b1c9-f367-41cf-b8ed-d45a32a91812","Profiles":[{{profile}}]}
            """;
        await File.WriteAllTextAsync(path, json, cancellation);
        await File.WriteAllTextAsync(Path.Combine(_dataDirectory.FullName, "profile.json"),
            JsonSerializer.Serialize(ModProfile.CreateDefault()), cancellation);
        var store = new ProfileStore(_dataDirectory.FullName);

        await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(cancellation));
        Assert.Equal(json, await File.ReadAllTextAsync(path, cancellation));

        var repaired = ModProfileCollection.CreateDefault();
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(repaired), cancellation);
        Assert.Equal(repaired.ActiveProfileId, (await store.LoadAsync(cancellation)).ActiveProfileId);
    }

    [Fact]
    public async Task DuplicateModIdsCannotReplaceSavedLibrary()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var store = new ProfileStore(_dataDirectory.FullName);
        var original = ModProfileCollection.CreateDefault();
        await store.SaveAsync(original, cancellation);
        var mod = new ProfileMod(Guid.NewGuid(), "First", "first.pak");
        var duplicate = mod with { Name = "Second", ArchivePath = "second.pak" };
        var invalid = original.WithBuildProfile(original.BuildProfile() with { Mods = [mod, duplicate] });

        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(invalid, cancellation));

        Assert.Empty((await store.LoadAsync(cancellation)).ActiveProfile.Mods);
        Assert.Single(_dataDirectory.EnumerateFiles());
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
