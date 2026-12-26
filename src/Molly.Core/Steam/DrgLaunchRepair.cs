using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32;
using Molly.Core.Profiles;

namespace Molly.Core.Steam;

/// <summary>One-shot handoff from the UE4SS startup callback to the registered portable launcher.</summary>
public static class DrgLaunchRepair
{
    public const string RegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ShadowNineX.Molly";
    public const string Argument = "--repair-drg-launch";
    private static readonly TimeSpan StartupWindow = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(2);

    // Keep launch metadata with the per-user registration, outside the game's mod directory.
    // The offset is only a fast negative check. Only the launcher can validate or patch a build.
    [SupportedOSPlatform("windows")]
    public static void Register(string launcher, SteamInstallation installation, bool enabled)
    {
        using var entry = Registry.CurrentUser.OpenSubKey(RegistryPath, writable: true);
        if (entry?.GetValue("UninstallString") is not string command ||
            !command.Equals($"\"{launcher}\" --uninstall", StringComparison.OrdinalIgnoreCase)) return;

        entry.DeleteValue("RepairGame", throwOnMissingValue: false);
        if (!enabled || DrgModdingPatch.VerifiedOffset(installation) is not long offset) return;
        using var file = File.OpenRead(launcher);
        entry.SetValue("RepairLauncher", launcher);
        entry.SetValue("RepairDigest", Convert.ToHexString(SHA256.HashData(file)));
        entry.SetValue("RepairOffset", offset, RegistryValueKind.QWord);
        entry.SetValue("RepairGame", installation.GameExecutablePath);
    }

    internal static bool IsFresh(DateTime start, DateTime now, long lastAttempt = 0) =>
        start <= now && now - start < StartupWindow &&
        (lastAttempt <= 0 || lastAttempt > now.Ticks || now.Ticks - lastAttempt >= Cooldown.Ticks);

    internal static bool NeedsCheck(string game, long offset)
    {
        if (offset < 0) return false;
        using var file = File.OpenRead(game);
        Span<byte> bytes = stackalloc byte[DrgModdingCheck.Disabled.Length];
        if (offset > file.Length - bytes.Length) return true;
        file.Position = offset;
        file.ReadExactly(bytes);
        return !bytes.SequenceEqual(DrgModdingCheck.Disabled);
    }

    [SupportedOSPlatform("windows")]
    internal static void RequestIfNeeded()
    {
        using var entry = Registry.CurrentUser.OpenSubKey(RegistryPath);
        if (entry?.GetValue("RepairGame") is not string game ||
            !game.Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) ||
            entry.GetValue("RepairOffset") is not long offset || !NeedsCheck(game, offset)) return;

        using var process = Process.GetCurrentProcess();
        var start = process.StartTime.ToUniversalTime();
        if (!IsFresh(start, DateTime.UtcNow, entry.GetValue("RepairAttempt") as long? ?? 0) ||
            entry.GetValue("RepairLauncher") is not string launcher ||
            entry.GetValue("RepairDigest") is not string digest ||
            !Path.IsPathFullyQualified(launcher) || launcher.StartsWith(@"\\", StringComparison.Ordinal) ||
            !launcher.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            entry.GetValue("UninstallString") is not string command ||
            !command.Equals($"\"{launcher}\" --uninstall", StringComparison.OrdinalIgnoreCase)) return;

        using var file = File.OpenRead(launcher);
        if (Convert.ToHexString(SHA256.HashData(file)) != digest) return;
        Process.StartAndForget(new ProcessStartInfo(launcher, [Argument,
            process.Id.ToString(CultureInfo.InvariantCulture), start.Ticks.ToString(CultureInfo.InvariantCulture)])
        {
            InheritedHandles = [],
            WorkingDirectory = Path.GetDirectoryName(launcher)!
        });
    }

    private static bool RepairEnabled(ModProfileCollection profiles, AppSettings settings, SteamInstallation installation) =>
        settings.DisableBuiltInModdingOnApply && profiles.AppliedProfile is { } applied &&
        Path.GetFullPath(installation.GamePakPath).Equals(Path.GetFullPath(applied.GamePakPath),
            StringComparison.OrdinalIgnoreCase);

    internal static bool CanRepair(ModProfileCollection profiles, AppSettings settings, SteamInstallation installation,
        ModDeployment deployment) =>
        RepairEnabled(profiles, settings, installation) && deployment.IsApplied(installation) &&
        DrgModdingPatch.CanRepair(installation);

    [SupportedOSPlatform("windows")]
    public static async Task RepairAsync(string dataDirectory, string launcher, int pid, long startTicks)
    {
        using var game = Process.GetProcessById(pid);
        _ = game.SafeHandle;
        var start = game.StartTime.ToUniversalTime();
        if (start.Ticks != startTicks || !IsFresh(start, DateTime.UtcNow)) return;

        var preferences = new AppSettingsStore(dataDirectory);
        var settings = await preferences.LoadAsync().ConfigureAwait(false);
        if (!settings.DisableBuiltInModdingOnApply) return;
        var store = new ProfileStore(dataDirectory);
        var profiles = await store.LoadAsync().ConfigureAwait(false);
        if (profiles.AppliedProfile is not { } applied) return;
        var installation = SteamInstallation.FromPakPath(applied.GamePakPath);
        var deployment = new ModDeployment(dataDirectory);
        using var entry = Registry.CurrentUser.OpenSubKey(RegistryPath, writable: true);
        if (entry?.GetValue("RepairGame") is not string registered ||
            !registered.Equals(installation.GameExecutablePath, StringComparison.OrdinalIgnoreCase) ||
            !registered.Equals(game.MainModule?.FileName, StringComparison.OrdinalIgnoreCase) ||
            !new DrgRuntimeDeployment(dataDirectory).IsInstalled(installation) ||
            !CanRepair(profiles, settings, installation, deployment)) return;

        // UE4SS can start before the window exists. Never force-terminate the game or
        // send a close request to an older session, a replacement PID, or a second window.
        while (!game.HasExited && game.MainWindowHandle == 0 && IsFresh(start, DateTime.UtcNow))
        {
            await Task.Delay(150).ConfigureAwait(false);
            game.Refresh();
        }
        var now = DateTime.UtcNow;
        if (game.HasExited || !IsFresh(start, now, entry.GetValue("RepairAttempt") as long? ?? 0)) return;
        entry.SetValue("RepairAttempt", now.Ticks, RegistryValueKind.QWord);
        if (!game.CloseMainWindow()) throw new InvalidOperationException("DRG could not receive a close request.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await game.WaitForExitAsync(timeout.Token).ConfigureAwait(false);

        profiles = await store.LoadAsync().ConfigureAwait(false);
        settings = await preferences.LoadAsync().ConfigureAwait(false);
        if (!RepairEnabled(profiles, settings, installation)) return;
        SteamInstallation.EnsureGameClosed();
        if (!deployment.PrepareGameLaunch(installation, true)) return;
        Register(launcher, installation, true);
        installation.Launch();
    }
}
