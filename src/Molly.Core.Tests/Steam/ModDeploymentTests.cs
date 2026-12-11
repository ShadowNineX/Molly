using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Molly.Core.Integration;
using Molly.Core.Steam;

namespace Molly.Core.Tests.Steam;

public sealed class ModDeploymentTests : IDisposable
{
    private const string OriginalSettings = "[/Script/FSD.FSDGameUserSettings]\r\n" +
        "LocalGameServerName=Solo rig\r\nLocalGameServerNameFiltered=Solo rig\r\nVolume=0.8\r\n";

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("molly-deployment-tests-");
    private readonly SteamInstallation _installation;
    private readonly ModDeployment _deployment;
    private readonly string _pakDirectory;
    private readonly string _dataDirectory;
    private readonly string _settingsPath;
    private readonly string _savePath;
    private readonly string _unrelatedPak;

    public ModDeploymentTests()
    {
        var game = Path.Combine(_root.FullName, "FSD");
        _pakDirectory = Directory.CreateDirectory(Path.Combine(game, "Content", "Paks")).FullName;
        var saved = Directory.CreateDirectory(Path.Combine(game, "Saved")).FullName;
        var config = Directory.CreateDirectory(Path.Combine(saved, "Config", "WindowsNoEditor")).FullName;
        var saves = Directory.CreateDirectory(Path.Combine(saved, "SaveGames")).FullName;
        var stock = Path.Combine(_pakDirectory, SteamInstallation.GamePakName);
        _settingsPath = Path.Combine(config, "GameUserSettings.ini");
        _savePath = Path.Combine(saves, "Player.sav");
        _unrelatedPak = Path.Combine(_pakDirectory, "another-mod.pak");
        _dataDirectory = Path.Combine(_root.FullName, "Molly");
        _installation = new SteamInstallation(stock, null, null);
        _deployment = new ModDeployment(_dataDirectory, static () => { });
        File.WriteAllBytes(stock, [1, 21, 33, 54]);
        File.WriteAllBytes(_savePath, [8, 37, 45, 70]);
        File.WriteAllBytes(_unrelatedPak, [19, 47, 21]);
        File.WriteAllText(_settingsPath, OriginalSettings, Encoding.Unicode);
    }

    private string DeployedPak => Path.Combine(_pakDirectory, DrgPackageBuilder.OutputFileName);
    private string JournalPath => Directory.EnumerateFiles(Path.Combine(_dataDirectory, "deployment"), "*.json")
        .Single(path => !path.EndsWith(".lobby.json", StringComparison.Ordinal));

    [Fact]
    public async Task ReplacingAndDisablingOwnedArchivePreservesStockAndPlayerSaves()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var first = Stage("first.pak", "first profile");
        var second = Stage("second.pak", "second profile");
        var settingsBytes = File.ReadAllBytes(_settingsPath);

        await _deployment.ApplyAsync(_installation, first, cancellation);
        Assert.True(_deployment.IsApplied(_installation));
        Assert.Equal("first profile", File.ReadAllText(DeployedPak));
        await _deployment.ApplyAsync(_installation, second, cancellation);
        Assert.Equal("second profile", File.ReadAllText(DeployedPak));
        Assert.Contains("LocalGameServerName=[MODDED] Solo rig", File.ReadAllText(_settingsPath), StringComparison.Ordinal);

        await _deployment.DisableAsync(_installation, cancellation);

        Assert.False(_deployment.IsApplied(_installation));
        Assert.False(File.Exists(DeployedPak));
        Assert.Equal(settingsBytes, File.ReadAllBytes(_settingsPath));
        AssertProtectedFiles();
    }

    [Fact]
    public async Task SwitchingToVerifiedOnlyKeepsTheEditedNameAndLaunchesWithMods()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var tagged = Stage("tagged.pak", "tagged profile");
        var verified = Stage("verified.pak", "verified profile");
        var edited = OriginalSettings.Replace("Solo rig", "New name", StringComparison.Ordinal);
        await _deployment.ApplyAsync(_installation, tagged, cancellation);
        File.WriteAllText(_settingsPath, edited.Replace("New name", "[MODDED] New name", StringComparison.Ordinal), Encoding.Unicode);

        await _deployment.ApplyAsync(_installation, verified, verifiedOnly: true, cancellation);

        var reopened = new ModDeployment(_dataDirectory, static () => { });
        Assert.True(reopened.PrepareLaunch(_installation));
        Assert.Equal(edited, File.ReadAllText(_settingsPath));
        Assert.Equal("verified profile", File.ReadAllText(DeployedPak));
        await reopened.ApplyAsync(_installation, tagged, cancellation);
        Assert.True(reopened.PrepareLaunch(_installation));
        Assert.Contains("LocalGameServerName=[MODDED] New name", File.ReadAllText(_settingsPath), StringComparison.Ordinal);
        AssertProtectedFiles();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaunchUsesTheTagPolicyOfTheArchiveThatActuallyReachedTheGame(bool swapped)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var tagged = Stage("tagged.pak", "tagged profile");
        var verified = Stage("verified.pak", "verified profile");
        await _deployment.ApplyAsync(_installation, tagged, cancellation);
        var transaction = Guid.NewGuid().ToString("N");
        WriteJournal(new DeploymentState(Hash(tagged), Hash(verified), transaction, PendingVerifiedOnly: true));
        if (swapped)
        {
            File.Move(DeployedPak, Path.Combine(_pakDirectory, $".molly-{transaction}.previous.tmp"));
            File.Copy(verified, DeployedPak);
        }

        Assert.True(_deployment.PrepareLaunch(_installation));
        Assert.Equal(!swapped, File.ReadAllText(_settingsPath).Contains("[MODDED]", StringComparison.Ordinal));
        AssertProtectedFiles();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefusesToApplyOverOrDisableAnUnownedPak(bool replacesOwnedFile)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var first = Stage("first.pak", "first profile");
        if (replacesOwnedFile) await _deployment.ApplyAsync(_installation, first, cancellation);
        File.WriteAllText(DeployedPak, "another manager's bytes");
        var settingsBytes = File.ReadAllBytes(_settingsPath);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _deployment.ApplyAsync(_installation, first, cancellation));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _deployment.DisableAsync(_installation, cancellation));

        Assert.False(_deployment.IsApplied(_installation));
        Assert.Equal("another manager's bytes", File.ReadAllText(DeployedPak));
        Assert.Equal(settingsBytes, File.ReadAllBytes(_settingsPath));
        AssertProtectedFiles();
    }

    [Fact]
    public async Task GameStartingBeforeSwapLeavesOldPakIntactAndAllowsRetry()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var first = Stage("first.pak", "first profile");
        var second = Stage("second.pak", "second profile");
        await _deployment.ApplyAsync(_installation, first, cancellation);
        int checks = 0;
        var interrupted = new ModDeployment(_dataDirectory, () =>
        {
            if (++checks == 2) throw new InvalidOperationException("Fixture game started before the swap.");
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => interrupted.ApplyAsync(_installation, second, cancellation));

        Assert.Equal("Fixture game started before the swap.", error.Message);
        Assert.Equal("first profile", File.ReadAllText(DeployedPak));
        Assert.True(_deployment.IsApplied(_installation));
        Assert.Equal(Hash(second), ReadJournal().PendingHash);

        await _deployment.ApplyAsync(_installation, second, cancellation);

        Assert.Equal("second profile", File.ReadAllText(DeployedPak));
        Assert.Equal(new DeploymentState(Hash(second)), ReadJournal());
        Assert.Empty(Directory.GetFiles(_pakDirectory, ".molly-*.tmp"));
        AssertProtectedFiles();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisableRecoversAPendingSwapWithoutRemovingAnUnownedFile(bool capturedForeignPak)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var first = Stage("first.pak", "first profile");
        var second = Stage("second.pak", "second profile");
        await _deployment.ApplyAsync(_installation, first, cancellation);
        var transaction = Guid.NewGuid().ToString("N");
        WriteJournal(new DeploymentState(Hash(first), Hash(second), transaction));
        var backup = Path.Combine(_pakDirectory, $".molly-{transaction}.previous.tmp");
        var settingsBytes = File.ReadAllBytes(_settingsPath);

        if (capturedForeignPak) File.WriteAllText(DeployedPak, "foreign update arrived during swap");
        File.Move(DeployedPak, backup);
        File.Copy(second, DeployedPak);

        Assert.Equal(!capturedForeignPak, _deployment.IsApplied(_installation));
        if (capturedForeignPak)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => _deployment.DisableAsync(_installation, cancellation));
            Assert.Equal("foreign update arrived during swap", File.ReadAllText(DeployedPak));
            Assert.Equal(settingsBytes, File.ReadAllBytes(_settingsPath));
        }
        else
        {
            await _deployment.DisableAsync(_installation, cancellation);
            Assert.False(File.Exists(DeployedPak));
            Assert.Equal(OriginalSettings, File.ReadAllText(_settingsPath));
        }

        Assert.False(_deployment.IsApplied(_installation));
        Assert.Equal(new DeploymentState(), ReadJournal());
        Assert.False(File.Exists(backup));
        AssertProtectedFiles();
    }

    private string Stage(string name, string content)
    {
        var path = Path.Combine(_root.FullName, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private DeploymentState ReadJournal() =>
        JsonSerializer.Deserialize(File.ReadAllBytes(JournalPath), DeploymentJsonContext.Default.DeploymentState)!;

    private void WriteJournal(DeploymentState state) =>
        File.WriteAllBytes(JournalPath, JsonSerializer.SerializeToUtf8Bytes(state, DeploymentJsonContext.Default.DeploymentState));

    private void AssertProtectedFiles()
    {
        Assert.Equal(new byte[] { 1, 21, 33, 54 }, File.ReadAllBytes(_installation.GamePakPath));
        Assert.Equal(new byte[] { 8, 37, 45, 70 }, File.ReadAllBytes(_savePath));
        Assert.Equal(new byte[] { 19, 47, 21 }, File.ReadAllBytes(_unrelatedPak));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
