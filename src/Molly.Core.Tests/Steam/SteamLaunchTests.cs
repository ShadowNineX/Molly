using Molly.Core.Steam;

namespace Molly.Core.Tests.Steam;

public sealed class SteamLaunchTests
{
    [Fact]
    public void MollyModeDisablesBuiltInModdingForSteamLaunch()
    {
        var installation = new SteamInstallation("game.pak", "steam.exe", null);

        var launch = installation.CreateLaunchStartInfo(disableBuiltInModding: true);

        Assert.False(launch.UseShellExecute);
        Assert.Equal(["-applaunch", SteamInstallation.AppId, "-disablemodding"], launch.ArgumentList);
    }

    [Fact]
    public void NormalModeUsesSteamWithoutAModdingOverride()
    {
        var installation = new SteamInstallation("game.pak", "steam.exe", null);

        var launch = installation.CreateLaunchStartInfo(disableBuiltInModding: false);

        Assert.False(launch.UseShellExecute);
        Assert.Equal(["-applaunch", SteamInstallation.AppId], launch.ArgumentList);
    }

    [Theory]
    [InlineData(true, "steam://run/548430//-disablemodding/")]
    [InlineData(false, "steam://run/548430")]
    public void SteamProtocolFallbackUsesTheSelectedMode(bool disableBuiltInModding, string expectedUrl)
    {
        var installation = new SteamInstallation("game.pak", null, null);

        var launch = installation.CreateLaunchStartInfo(disableBuiltInModding);

        Assert.True(launch.UseShellExecute);
        Assert.Equal(expectedUrl, launch.FileName);
        Assert.Empty(launch.ArgumentList);
    }
}
