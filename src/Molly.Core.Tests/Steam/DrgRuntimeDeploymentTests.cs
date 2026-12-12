using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Molly.Core.Profiles;
using Molly.Core.Steam;

namespace Molly.Core.Tests.Steam;

public sealed class DrgRuntimeDeploymentTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("molly-drg-runtime-");
    private readonly SteamInstallation _installation;
    private readonly DrgRuntimeDeployment _deployment;

    public DrgRuntimeDeploymentTests()
    {
        var game = Path.Combine(_root.FullName, "FSD");
        Directory.CreateDirectory(Path.Combine(game, "Content", "Paks"));
        Directory.CreateDirectory(Path.Combine(game, "Binaries", "Win64"));
        var stock = Path.Combine(game, "Content", "Paks", SteamInstallation.GamePakName);
        File.WriteAllBytes(stock, [1, 2, 3]);
        _installation = new SteamInstallation(stock, null, null);
        _deployment = new DrgRuntimeDeployment(Path.Combine(_root.FullName, "Molly"), static () => { });
    }

    [Fact]
    public async Task MigrationRemovesOnlyTheJournaledAudioProxyAndInstallsInsideMolly()
    {
        var root = _installation.GameBinariesDirectory;
        var oldDll = Path.Combine(root, "x3daudio1_7.dll");
        var oldConfig = Path.Combine(root, "Molly.Proxy.json");
        File.WriteAllText(oldDll, "old");
        File.WriteAllText(oldConfig, "{}");
        var journal = Directory.CreateDirectory(Path.Combine(_root.FullName, "Molly", "deployment"));
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())));
        var statePath = Path.Combine(journal.FullName, $"proxy-{key}.json");
        var state = new DrgRuntimeState(Convert.ToHexString(SHA256.HashData("old"u8)),
            Convert.ToHexString(SHA256.HashData("{}"u8)));
        File.WriteAllBytes(statePath, JsonSerializer.SerializeToUtf8Bytes(state, DrgRuntimeJsonContext.Default.DrgRuntimeState));

        _deployment.EnsureCanApply(_installation);
        Assert.True(File.Exists(oldDll));
        await Assert.ThrowsAsync<IOException>(() => _deployment.ApplyAsync(_installation, new byte[] { 1 }, [],
            false, true, null, TestContext.Current.CancellationToken, deployProfile: () => throw new IOException("PAK failed")));
        Assert.Equal("old", File.ReadAllText(oldDll));
        Assert.Equal("{}", File.ReadAllText(oldConfig));
        Assert.False(_deployment.IsInstalled(_installation));
        await _deployment.ApplyAsync(_installation, new byte[] { 1 }, [], false, true, null,
            TestContext.Current.CancellationToken);
        Assert.False(File.Exists(oldDll));
        Assert.False(File.Exists(oldConfig));
        Assert.False(File.Exists(statePath));
        Assert.True(File.Exists(Path.Combine(root, "ue4ss/Mods/Molly/Molly.Runtime.dll")));
        File.WriteAllText(oldDll, "another manager");
        await _deployment.RemoveAsync(_installation, TestContext.Current.CancellationToken);
        Assert.Equal("another manager", File.ReadAllText(oldDll));
    }

    [Fact]
    public async Task InstallsRuntimeConfigurationAndRemovesItAsOneOwnedDeployment()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var mod = new ProfileMod(Guid.NewGuid(), "Crystals", "crystals.pak", ModIoId: 42, Version: "2.1");
        await _deployment.ApplyAsync(_installation, new byte[] { 9, 8, 7 }, [mod],
            publishLobbyMods: true, lookupLobbyMods: true, apiKey: "api-key", cancellationToken: cancellation);

        var directory = _installation.GameBinariesDirectory;
        var runtime = Path.Combine(directory, DrgRuntimeDeployment.RuntimeDllName);
        var config = Path.Combine(directory, DrgRuntimeDeployment.ConfigurationName);
        Assert.True(_deployment.IsInstalled(_installation));
        Assert.Equal(new byte[] { 9, 8, 7 }, await File.ReadAllBytesAsync(runtime, cancellation));
        using (var json = JsonDocument.Parse(await File.ReadAllTextAsync(config, cancellation)))
        {
            Assert.True(json.RootElement.GetProperty("PublishLobbyMods").GetBoolean());
            Assert.True(json.RootElement.GetProperty("LookupLobbyMods").GetBoolean());
            Assert.Equal("[{\"name\":\"42\",\"version\":\"2.1\",\"category\":3}]",
                json.RootElement.GetProperty("Payload").GetString());
            Assert.NotEqual("api-key", json.RootElement.GetProperty("ApiKeyProtected").GetString());
        }

        await _deployment.RemoveAsync(_installation, cancellation);
        Assert.False(File.Exists(runtime));
        Assert.False(File.Exists(config));
        Assert.False(_deployment.IsInstalled(_installation));
    }

    [Fact]
    public async Task OnlyAnEnabledLookupCanBindThePackagedSessionToAProtectedCredential()
    {
        var token = TestContext.Current.CancellationToken;
        var session = Guid.NewGuid();
        await _deployment.ApplyAsync(_installation, new byte[] { 1 }, [], false, true, "fixture", token, session);
        var live = await ReadConfigurationAsync(token);
        Assert.Equal(session, live.LookupSession);
        Assert.Equal("fixture", RuntimeSecret.Unprotect(live.ApiKeyProtected!));
        Assert.False(live.PublishLobbyMods);

        await _deployment.ApplyAsync(_installation, new byte[] { 1 }, [], false, false, "fixture", token, session);
        var offline = await ReadConfigurationAsync(token);
        Assert.Null(offline.LookupSession);
        Assert.Null(offline.ApiKeyProtected);
    }

    [Fact]
    public void RuntimeProtectionPreservesTheExactUtf8Length()
    {
        const string sample = "Dvärg\0⛏";
        Assert.Equal(sample, RuntimeSecret.Unprotect(RuntimeSecret.Protect(sample)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("invalid data")]
    [InlineData("AA==")]
    public void InvalidProtectedValuesDisableLiveLookup(string value) =>
        Assert.Null(RuntimeSecret.Unprotect(value));

    [Fact]
    public async Task DoesNotReplaceARuntimeOwnedByAnotherTool()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var runtime = Path.Combine(_installation.GameBinariesDirectory, DrgRuntimeDeployment.RuntimeDllName);
        Directory.CreateDirectory(Path.GetDirectoryName(runtime)!);
        await File.WriteAllBytesAsync(runtime, [4, 5, 6], cancellation);
        var mod = new ProfileMod(Guid.NewGuid(), "Local", "local.pak", ModIoId: 42);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _deployment.ApplyAsync(
            _installation, new byte[] { 9 }, [mod], publishLobbyMods: true, lookupLobbyMods: false, apiKey: null,
            cancellationToken: cancellation));

        Assert.Contains("belongs to another mod manager", error.Message, StringComparison.Ordinal);
        Assert.Equal(new byte[] { 4, 5, 6 }, await File.ReadAllBytesAsync(runtime, cancellation));
    }

    [Theory]
    [InlineData(DrgRuntimeDeployment.ConfigurationName)]
    [InlineData(DrgRuntimeDeployment.RuntimeDllName)]
    public async Task ChangedDeploymentIsNeitherOverwrittenNorRemoved(string changedFile)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var directory = _installation.GameBinariesDirectory;
        var changed = Path.Combine(directory, changedFile);
        await _deployment.ApplyAsync(_installation, new byte[] { 1 }, [], false, false, null, cancellation);
        await File.WriteAllBytesAsync(changed, [7, 8], cancellation);

        Assert.False(_deployment.IsInstalled(_installation));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _deployment.ApplyAsync(
            _installation, new byte[] { 2 }, [], false, false, null, cancellation));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _deployment.RemoveAsync(_installation, cancellation));
        Assert.Equal(new byte[] { 7, 8 }, await File.ReadAllBytesAsync(changed, cancellation));
        Assert.True(File.Exists(Path.Combine(directory, DrgRuntimeDeployment.RuntimeDllName)));
        Assert.True(File.Exists(Path.Combine(directory, DrgRuntimeDeployment.ConfigurationName)));
    }

    [Fact]
    public async Task PublishingIncludesOnlyDistinctEnabledModIoIdsAndRetainsFirstVersion()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var mod = new ProfileMod(Guid.NewGuid(), "Crystals", "mod.pak", ModIoId: 42, Version: "2.1");
        ProfileMod[] mods = [mod, mod with { Version = "old" }, mod with { ModIoId = 43, Enabled = false },
            mod with { ModIoId = null }, mod with { ModIoId = 0 }];

        await _deployment.ApplyAsync(_installation, new byte[] { 1 }, mods, true, true, "  ", cancellation);

        var config = await ReadConfigurationAsync(cancellation);
        Assert.True(config.PublishLobbyMods);
        Assert.True(config.LookupLobbyMods);
        Assert.Null(config.ApiKeyProtected);
        Assert.Equal("[{\"name\":\"42\",\"version\":\"2.1\",\"category\":3}]", config.Payload);
    }

    [Fact]
    public async Task ReapplyingALocalProfileWithLookupDisabledDropsKeyAndPublication()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var local = new ProfileMod(Guid.NewGuid(), "Local", "local.pak");
        await _deployment.ApplyAsync(_installation, new byte[] { 1 }, [], false, true, "fixture", cancellation);
        Assert.False(string.IsNullOrEmpty((await ReadConfigurationAsync(cancellation)).ApiKeyProtected));

        await _deployment.ApplyAsync(_installation, new byte[] { 2 }, [local], true, false, "fixture", cancellation);

        var config = await ReadConfigurationAsync(cancellation);
        Assert.False(config.PublishLobbyMods);
        Assert.False(config.LookupLobbyMods);
        Assert.Empty(config.Payload);
        Assert.Null(config.ApiKeyProtected);
        Assert.True(_deployment.IsInstalled(_installation));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GameStartingBetweenSwapsRestoresBothFilesAndOwnership(bool updating)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var directory = _installation.GameBinariesDirectory;
        var dll = Path.Combine(directory, DrgRuntimeDeployment.RuntimeDllName);
        var config = Path.Combine(directory, DrgRuntimeDeployment.ConfigurationName);
        if (updating)
            await _deployment.ApplyAsync(_installation, new byte[] { 1 }, [], false, false, null, cancellation);
        var previous = updating ? await File.ReadAllBytesAsync(config, cancellation) : [];
        var interrupted = new DrgRuntimeDeployment(Path.Combine(_root.FullName, "Molly"), () =>
        {
            if (File.Exists(config) && !File.ReadAllBytes(config).SequenceEqual(previous))
                throw new InvalidOperationException("Game started");
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => interrupted.ApplyAsync(
            _installation, new byte[] { 2 }, [], false, true, null, cancellation));

        Assert.Equal("Game started", error.Message);
        Assert.Equal(updating, _deployment.IsInstalled(_installation));
        Assert.Equal(updating, File.Exists(config));
        Assert.Equal(updating, File.Exists(dll));
        if (updating)
        {
            Assert.Equal(previous, await File.ReadAllBytesAsync(config, cancellation));
            Assert.Equal(new byte[] { 1 }, await File.ReadAllBytesAsync(dll, cancellation));
        }
        Assert.Empty(Directory.GetFiles(directory, "*.tmp", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(directory, "*.bak", SearchOption.AllDirectories));
        await _deployment.ApplyAsync(_installation, new byte[] { 2 }, [], false, true, null, cancellation);
        Assert.True(_deployment.IsInstalled(_installation));
    }

    [Fact]
    public async Task APartialJournalNeverAuthorizesChangingAnUnrecordedConfiguration()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await _deployment.ApplyAsync(_installation, new byte[] { 1 }, [], false, false, null, cancellation);
        var journal = Assert.Single(Directory.GetFiles(Path.Combine(_root.FullName, "Molly", "deployment"), "*.json"));
        var state = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(journal, cancellation),
            DrgRuntimeJsonContext.Default.DrgRuntimeState)!;
        await File.WriteAllBytesAsync(journal, JsonSerializer.SerializeToUtf8Bytes(
            state with { ConfigurationHash = null }, DrgRuntimeJsonContext.Default.DrgRuntimeState), cancellation);

        Assert.Throws<InvalidOperationException>(() => _deployment.EnsureCanApply(_installation));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _deployment.RemoveAsync(_installation, cancellation));
        Assert.True(File.Exists(Path.Combine(_installation.GameBinariesDirectory, DrgRuntimeDeployment.ConfigurationName)));
    }

    private async Task<DrgRuntimeConfiguration> ReadConfigurationAsync(CancellationToken cancellation)
    {
        var config = Path.Combine(_installation.GameBinariesDirectory, DrgRuntimeDeployment.ConfigurationName);
        return JsonSerializer.Deserialize(await File.ReadAllBytesAsync(config, cancellation),
            DrgRuntimeJsonContext.Default.DrgRuntimeConfiguration)!;
    }

    public void Dispose() => _root.Delete(recursive: true);
}
