using Molly.Core.Profiles;
using Molly.Core.Steam;

namespace Molly.Core.Tests.Steam;

public sealed class SteamLaunchTests
{
    [Fact]
    public void RepairOnlyRunsAtStartupAndCannotImmediatelyLoop()
    {
        var now = DateTime.UtcNow;
        Assert.True(DrgLaunchRepair.IsFresh(now.AddSeconds(-1), now));
        Assert.False(DrgLaunchRepair.IsFresh(now.AddSeconds(1), now));
        Assert.False(DrgLaunchRepair.IsFresh(now.AddSeconds(-25), now));
        Assert.False(DrgLaunchRepair.IsFresh(now, now, now.AddMinutes(-1).Ticks));
        Assert.True(DrgLaunchRepair.IsFresh(now, now, now.AddMinutes(-2).Ticks));
    }

    [Fact]
    public void SteamRepairNeedsTheRuntimeEvenWithBothLobbyFeaturesOff()
    {
        var profile = ModProfileCollection.CreateDefault();
        Assert.True(profile.UsesRuntime);
        var unpatched = profile with { DisableBuiltInModdingOnApply = false };
        Assert.False(unpatched.UsesRuntime);
        Assert.True((unpatched with { LookupLobbyMods = true }).UsesRuntime);
        Assert.True((unpatched with { ShowLobbyModList = true }).UsesRuntime);
    }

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
