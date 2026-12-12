using System.Text;
using Molly.Core.Steam;

namespace Molly.Core.Tests.Steam;

public sealed class DrgLobbyNameTests : IDisposable
{
    private const string Section = "[/Script/FSD.FSDGameUserSettings]";
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("molly-lobby-name-");

    private string SettingsPath => Path.Combine(_work.FullName, "GameUserSettings.ini");
    private string ReceiptPath => Path.Combine(_work.FullName, "lobby.json");

    [Fact]
    public void ReapplyingKeepsOneTagAndRestoresTheOriginalSettingsBytes()
    {
        var original = $"{Section}\r\nLocalGameServerName=\"Lumière\"\r\nLocalGameServerNameFiltered=Lumière\r\nVolume=0.8\r\n";
        File.WriteAllText(SettingsPath, original, Encoding.Unicode);
        var baseline = File.ReadAllBytes(SettingsPath);

        DrgLobbyName.Synchronize(SettingsPath, ReceiptPath, applied: true);
        DrgLobbyName.Synchronize(SettingsPath, ReceiptPath, applied: true);
        var tag = File.ReadAllText(SettingsPath);
        Assert.Contains("LocalGameServerName=\"[MODDED] Lumière\"", tag, StringComparison.Ordinal);
        Assert.Contains("LocalGameServerNameFiltered=[MODDED] Lumière", tag, StringComparison.Ordinal);
        Assert.DoesNotContain("[MODDED] [MODDED]", tag, StringComparison.Ordinal);

        DrgLobbyName.Synchronize(SettingsPath, ReceiptPath, applied: false);
        Assert.Equal(baseline, File.ReadAllBytes(SettingsPath));
        Assert.False(File.Exists(ReceiptPath));
    }

    [Fact]
    public void RecheckRepairsOnlyTheMissingPrefixWhenDrgEditsBothNames()
    {
        File.WriteAllText(SettingsPath, $"{Section}\nLocalGameServerName=Old\nLocalGameServerNameFiltered=Old\n");
        DrgLobbyName.Synchronize(SettingsPath, ReceiptPath, applied: true);
        File.WriteAllText(SettingsPath, $"{Section}\nLocalGameServerName=\"[MODDED] New\"\nLocalGameServerNameFiltered=New\n");

        DrgLobbyName.Synchronize(SettingsPath, ReceiptPath, applied: true);
        Assert.Equal($"{Section}\nLocalGameServerName=\"[MODDED] New\"\nLocalGameServerNameFiltered=[MODDED] New\n",
            File.ReadAllText(SettingsPath));

        DrgLobbyName.Synchronize(SettingsPath, ReceiptPath, applied: false);
        Assert.Equal($"{Section}\nLocalGameServerName=\"New\"\nLocalGameServerNameFiltered=New\n", File.ReadAllText(SettingsPath));
    }

    [Fact]
    public void DisableKeepsGameServerNameChangesMadeWhileModsAreApplied()
    {
        File.WriteAllText(SettingsPath, $"{Section}\nLocalGameServerName=Original\nLocalGameServerNameFiltered=Original\n");
        DrgLobbyName.Synchronize(SettingsPath, ReceiptPath, applied: true);
        const string replacement = "[MODDED] Weekend crew";
        var changed = File.ReadAllText(SettingsPath).Replace("[MODDED] Original", replacement, StringComparison.Ordinal);
        File.WriteAllText(SettingsPath, changed + "Volume=0.2\n");

        DrgLobbyName.Synchronize(SettingsPath, ReceiptPath, applied: false);
        Assert.Contains("LocalGameServerName=Weekend crew", File.ReadAllText(SettingsPath), StringComparison.Ordinal);
        Assert.DoesNotContain("LocalGameServerName=[MODDED]", File.ReadAllText(SettingsPath), StringComparison.Ordinal);
        Assert.Contains("Volume=0.2", File.ReadAllText(SettingsPath), StringComparison.Ordinal);
        Assert.False(File.Exists(ReceiptPath));
    }

    [Fact]
    public void DisableRemovesSettingsCreatedByMollyForAnUnusedInstall()
    {
        DrgLobbyName.Synchronize(SettingsPath, ReceiptPath, applied: true);
        Assert.Contains("LocalGameServerName=[MODDED]", File.ReadAllText(SettingsPath), StringComparison.Ordinal);

        DrgLobbyName.Synchronize(SettingsPath, ReceiptPath, applied: false);

        Assert.False(File.Exists(SettingsPath));
        Assert.False(File.Exists(ReceiptPath));
    }

    [Fact]
    public void ConfiguredTagIsRetainedWhenMollyDidNotAddIt()
    {
        var original = $"{Section}\nLocalGameServerName=[MODDED] User label\nLocalGameServerNameFiltered=[MODDED] User label\n";
        File.WriteAllText(SettingsPath, original);

        DrgLobbyName.Synchronize(SettingsPath, ReceiptPath, applied: true);
        DrgLobbyName.Synchronize(SettingsPath, ReceiptPath, applied: false);

        Assert.Equal(original, File.ReadAllText(SettingsPath));
        Assert.False(File.Exists(ReceiptPath));
    }

    public void Dispose()
    {
        File.Delete(SettingsPath);
        File.Delete(ReceiptPath);
        _work.Delete();
    }
}
