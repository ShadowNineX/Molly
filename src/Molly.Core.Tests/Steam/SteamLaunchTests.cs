using Molly.Core.Profiles;
using Molly.Core.Steam;

namespace Molly.Core.Tests.Steam;

public sealed class SteamLaunchTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void OnlyAnOptedInLaunchWithAppliedModsAddsTheFlag(bool optedIn, bool applied, bool expected)
    {
        var profiles = ModProfileCollection.CreateDefault() with { DisableBuiltInModding = optedIn };
        var installation = new SteamInstallation("game.pak", "steam.exe", null);
        bool disable = profiles.ShouldDisableBuiltInModding(applied);
        var launch = installation.CreateLaunchStartInfo(disable);
        var fallback = (installation with { SteamExecutablePath = null }).CreateLaunchStartInfo(disable);

        Assert.False(launch.UseShellExecute);
        string[] arguments = expected
            ? ["-applaunch", SteamInstallation.AppId, "-disablemodding"]
            : ["-applaunch", SteamInstallation.AppId];
        Assert.Equal(arguments, launch.ArgumentList);
        Assert.True(fallback.UseShellExecute);
        Assert.Equal(expected ? "steam://run/548430//-disablemodding/" : "steam://run/548430", fallback.FileName);
        Assert.Empty(fallback.ArgumentList);
    }
}
