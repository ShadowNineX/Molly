using Molly.Core.Steam;

namespace Molly.Core.Tests.Steam;

public sealed class SteamLaunchTests
{
    [Fact]
    public void LaunchLeavesGameArgumentsToSteamForBothLaunchMethods()
    {
        var installation = new SteamInstallation("game.pak", "steam.exe", null);
        var launch = installation.CreateLaunchStartInfo();
        var fallback = (installation with { SteamExecutablePath = null }).CreateLaunchStartInfo();

        Assert.False(launch.UseShellExecute);
        Assert.Equal(["-applaunch", SteamInstallation.AppId], launch.ArgumentList);
        Assert.True(fallback.UseShellExecute);
        Assert.Equal("steam://run/548430", fallback.FileName);
        Assert.Empty(fallback.ArgumentList);
    }
}
