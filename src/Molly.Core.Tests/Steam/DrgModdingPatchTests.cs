using System.Security.Cryptography;
using Molly.Core.Profiles;
using Molly.Core.Steam;

namespace Molly.Core.Tests.Steam;

public sealed class DrgModdingPatchTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("molly-drg-patch-");
    private readonly SteamInstallation _installation;
    private readonly string _staged;
    private readonly byte[] _stock = DrgModdingFixture.Build();
    private readonly byte[] _patched;
    private readonly ModDeployment _deployment;
    private CancellationToken Token => TestContext.Current.CancellationToken;
    private string Game => _installation.GameExecutablePath;
    private string Backup => BackupFor(_stock);
    private string BackupFor(byte[] image) => $"{Game}.molly-{Hash(image)}.original";
    private string Pak => Path.Combine(_installation.PackageDirectory, "mods_P.pak");

    public DrgModdingPatchTests()
    {
        string fsd = Path.Combine(_root.FullName, "FSD");
        string paks = Directory.CreateDirectory(Path.Combine(fsd, "Content", "Paks")).FullName;
        Directory.CreateDirectory(Path.Combine(fsd, "Binaries", "Win64"));
        _installation = new SteamInstallation(Path.Combine(paks, SteamInstallation.GamePakName), null, null);
        _staged = Path.Combine(_root.FullName, "staged.pak");
        File.WriteAllText(_installation.GamePakPath, "stock PAK");
        File.WriteAllText(_staged, "first");
        File.WriteAllBytes(Game, _stock);
        _patched = DrgModdingFixture.Disabled(_stock);
        _deployment = NewDeployment();
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private ModDeployment NewDeployment(Action? check = null) =>
        new(_root.FullName, check ?? (() => { }));

    private Task ApplyAsync(bool disable = true) =>
        _deployment.ApplyAsync(_installation, _staged, verifiedOnly: false, disable, Token);

    private ModProfileCollection Applied => ModProfileCollection.CreateDefault() with
    {
        AppliedProfile = new AppliedModProfile(_installation.GamePakPath, "Mods")
    };

    [Fact]
    public async Task LaunchRepairsMovedCheckOnceAndLeavesTheAppliedPakAlone()
    {
        await ApplyAsync();
        long offset = DrgModdingPatch.VerifiedOffset(_installation)!.Value;
        Assert.False(DrgLaunchRepair.NeedsCheck(Game, offset));
        Assert.False(DrgLaunchRepair.CanRepair(Applied, new AppSettings(), _installation, _deployment));
        var update = DrgModdingFixture.Build(7920, layout: 0x48);
        await File.WriteAllBytesAsync(Game, update, Token);
        Assert.True(DrgLaunchRepair.NeedsCheck(Game, offset));
        Assert.True(DrgLaunchRepair.CanRepair(Applied, new AppSettings(), _installation, _deployment));
        Assert.True(_deployment.PrepareGameLaunch(_installation, true));
        Assert.Equal(update, File.ReadAllBytes(BackupFor(update)));
        Assert.False(DrgLaunchRepair.NeedsCheck(Game, DrgModdingPatch.VerifiedOffset(_installation)!.Value));
        Assert.True(NewDeployment(() => throw new Exception("Unnecessary rewrite")).PrepareGameLaunch(_installation, true));
        Assert.Equal("first", File.ReadAllText(Pak));
    }

    [Fact]
    public async Task SteamLibrarySlashesInSavedProfileMatchTheNormalizedInstallPath()
    {
        await ApplyAsync(disable: false);
        var saved = _installation.GamePakPath.Replace(_root.FullName, _root.FullName.Replace('\\', '/'));
        var profile = Applied with { AppliedProfile = new(saved, "Mods") };
        Assert.True(DrgLaunchRepair.CanRepair(profile, new AppSettings(), _installation, _deployment));
    }

    [Fact]
    public async Task LaunchHonorsOptOutAndIgnoresMissingOrForeignPaks()
    {
        await ApplyAsync(disable: false);
        Assert.False(_deployment.PrepareGameLaunch(_installation, false));
        Assert.False(DrgLaunchRepair.CanRepair(Applied, new AppSettings { DisableBuiltInModdingOnApply = false }, _installation, _deployment));
        Assert.False(DrgLaunchRepair.CanRepair(Applied with { AppliedProfile = null }, new AppSettings(), _installation, _deployment));
        Assert.False(DrgLaunchRepair.CanRepair(Applied with { AppliedProfile = new("other.pak", "Other") }, new AppSettings(), _installation, _deployment));
        File.Delete(Pak);
        Assert.False(DrgLaunchRepair.CanRepair(Applied, new AppSettings(), _installation, _deployment));
        Assert.False(_deployment.PrepareGameLaunch(_installation, true));
        File.WriteAllText(Pak, "other manager");
        Assert.False(DrgLaunchRepair.CanRepair(Applied, new AppSettings(), _installation, _deployment));
        Assert.False(_deployment.PrepareGameLaunch(_installation, true));
        Assert.Equal(_stock, File.ReadAllBytes(Game));
        Assert.False(File.Exists(Backup));
    }

    [Fact]
    public async Task UnverifiedBuildOrConflictingBackupNeverQualifiesForAutomaticClose()
    {
        await ApplyAsync(disable: false);
        File.WriteAllText(Backup, "other backup");
        Assert.False(DrgLaunchRepair.CanRepair(Applied, new AppSettings(), _installation, _deployment));
        var unknown = DrgModdingFixture.Build(duplicate: true);
        File.WriteAllBytes(Game, unknown);
        Assert.False(DrgLaunchRepair.CanRepair(Applied, new AppSettings(), _installation, _deployment));
        Assert.Throws<InvalidOperationException>(() => _deployment.PrepareGameLaunch(_installation, true));
        Assert.Equal(unknown, File.ReadAllBytes(Game));
        Assert.Equal("other backup", File.ReadAllText(Backup));
    }

    [Fact]
    public async Task SwitchProfilesThenDisableRestoresExactOriginalAndRemovesBackup()
    {
        await ApplyAsync();
        Assert.Equal(_patched, File.ReadAllBytes(Game));
        Assert.Equal(_stock, File.ReadAllBytes(Backup));
        await File.WriteAllTextAsync(_staged, "second", Token);
        await ApplyAsync();
        Assert.Equal("second", File.ReadAllText(Pak));
        Assert.True(NewDeployment().IsGamePatched(_installation));
        Assert.Equal(_stock, File.ReadAllBytes(Backup));
        await NewDeployment().DisableAsync(_installation, Token);
        Assert.Equal(_stock, File.ReadAllBytes(Game));
        Assert.False(File.Exists(Pak));
        Assert.False(File.Exists(Backup));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(Game)!));
        Assert.False(_deployment.SynchronizeGamePatch(_installation, true));
    }

    [Fact]
    public async Task UnchangedPakStillHonorsOptInAndOptOut()
    {
        await ApplyAsync(disable: false);
        Assert.False(File.Exists(Backup));
        Assert.Equal(_stock, File.ReadAllBytes(Game));
        await ApplyAsync();
        Assert.True(_deployment.IsGamePatched(_installation));
        Assert.False(_deployment.SynchronizeGamePatch(_installation, true));
        await ApplyAsync(disable: false);
        Assert.True(_deployment.IsApplied(_installation));
        Assert.Equal(_stock, File.ReadAllBytes(Game));
        Assert.False(File.Exists(Backup));
    }

    [Fact]
    public async Task StartupRepairsAfterSteamVerificationOnlyOnce()
    {
        await ApplyAsync();
        File.Copy(Backup, Game, overwrite: true);
        var reopened = NewDeployment();
        Assert.False(reopened.IsGamePatched(_installation));
        Assert.True(reopened.SynchronizeGamePatch(_installation, true));
        Assert.False(reopened.SynchronizeGamePatch(_installation, true));
        Assert.Equal(_stock, File.ReadAllBytes(Backup));
        Assert.Equal(_patched, File.ReadAllBytes(Game));
        Assert.True(reopened.SynchronizeGamePatch(_installation, false));
        Assert.True(reopened.IsApplied(_installation));
        Assert.Equal(_stock, File.ReadAllBytes(Game));
    }

    [Fact]
    public async Task StartupNeverPatchesForAbsentOrForeignPak()
    {
        Assert.False(_deployment.SynchronizeGamePatch(_installation, true));
        await ApplyAsync(disable: false);
        await File.WriteAllTextAsync(Pak, "unrelated mod pack", Token);
        Assert.False(_deployment.SynchronizeGamePatch(_installation, true));
        Assert.Equal(_stock, File.ReadAllBytes(Game));
        Assert.False(File.Exists(Backup));
    }

    [Fact]
    public async Task DisableStillRestoresIfOwnedPakHasAlreadyBeenRemoved()
    {
        await ApplyAsync();
        File.Delete(Pak);
        await _deployment.DisableAsync(_installation, Token);
        Assert.Equal(_stock, File.ReadAllBytes(Game));
        Assert.False(File.Exists(Backup));
    }

    [Fact]
    public async Task StartupRestoresWhenJournaledPakDisappearsButRespectsForeignFiles()
    {
        await ApplyAsync();
        await File.WriteAllTextAsync(Pak, "other manager", Token);
        var reopened = NewDeployment();
        Assert.False(reopened.RestorePatchForMissingPak(_installation));
        Assert.Equal(_patched, File.ReadAllBytes(Game));
        File.Delete(Pak);
        var unrelated = new ModDeployment(Path.Combine(_root.FullName, "other"), static () => { });
        Assert.False(unrelated.RestorePatchForMissingPak(_installation));
        Assert.True(reopened.RestorePatchForMissingPak(_installation));
        Assert.Equal(_stock, File.ReadAllBytes(Game));
        Assert.False(File.Exists(Backup));
        Assert.False(reopened.RestorePatchForMissingPak(_installation));
    }

    [Fact]
    public async Task BackupAppearingDuringPreparationIsNotOverwritten()
    {
        await ApplyAsync(disable: false);
        var deployment = NewDeployment(() =>
        {
            if (Directory.EnumerateFiles(Path.GetDirectoryName(Game)!, "*.tmp").Any())
                File.WriteAllText(Backup, "other backup");
        });
        Assert.Throws<InvalidOperationException>(() => deployment.SynchronizeGamePatch(_installation, true));
        Assert.Equal(_stock, File.ReadAllBytes(Game));
        Assert.Equal("other backup", File.ReadAllText(Backup));
    }

    [Fact]
    public async Task CompatibleUpdateRepatchesAndRestoresNewVersionOnly()
    {
        await ApplyAsync();
        const int moved = 7920;
        var update = DrgModdingFixture.Build(moved, layout: 0x48);
        await File.WriteAllBytesAsync(Game, update, Token);
        var reopened = NewDeployment();
        Assert.False(reopened.IsGamePatched(_installation));
        Assert.True(reopened.SynchronizeGamePatch(_installation, true));
        Assert.Equal(DrgModdingFixture.Disabled(update, moved), File.ReadAllBytes(Game));
        Assert.Equal(update, File.ReadAllBytes(BackupFor(update)));
        Assert.False(reopened.SynchronizeGamePatch(_installation, true));
        await reopened.DisableAsync(_installation, Token);
        Assert.Equal(update, File.ReadAllBytes(Game));
        Assert.False(File.Exists(BackupFor(update)));
    }

    [Fact]
    public async Task ChangedContentAtSameSizeAndOffsetGetsANewBackup()
    {
        await ApplyAsync();
        var update = (byte[])_stock.Clone();
        update[^1]++;
        await File.WriteAllBytesAsync(Game, update, Token);
        await ApplyAsync();
        Assert.True(_deployment.IsGamePatched(_installation));
        Assert.Equal(update, File.ReadAllBytes(BackupFor(update)));
        await _deployment.DisableAsync(_installation, Token);
        Assert.Equal(update, File.ReadAllBytes(Game));
    }

    [Theory]
    [InlineData(0, 0x48)]
    [InlineData(1028, 0xD8)]
    [InlineData(4056, 0x48)]
    [InlineData(131040, 0xD8)]
    [InlineData(131071, 0x48)]
    [InlineData(131072, 0xD8)]
    public async Task ResolverHandlesMovedSitesAndBlockBoundaries(int site, byte layout)
    {
        var image = DrgModdingFixture.Build(site, layout);
        await File.WriteAllBytesAsync(Game, image, Token);
        await ApplyAsync();
        Assert.Equal(DrgModdingFixture.Disabled(image, site), File.ReadAllBytes(Game));
        Assert.True(_deployment.IsGamePatched(_installation));
        await _deployment.DisableAsync(_installation, Token);
        Assert.Equal(image, File.ReadAllBytes(Game));
    }

    [Theory]
    [InlineData(112)]
    [InlineData(131076)]
    public async Task MultipleValidSitesPreventInstallation(int site)
    {
        var image = DrgModdingFixture.Build(site, duplicate: true);
        await File.WriteAllBytesAsync(Game, image, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ApplyAsync());
        Assert.Equal(image, File.ReadAllBytes(Game));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(Game)!));
        Assert.False(File.Exists(Pak));
    }

    [Theory]
    [InlineData("option")]
    [InlineData("call")]
    [InlineData("reference")]
    [InlineData("layout")]
    [InlineData("result")]
    [InlineData("signed")]
    [InlineData("dll")]
    [InlineData("machine")]
    [InlineData("writable")]
    [InlineData("truncated")]
    [InlineData("overflow")]
    public async Task PartialMatchesAndUnsuitableImagesAreLeftIntact(string reason)
    {
        const int p = DrgModdingFixture.Text + DrgModdingFixture.DefaultSite;
        byte[] file = (byte[])_stock.Clone();
        switch (reason)
        {
            case "option": file[^476]++; break;
            case "call": file[p + 33] = 0x7F; break;
            case "reference": file[p + 28] = 0x80; break;
            case "layout": file[p + 4]++; break;
            case "result": file[p + 37]++; break;
            case "signed": file[0x12C] = 1; break;
            case "dll": file[0x97] |= 0x20; break;
            case "machine": file[0x84]++; break;
            case "writable": file[DrgModdingFixture.FirstSection + 39] |= 0x80; break;
            case "truncated": file = file[..^1]; break;
            case "overflow": file[DrgModdingFixture.FirstSection + 23] = 0x7F; break;
            default: throw new ArgumentOutOfRangeException(nameof(reason));
        }
        await File.WriteAllBytesAsync(Game, file, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ApplyAsync());
        Assert.Equal(file, File.ReadAllBytes(Game));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(Game)!));
        Assert.False(File.Exists(Pak));
    }

    [Fact]
    public async Task ModifiedBackupDecisionBytesCannotBeRestoredEvenWhenPatchedOutputWouldMatch()
    {
        await ApplyAsync();
        var changed = (byte[])_stock.Clone();
        changed[DrgModdingFixture.Text + DrgModdingFixture.DefaultSite + DrgModdingFixture.Decision + 1]++;
        await File.WriteAllBytesAsync(Backup, changed, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _deployment.DisableAsync(_installation, Token));
        Assert.Equal(_patched, File.ReadAllBytes(Game));
        Assert.Equal(changed, File.ReadAllBytes(Backup));
    }

    [Fact]
    public async Task IncompatibleSteamUpdateIsNeverOverwrittenOrDowngraded()
    {
        await ApplyAsync();
        var updated = (byte[])_stock.Clone();
        updated[DrgModdingFixture.Text + DrgModdingFixture.DefaultSite]++;
        await File.WriteAllBytesAsync(Game, updated, Token);
        Assert.Throws<InvalidOperationException>(() => _deployment.SynchronizeGamePatch(_installation, true));
        await File.WriteAllTextAsync(_staged, "a different profile", Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ApplyAsync());
        Assert.Equal("first", File.ReadAllText(Pak));
        await _deployment.DisableAsync(_installation, Token);
        Assert.Equal(updated, File.ReadAllBytes(Game));
        Assert.Equal(_stock, File.ReadAllBytes(Backup));
        Assert.False(File.Exists(Pak));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DamagedOrMissingBackupCannotReplaceGame(bool missing)
    {
        await ApplyAsync();
        if (missing) File.Delete(Backup);
        else await File.WriteAllBytesAsync(Backup, _patched, Token);
        Assert.Throws<InvalidOperationException>(() => _deployment.IsGamePatched(_installation));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _deployment.DisableAsync(_installation, Token));
        Assert.Equal(_patched, File.ReadAllBytes(Game));
        Assert.True(_deployment.IsApplied(_installation));
    }

    [Fact]
    public async Task PreexistingUnrelatedBackupIsPreserved()
    {
        await File.WriteAllTextAsync(Backup, "foreign", Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ApplyAsync());
        Assert.Equal("foreign", File.ReadAllText(Backup));
        Assert.False(File.Exists(Pak));
        Assert.Equal(_stock, File.ReadAllBytes(Game));
    }

    [Fact]
    public async Task MalformedExecutableIsNeverPatched()
    {
        byte[] file = "unrelated"u8.ToArray();
        await File.WriteAllBytesAsync(Game, file, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ApplyAsync());
        Assert.Equal(file, File.ReadAllBytes(Game));
        Assert.False(File.Exists(Pak));
        Assert.False(File.Exists(Backup));
    }

    [Fact]
    public async Task ChangedStagingFileCannotReachTheGameDirectoryAsAnExecutable()
    {
        var deployment = NewDeployment(() =>
        {
            foreach (var path in Directory.EnumerateFiles(Path.GetDirectoryName(Game)!, "*.tmp"))
                File.WriteAllText(path, "unexpected contents");
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            deployment.ApplyAsync(_installation, _staged, false, true, Token));
        Assert.Equal(_stock, File.ReadAllBytes(Game));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(Game)!));
        Assert.False(File.Exists(Pak));
    }

    [Fact]
    public async Task LaunchDuringPreparationPreventsReplacement()
    {
        await ApplyAsync(disable: false);
        var running = NewDeployment(() => throw new InvalidOperationException("Running"));
        Assert.Throws<InvalidOperationException>(() => running.SynchronizeGamePatch(_installation, true));
        Assert.False(File.Exists(Backup));
        Assert.Equal(_stock, File.ReadAllBytes(Game));
    }

    [Fact]
    public async Task PakSwapFailureRollsBackGamePatch()
    {
        var deployment = NewDeployment(() =>
        {
            if (File.Exists(Backup) && !File.Exists(Pak))
                File.WriteAllText(Pak, "other manager");
        });
        await Assert.ThrowsAnyAsync<IOException>(() =>
            deployment.ApplyAsync(_installation, _staged, false, true, Token));
        Assert.Equal("other manager", File.ReadAllText(Pak));
        Assert.Equal(_stock, File.ReadAllBytes(Game));
        Assert.False(File.Exists(Backup));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
