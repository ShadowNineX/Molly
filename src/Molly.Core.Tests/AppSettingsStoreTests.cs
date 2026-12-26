using System.Text.Json;
using Molly.Core.Profiles;

namespace Molly.Core.Tests;

public sealed class AppSettingsStoreTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("molly-settings-");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string SettingsPath => Path.Combine(_root.FullName, "settings.json");
    private string ProfilesPath => Path.Combine(_root.FullName, "profiles.json");
    private AppSettingsStore Open() => new(_root.FullName);

    [Fact]
    public async Task FreshInstallEnablesThePatchAndBothLobbyOptionsUntilTheUserChangesThem()
    {
        var store = Open();
        var settings = await store.LoadAsync(Token);
        Assert.True(settings.DisableBuiltInModdingOnApply);
        Assert.True(settings.ShowLobbyModList);
        Assert.True(settings.LookupLobbyMods);

        var optedOut = settings with
        {
            DisableBuiltInModdingOnApply = false,
            ShowLobbyModList = false,
            LookupLobbyMods = false
        };
        await store.SaveAsync(optedOut, Token);
        Assert.Equal(optedOut, await Open().LoadAsync(Token));
    }

    [Theory]
    [InlineData("settings.json")]
    [InlineData("profiles.json")]
    [InlineData("profile.json")]
    public async Task ExistingInstallsKeepDisabledAndOmittedLobbyOptions(string fileName)
    {
        var path = Path.Combine(_root.FullName, fileName);
        const string json = """{"DisableBuiltInModdingOnApply":false,"ShowLobbyModList":false}""";
        await File.WriteAllTextAsync(path, json, Token);

        var settings = await Open().LoadAsync(Token);
        Assert.False(settings.DisableBuiltInModdingOnApply);
        Assert.False(settings.ShowLobbyModList);
        Assert.False(settings.LookupLobbyMods);
        Assert.Equal(json, await File.ReadAllTextAsync(path, Token));
        Assert.Equal(settings, await Open().LoadAsync(Token));
    }

    [Theory]
    [InlineData(WhatsNewFrequency.AfterUpdate)]
    [InlineData(WhatsNewFrequency.EveryLaunch)]
    [InlineData(WhatsNewFrequency.Never)]
    public async Task AllPreferencesAndLaunchHistoryShareOneFile(WhatsNewFrequency frequency)
    {
        var store = Open();
        var defaults = await store.LoadAsync(Token);
        Assert.Equal(WhatsNewFrequency.AfterUpdate, defaults.ShowWhatsNew);
        Assert.Empty(_root.EnumerateFiles());

        var settings = defaults with
        {
            GamePakPath = "FSD.pak",
            DisableBuiltInModdingOnApply = false,
            ShowLobbyModList = true,
            LookupLobbyMods = true,
            ShowWhatsNew = frequency
        };
        var launch = settings.OnLaunch(new Version(1, 1, 2, 0), new Version(1, 1, 1), false);
        await store.SaveAsync(launch.Settings, Token);
        var loaded = await Open().LoadAsync(Token);
        Assert.Equal(launch.Settings, loaded);
        Assert.Equal(frequency == WhatsNewFrequency.EveryLaunch,
            loaded.OnLaunch(new Version(1, 1, 2), null, false).ShowNotes);
        Assert.Equal("settings.json", Assert.Single(_root.EnumerateFiles()).Name);
        Assert.Contains(frequency.ToString(), await File.ReadAllTextAsync(SettingsPath, Token), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExistingLibraryMigratesOnceAndSubsequentSavesStayIndependent()
    {
        var id = Guid.NewGuid();
        var legacy = $$"""
            {"GamePakPath":"selected.pak","ActiveProfileId":"{{id}}",
             "DisableBuiltInModdingOnApply":false,"ShowLobbyModList":true,"LookupLobbyMods":true,
             "AppliedProfile":{"Name":"Active","GamePakPath":"applied.pak"},
             "Profiles":[{"Id":"{{id}}","Name":"Active","Mods":[]}]}
            """;
        await File.WriteAllTextAsync(ProfilesPath, legacy, Token);
        await File.WriteAllTextAsync(Path.Combine(_root.FullName, "profile.json"), """{"GamePakPath":"outdated.pak"}""", Token);

        var store = Open();
        var settings = await store.LoadAsync(Token);
        Assert.True(store.MigratedLegacySettings);
        Assert.True(settings.OnLaunch(new Version(1, 1, 2), null, store.MigratedLegacySettings).ShowNotes);
        Assert.Equal("selected.pak", settings.GamePakPath);
        Assert.False(settings.DisableBuiltInModdingOnApply);
        Assert.True(settings.ShowLobbyModList);
        Assert.True(settings.LookupLobbyMods);
        Assert.Equal(WhatsNewFrequency.AfterUpdate, settings.ShowWhatsNew);
        var reopened = Open();
        Assert.Equal(settings, await reopened.LoadAsync(Token));
        Assert.False(reopened.MigratedLegacySettings);
        var profiles = new ProfileStore(_root.FullName);
        var original = await profiles.LoadAsync(Token);
        Assert.Equal(id, original.ActiveProfileId);
        Assert.Equal("applied.pak", original.AppliedProfile?.GamePakPath);

        var changed = settings with { ShowWhatsNew = WhatsNewFrequency.Never, LookupLobbyMods = false };
        await store.SaveAsync(changed, Token);
        Assert.Equal(legacy, await File.ReadAllTextAsync(ProfilesPath, Token));
        Assert.Equal(changed, await Open().LoadAsync(Token));
        string before = await File.ReadAllTextAsync(SettingsPath, Token);
        Assert.DoesNotContain("Profiles", before, StringComparison.Ordinal);
        Assert.DoesNotContain("applied.pak", before, StringComparison.Ordinal);

        await profiles.SaveAsync(original.Create("Second", copyCurrent: true), Token);
        var saved = await profiles.LoadAsync(Token);
        await profiles.SaveAsync(saved.Select(id), Token);
        Assert.Equal(before, await File.ReadAllTextAsync(SettingsPath, Token));
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(ProfilesPath, Token));
        foreach (var name in new[] { "Settings", "GamePakPath", "DisableBuiltInModdingOnApply",
            "ShowLobbyModList", "LookupLobbyMods", "ShowWhatsNew", "LastOpenedVersion" })
            Assert.False(document.RootElement.TryGetProperty(name, out _), name);
        Assert.Equal(2, saved.Profiles.Count);
        Assert.Equal(original.AppliedProfile, saved.AppliedProfile);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PatchDefaultsOnIndependentlyOfLegacyLaunchFlagsAndHonorsOptOut(bool oldFlag)
    {
        var store = Open();
        Assert.True((await store.LoadAsync(Token)).DisableBuiltInModdingOnApply);
        var id = Guid.NewGuid();
        var legacy = $$"""
            {"ActiveProfileId":"{{id}}","DisableBuiltInModding":{{JsonSerializer.Serialize(oldFlag)}},"Profiles":[{"Id":"{{id}}","Name":"Existing","Mods":[]}]}
            """;
        await File.WriteAllTextAsync(ProfilesPath, legacy, Token);
        var existing = await store.LoadAsync(Token);
        Assert.True(existing.DisableBuiltInModdingOnApply);
        await store.SaveAsync(existing with { DisableBuiltInModdingOnApply = false }, Token);
        var reopened = Open();
        var saved = await reopened.LoadAsync(Token);
        Assert.False(saved.DisableBuiltInModdingOnApply);
        await reopened.SaveAsync(saved with { DisableBuiltInModdingOnApply = true }, Token);
        Assert.True((await store.LoadAsync(Token)).DisableBuiltInModdingOnApply);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("""{"ShowWhatsNew":"Invalid"}""")]
    [InlineData("""{"ShowWhatsNew":80}""")]
    [InlineData("""{"LastOpenedVersion":"broken"}""")]
    [InlineData("""{"ShowLobbyModList":true,"ShowLobbyModList":false}""")]
    public async Task InvalidSettingsAreNeverReplacedFromProfiles(string json)
    {
        await File.WriteAllTextAsync(ProfilesPath, """{"GamePakPath":"previous.pak"}""", Token);
        await File.WriteAllTextAsync(SettingsPath, json, Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => Open().LoadAsync(Token));
        Assert.Equal(json, await File.ReadAllTextAsync(SettingsPath, Token));
    }

    [Fact]
    public async Task ASecondWindowCannotReplaceNewerPreferences()
    {
        var first = Open();
        var second = Open();
        var settings = await first.LoadAsync(Token);
        await second.LoadAsync(Token);
        var changed = settings with { ShowWhatsNew = WhatsNewFrequency.Never };
        await first.SaveAsync(changed, Token);
        await Assert.ThrowsAsync<AppSettingsChangedException>(() => second.SaveAsync(settings, Token));
        Assert.Equal(changed, await Open().LoadAsync(Token));
        Assert.Single(_root.EnumerateFiles());
    }

    public void Dispose() => _root.Delete(recursive: true);
}
