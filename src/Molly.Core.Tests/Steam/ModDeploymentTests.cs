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
        var first = await StageAsync("first.pak", "first profile", cancellation);
        var second = await StageAsync("second.pak", "second profile", cancellation);
        var settingsBytes = await File.ReadAllBytesAsync(_settingsPath, cancellation);

        await _deployment.ApplyAsync(_installation, first, cancellation);
        Assert.True(_deployment.IsApplied(_installation));
        Assert.Equal("first profile", await File.ReadAllTextAsync(DeployedPak, cancellation));
        await _deployment.ApplyAsync(_installation, second, cancellation);
        Assert.Equal("second profile", await File.ReadAllTextAsync(DeployedPak, cancellation));
        Assert.Contains("LocalGameServerName=[MODDED] Solo rig", await File.ReadAllTextAsync(_settingsPath, cancellation), StringComparison.Ordinal);

        await _deployment.DisableAsync(_installation, cancellation);

        Assert.False(_deployment.IsApplied(_installation));
        Assert.False(File.Exists(DeployedPak));
        Assert.Equal(settingsBytes, await File.ReadAllBytesAsync(_settingsPath, cancellation));
        await AssertProtectedFilesAsync(cancellation);
    }

    [Fact]
    public async Task ApplyingProfilesUpdatesTheLobbyNameBeforeEitherLauncherRuns()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var tagged = await StageAsync("tagged.pak", "tagged profile", cancellation);
        var verified = await StageAsync("verified.pak", "verified profile", cancellation);
        var edited = OriginalSettings.Replace("Solo rig", "New name", StringComparison.Ordinal);
        await _deployment.ApplyAsync(_installation, tagged, cancellation);
        await File.WriteAllTextAsync(_settingsPath, edited.Replace("New name", "[MODDED] New name", StringComparison.Ordinal),
            Encoding.Unicode, cancellation);

        await _deployment.ApplyAsync(_installation, verified, verifiedOnly: true, cancellation);

        Assert.True(_deployment.IsApplied(_installation));
        Assert.Equal(edited, await File.ReadAllTextAsync(_settingsPath, cancellation));
        Assert.Equal("verified profile", await File.ReadAllTextAsync(DeployedPak, cancellation));
        await _deployment.ApplyAsync(_installation, tagged, cancellation);
        Assert.Contains("LocalGameServerName=[MODDED] New name", await File.ReadAllTextAsync(_settingsPath, cancellation), StringComparison.Ordinal);
        await AssertProtectedFilesAsync(cancellation);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartupAndReapplyKeepRenamesAndRepairOnlyMissingPrefixes(bool alreadyTagged)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var tagged = await StageAsync("tagged.pak", "tagged profile", cancellation);
        await _deployment.ApplyAsync(_installation, tagged, cancellation);
        var renamed = OriginalSettings.Replace("Solo rig", "New name", StringComparison.Ordinal);
        var expected = renamed.Replace("New name", "[MODDED] New name", StringComparison.Ordinal);
        await File.WriteAllTextAsync(_settingsPath, alreadyTagged ? expected : renamed, Encoding.Unicode, cancellation);

        var reopened = new ModDeployment(_dataDirectory, static () => { });
        Assert.Equal((true, false), reopened.CheckOnStartup(_installation, gameRunning: false));
        Assert.Equal(expected, await File.ReadAllTextAsync(_settingsPath, cancellation));
        await reopened.ApplyAsync(_installation, tagged, cancellation);
        Assert.Equal(expected, await File.ReadAllTextAsync(_settingsPath, cancellation));
        await reopened.DisableAsync(_installation, cancellation);
        Assert.Equal(renamed, await File.ReadAllTextAsync(_settingsPath, cancellation));
    }

    [Fact]
    public async Task StartupWhilePlayingOnlyReadsTheAppliedState()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var tagged = await StageAsync("tagged.pak", "tagged profile", cancellation);
        await _deployment.ApplyAsync(_installation, tagged, cancellation);
        await File.WriteAllTextAsync(_settingsPath, OriginalSettings, Encoding.Unicode, cancellation);
        var reopened = new ModDeployment(_dataDirectory, () => Assert.Fail("Attempted to change settings while playing."));

        Assert.Equal((true, false), reopened.CheckOnStartup(_installation, gameRunning: true));
        Assert.Equal(OriginalSettings, await File.ReadAllTextAsync(_settingsPath, cancellation));
    }

    [Fact]
    public async Task GameStartingDuringStartupDefersNameRepairWithoutHidingAppliedMods()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var tagged = await StageAsync("tagged.pak", "tagged profile", cancellation);
        await _deployment.ApplyAsync(_installation, tagged, cancellation);
        await File.WriteAllTextAsync(_settingsPath, OriginalSettings, Encoding.Unicode, cancellation);
        var reopened = new ModDeployment(_dataDirectory, () => throw new InvalidOperationException("Game started."));

        Assert.Equal((true, true), reopened.CheckOnStartup(_installation, gameRunning: false));
        Assert.Equal(OriginalSettings, await File.ReadAllTextAsync(_settingsPath, cancellation));
        Assert.True(reopened.IsApplied(_installation));
    }

    [Fact]
    public async Task StartupRemovesMollyPrefixWhenTheAppliedPakWasRemoved()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var tagged = await StageAsync("tagged.pak", "tagged profile", cancellation);
        await _deployment.ApplyAsync(_installation, tagged, cancellation);
        File.Delete(DeployedPak);

        Assert.Equal((false, false), _deployment.CheckOnStartup(_installation, gameRunning: false));
        Assert.Equal(OriginalSettings, await File.ReadAllTextAsync(_settingsPath, cancellation));
        Assert.False(File.Exists(JournalPath + ".lobby.json"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartupUsesTheTagPolicyOfTheArchiveThatActuallyReachedTheGame(bool swapped)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var tagged = await StageAsync("tagged.pak", "tagged profile", cancellation);
        var verified = await StageAsync("verified.pak", "verified profile", cancellation);
        await _deployment.ApplyAsync(_installation, tagged, cancellation);
        var transaction = Guid.NewGuid().ToString("N");
        var journal = new DeploymentState(await HashAsync(tagged, cancellation), await HashAsync(verified, cancellation),
            transaction, PendingVerifiedOnly: true);
        await WriteJournalAsync(journal, cancellation);
        if (swapped)
        {
            File.Move(DeployedPak, Path.Combine(_pakDirectory, $".molly-{transaction}.previous.tmp"));
            File.Copy(verified, DeployedPak);
        }

        Assert.Equal((true, false), _deployment.CheckOnStartup(_installation, gameRunning: false));
        var settings = await File.ReadAllTextAsync(_settingsPath, cancellation);
        Assert.Equal(!swapped, settings.Contains("[MODDED]", StringComparison.Ordinal));
        await AssertProtectedFilesAsync(cancellation);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefusesToApplyOverOrDisableAnUnownedPak(bool replacesOwnedFile)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var first = await StageAsync("first.pak", "first profile", cancellation);
        if (replacesOwnedFile) await _deployment.ApplyAsync(_installation, first, cancellation);
        await File.WriteAllTextAsync(DeployedPak, "another manager's bytes", cancellation);
        var settingsBytes = await File.ReadAllBytesAsync(_settingsPath, cancellation);

        Assert.Equal((false, false), _deployment.CheckOnStartup(_installation, gameRunning: false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _deployment.ApplyAsync(_installation, first, cancellation));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _deployment.DisableAsync(_installation, cancellation));

        Assert.False(_deployment.IsApplied(_installation));
        Assert.Equal("another manager's bytes", await File.ReadAllTextAsync(DeployedPak, cancellation));
        Assert.Equal(settingsBytes, await File.ReadAllBytesAsync(_settingsPath, cancellation));
        await AssertProtectedFilesAsync(cancellation);
    }

    [Fact]
    public async Task GameStartingBeforeSwapLeavesOldPakIntactAndAllowsRetry()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var first = await StageAsync("first.pak", "first profile", cancellation);
        var second = await StageAsync("second.pak", "second profile", cancellation);
        await _deployment.ApplyAsync(_installation, first, cancellation);
        int checks = 0;
        var interrupted = new ModDeployment(_dataDirectory, () =>
        {
            if (++checks == 2) throw new InvalidOperationException("Fixture game started before the swap.");
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => interrupted.ApplyAsync(_installation, second, cancellation));

        Assert.Equal("Fixture game started before the swap.", error.Message);
        Assert.Equal("first profile", await File.ReadAllTextAsync(DeployedPak, cancellation));
        Assert.True(_deployment.IsApplied(_installation));
        var secondHash = await HashAsync(second, cancellation);
        Assert.Equal(secondHash, (await ReadJournalAsync(cancellation)).PendingHash);

        await _deployment.ApplyAsync(_installation, second, cancellation);

        Assert.Equal("second profile", await File.ReadAllTextAsync(DeployedPak, cancellation));
        Assert.Equal(new DeploymentState(secondHash, GamePakPath: _installation.GamePakPath), await ReadJournalAsync(cancellation));
        Assert.Empty(Directory.GetFiles(_pakDirectory, ".molly-*.tmp"));
        await AssertProtectedFilesAsync(cancellation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisableRecoversAPendingSwapWithoutRemovingAnUnownedFile(bool capturedForeignPak)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var first = await StageAsync("first.pak", "first profile", cancellation);
        var second = await StageAsync("second.pak", "second profile", cancellation);
        await _deployment.ApplyAsync(_installation, first, cancellation);
        var transaction = Guid.NewGuid().ToString("N");
        await WriteJournalAsync(new DeploymentState(await HashAsync(first, cancellation), await HashAsync(second, cancellation),
            transaction), cancellation);
        var backup = Path.Combine(_pakDirectory, $".molly-{transaction}.previous.tmp");
        var settingsBytes = await File.ReadAllBytesAsync(_settingsPath, cancellation);

        if (capturedForeignPak) await File.WriteAllTextAsync(DeployedPak, "foreign update arrived during swap", cancellation);
        File.Move(DeployedPak, backup);
        File.Copy(second, DeployedPak);

        Assert.Equal(!capturedForeignPak, _deployment.IsApplied(_installation));
        if (capturedForeignPak)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => _deployment.DisableAsync(_installation, cancellation));
            Assert.Equal("foreign update arrived during swap", await File.ReadAllTextAsync(DeployedPak, cancellation));
            Assert.Equal(settingsBytes, await File.ReadAllBytesAsync(_settingsPath, cancellation));
        }
        else
        {
            await _deployment.DisableAsync(_installation, cancellation);
            Assert.False(File.Exists(DeployedPak));
            Assert.Equal(OriginalSettings, await File.ReadAllTextAsync(_settingsPath, cancellation));
        }

        Assert.False(_deployment.IsApplied(_installation));
        Assert.Equal(new DeploymentState(), await ReadJournalAsync(cancellation));
        Assert.False(File.Exists(backup));
        await AssertProtectedFilesAsync(cancellation);
    }

    private async Task<string> StageAsync(string name, string content, CancellationToken cancellationToken)
    {
        var path = Path.Combine(_root.FullName, name);
        await File.WriteAllTextAsync(path, content, cancellationToken);
        return path;
    }

    private static async Task<string> HashAsync(string path, CancellationToken cancellationToken) =>
        Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path, cancellationToken)));

    private async Task<DeploymentState> ReadJournalAsync(CancellationToken cancellationToken) =>
        JsonSerializer.Deserialize(await File.ReadAllBytesAsync(JournalPath, cancellationToken),
            DeploymentJsonContext.Default.DeploymentState)!;

    private Task WriteJournalAsync(DeploymentState state, CancellationToken cancellationToken) =>
        File.WriteAllBytesAsync(JournalPath, JsonSerializer.SerializeToUtf8Bytes(state, DeploymentJsonContext.Default.DeploymentState),
            cancellationToken);

    private async Task AssertProtectedFilesAsync(CancellationToken cancellationToken)
    {
        Assert.Equal(new byte[] { 1, 21, 33, 54 }, await File.ReadAllBytesAsync(_installation.GamePakPath, cancellationToken));
        Assert.Equal(new byte[] { 8, 37, 45, 70 }, await File.ReadAllBytesAsync(_savePath, cancellationToken));
        Assert.Equal(new byte[] { 19, 47, 21 }, await File.ReadAllBytesAsync(_unrelatedPak, cancellationToken));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
