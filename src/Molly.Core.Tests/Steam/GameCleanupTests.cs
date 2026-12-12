using System.Security.Cryptography;
using System.Text.Json;
using Molly.Core.Profiles;
using Molly.Core.Steam;

namespace Molly.Core.Tests.Steam;

public sealed class GameCleanupTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("molly-cleanup-");
    private readonly HttpClient _offline = new(new OfflineHandler());
    private readonly ModDeployment _deployment;
    private readonly DrgRuntimeDeployment _runtime;
    private readonly Ue4ssDeployment _ue4ss;
    private readonly GameCleanup _cleanup;
    private readonly byte[] _original = DrgModdingFixture.Build();
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static ModProfileCollection Profiles => ModProfileCollection.CreateDefault();

    public GameCleanupTests()
    {
        _deployment = new(_root.FullName, static () => { });
        _runtime = new(_root.FullName, static () => { });
        _ue4ss = new(_root.FullName, new Ue4ssPackage(_root.FullName, _offline, Ue4ssPackage.Current), static () => { });
        _cleanup = new(_root.FullName, _deployment, _runtime, _ue4ss);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisableAndUninstallRestoreGameAndPreserveUserFiles(bool uninstall)
    {
        var game = await DeployAsync("game");
        var settings = Path.Combine(_root.FullName, "game/FSD/Saved/Config/WindowsNoEditor/GameUserSettings.ini");
        Assert.Contains("[MODDED] Original", File.ReadAllText(settings), StringComparison.Ordinal);
        Assert.True(_deployment.IsGamePatched(game));
        var foreign = Path.Combine(game.GameBinariesDirectory, "ue4ss/Mods/Other/Scripts/main.lua");
        Directory.CreateDirectory(Path.GetDirectoryName(foreign)!);
        var save = Path.Combine(_root.FullName, "game/FSD/Saved/SaveGames/Player.sav");
        Directory.CreateDirectory(Path.GetDirectoryName(save)!);
        string[] untouched = [foreign, save, Path.Combine(game.PackageDirectory, "another.pak"),
            Path.Combine(game.GameBinariesDirectory, "ue4ss/UE4SS.log")];
        foreach (var file in untouched) File.WriteAllText(file, "keep");

        if (uninstall)
            await _cleanup.UninstallAsync(Profiles, null, Token);
        else
            await _cleanup.RemoveAsync(game, Token);

        AssertRestored(game);
        Assert.Equal("[/Script/FSD.FSDGameUserSettings]\nLocalGameServerName=Original\n", File.ReadAllText(settings));
        Assert.All(untouched, file => Assert.Equal("keep", File.ReadAllText(file)));
        Assert.Equal("stock", File.ReadAllText(game.GamePakPath));
        await _cleanup.UninstallAsync(Profiles, game, Token);
        AssertRestored(game);
    }

    [Fact]
    public async Task TracksOlderDeploymentsAndFindsLegacyRecordsByAppliedSelectedOrDiscoveredPath()
    {
        var applied = await DeployAsync("applied");
        var selected = await DeployAsync("selected");
        var discovered = await DeployAsync("discovered");
        var previous = await DeployAsync("previous");
        foreach (var game in new[] { applied, selected, discovered }) SetRecordedPath(game, null);
        var profiles = Profiles with
        {
            AppliedProfile = new AppliedModProfile(applied.GamePakPath, "old"),
            GamePakPath = selected.GamePakPath
        };
        await _cleanup.UninstallAsync(profiles, discovered, Token);
        foreach (var game in new[] { applied, selected, discovered, previous }) AssertRestored(game);
    }

    [Fact]
    public async Task RemovesOwnedFilesAfterSteamRemovedItsPakAndTheDeployedPakIsMissing()
    {
        var game = await DeployAsync("partial");
        File.Delete(game.GamePakPath);
        File.Delete(DeployedPak(game));
        Directory.Delete(game.PackageDirectory);
        await _cleanup.UninstallAsync(Profiles, null, Token);
        AssertRestored(game);
        Assert.False(File.Exists(game.GamePakPath));
    }

    [Fact]
    public async Task SteamVerificationRemovesOnlyTheBackupIdenticalToTheStockGame()
    {
        var game = await DeployAsync("verified");
        var backup = Assert.Single(Directory.GetFiles(game.GameBinariesDirectory, "*.original"));
        File.Copy(backup, game.GameExecutablePath, overwrite: true);
        var other = game.GameExecutablePath + ".molly-" + new string('A', 64) + ".original";
        File.WriteAllText(other, "unrelated");
        await _cleanup.UninstallAsync(Profiles, null, Token);
        Assert.False(File.Exists(backup));
        Assert.Equal("unrelated", File.ReadAllText(other));
        Assert.Equal(_original, File.ReadAllBytes(game.GameExecutablePath));
    }

    [Theory]
    [InlineData("pak")]
    [InlineData("runtime")]
    [InlineData("loader")]
    public async Task MissingOwnershipRecordPreventsPartialUninstall(string missing)
    {
        var game = await DeployAsync("missing");
        var collection = Profiles with { AppliedProfile = new AppliedModProfile(game.GamePakPath, "active") };
        File.Delete(missing switch
        {
            "pak" => _deployment.JournalPath(game),
            "runtime" => _runtime.JournalPath(game),
            _ => _ue4ss.JournalPath(game)
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => _cleanup.UninstallAsync(collection, null, Token));
        Assert.True(File.Exists(DeployedPak(game)));
        Assert.True(_deployment.IsGamePatched(game));
        Assert.True(File.Exists(Path.Combine(game.GameBinariesDirectory, DrgRuntimeDeployment.RuntimeDllName)));
        Assert.True(File.Exists(Path.Combine(game.GameBinariesDirectory, "dwmapi.dll")));
    }

    [Fact]
    public async Task RemovesAnOwnedLegacyProxyEvenWithoutThePakOrCurrentRuntime()
    {
        var game = CreateGame("legacy");
        var dll = Path.Combine(game.GameBinariesDirectory, "x3daudio1_7.dll");
        var config = Path.Combine(game.GameBinariesDirectory, "Molly.Proxy.json");
        File.WriteAllText(dll, "old");
        File.WriteAllText(config, "{}");
        var journal = _runtime.JournalPath(game, legacy: true);
        Directory.CreateDirectory(Path.GetDirectoryName(journal)!);
        var state = new DrgRuntimeState(Convert.ToHexString(SHA256.HashData("old"u8)),
            Convert.ToHexString(SHA256.HashData("{}"u8)));
        File.WriteAllBytes(journal, JsonSerializer.SerializeToUtf8Bytes(state, DrgRuntimeJsonContext.Default.DrgRuntimeState));
        await _cleanup.UninstallAsync(Profiles, game, Token);
        Assert.False(File.Exists(dll));
        Assert.False(File.Exists(config));
        Assert.False(File.Exists(journal));
        AssertRestored(game);
    }

    [Fact]
    public async Task UnmanagedGameFilesAreIgnoredWhenNoDeploymentRemains()
    {
        var game = CreateGame("other");
        var loader = Path.Combine(game.GameBinariesDirectory, "dwmapi.dll");
        File.WriteAllText(DeployedPak(game), "other");
        File.WriteAllText(loader, "foreign");
        await _cleanup.UninstallAsync(Profiles, game, Token);
        var managed = await DeployAsync("molly");
        await _cleanup.UninstallAsync(Profiles, game, Token);
        AssertRestored(managed);
        Assert.Equal("other", File.ReadAllText(DeployedPak(game)));
        Assert.Equal("foreign", File.ReadAllText(loader));
    }

    [Theory]
    [InlineData("backup")]
    [InlineData("pak")]
    [InlineData("runtime")]
    [InlineData("loader")]
    public async Task ConflictLeavesTheLauncherAbleToRetryAfterRepair(string component)
    {
        var game = await DeployAsync("conflict");
        var file = component switch
        {
            "backup" => Assert.Single(Directory.GetFiles(game.GameBinariesDirectory, "*.original")),
            "pak" => DeployedPak(game),
            "runtime" => Path.Combine(game.GameBinariesDirectory, DrgRuntimeDeployment.ConfigurationName),
            _ => Path.Combine(game.GameBinariesDirectory, "dwmapi.dll")
        };
        var bytes = File.ReadAllBytes(file);
        File.WriteAllText(file, "changed");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _cleanup.UninstallAsync(Profiles, game, Token));
        Assert.Equal("changed", File.ReadAllText(file));
        Assert.Equal(DrgModdingFixture.Disabled(_original), File.ReadAllBytes(game.GameExecutablePath));
        Assert.True(File.Exists(DeployedPak(game)));
        Assert.True(File.Exists(Path.Combine(game.GameBinariesDirectory, DrgRuntimeDeployment.RuntimeDllName)));
        Assert.True(File.Exists(Path.Combine(game.GameBinariesDirectory, "dwmapi.dll")));
        File.WriteAllBytes(file, bytes);
        await _cleanup.UninstallAsync(Profiles, game, Token);
        AssertRestored(game);
    }

    [Fact]
    public async Task RunningGameAndUnresolvedJournalPreventRemoval()
    {
        var game = await DeployAsync("active");
        var blocked = new ModDeployment(_root.FullName, () => throw new InvalidOperationException("running"));
        var cleanup = new GameCleanup(_root.FullName, blocked, _runtime, _ue4ss);
        await Assert.ThrowsAsync<InvalidOperationException>(() => cleanup.UninstallAsync(Profiles, game, Token));
        SetRecordedPath(game, CreateGame("unrelated").GamePakPath);
        await Assert.ThrowsAsync<InvalidDataException>(() => _cleanup.UninstallAsync(Profiles, game, Token));
        SetRecordedPath(game, null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _cleanup.UninstallAsync(Profiles, null, Token));
        Assert.True(_deployment.IsApplied(game));
        Assert.True(_deployment.IsGamePatched(game));
        Assert.True(_runtime.IsInstalled(game));
        await _cleanup.UninstallAsync(Profiles, game, Token);
        AssertRestored(game);
    }

    private SteamInstallation CreateGame(string name)
    {
        var fsd = _root.CreateSubdirectory($"{name}/FSD");
        var paks = fsd.CreateSubdirectory("Content/Paks");
        var game = new SteamInstallation(Path.Combine(paks.FullName, SteamInstallation.GamePakName), null, null);
        Directory.CreateDirectory(game.GameBinariesDirectory);
        File.WriteAllBytes(game.GameExecutablePath, _original);
        File.WriteAllText(game.GamePakPath, "stock");
        var config = fsd.CreateSubdirectory("Saved/Config/WindowsNoEditor");
        File.WriteAllText(Path.Combine(config.FullName, "GameUserSettings.ini"),
            "[/Script/FSD.FSDGameUserSettings]\nLocalGameServerName=Original\n");
        return game;
    }

    private async Task<SteamInstallation> DeployAsync(string name)
    {
        var game = CreateGame(name);
        var staged = Path.Combine(_root.FullName, "staged.pak");
        File.WriteAllText(staged, "mods");
        await _runtime.ApplyAsync(game, new byte[] { 1, 2 }, [], true, false, null, Token,
            deployProfile: () => _deployment.ApplyAsync(game, staged, false, true, Token));

        var files = new Dictionary<string, string>();
        foreach (var file in Ue4ssPackage.AllFiles)
        {
            var path = Path.Combine(game.GameBinariesDirectory, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, file);
            files.Add(file, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
        }
        File.WriteAllBytes(_ue4ss.JournalPath(game),
            JsonSerializer.SerializeToUtf8Bytes(new Ue4ssState(files), Ue4ssJsonContext.Default.Ue4ssState));
        return game;
    }

    private void SetRecordedPath(SteamInstallation game, string? path)
    {
        var journal = _deployment.JournalPath(game);
        var state = ModDeployment.ReadState(journal) with { GamePakPath = path };
        File.WriteAllBytes(journal, JsonSerializer.SerializeToUtf8Bytes(state, DeploymentJsonContext.Default.DeploymentState));
    }

    private static string DeployedPak(SteamInstallation game) => Path.Combine(game.PackageDirectory, "mods_P.pak");

    private void AssertRestored(SteamInstallation game)
    {
        Assert.Equal(_original, File.ReadAllBytes(game.GameExecutablePath));
        Assert.Empty(Directory.GetFiles(game.GameBinariesDirectory, "*.original"));
        Assert.False(File.Exists(DeployedPak(game)));
        Assert.False(File.Exists(_deployment.JournalPath(game) + ".lobby.json"));
        Assert.False(File.Exists(_runtime.JournalPath(game)));
        Assert.False(File.Exists(_ue4ss.JournalPath(game)));
        foreach (var file in Ue4ssPackage.AllFiles.Append(DrgRuntimeDeployment.RuntimeDllName).Append(DrgRuntimeDeployment.ConfigurationName))
            Assert.False(File.Exists(Path.Combine(game.GameBinariesDirectory, file)));
    }

    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Cleanup must not download packages.");
    }

    public void Dispose()
    {
        _offline.Dispose();
        _root.Delete(recursive: true);
    }
}
