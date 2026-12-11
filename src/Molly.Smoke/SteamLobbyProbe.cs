using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Molly.Core.ModIo;
using Molly.Core.Steam;

namespace Molly.Smoke;

internal static class SteamLobbyProbe
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    public static async Task<int> RunAsync(string[] args)
    {
        ulong lobby = 0;
        if (args.Length > 1 || (args.Length == 1 &&
            (!ulong.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out lobby) || lobby == 0)))
        {
            return Error("Usage: Molly.Smoke --inspect-steam-lobby [numeric Steam lobby ID]", 2);
        }

        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return Error("The inspector requires x64 Windows and the Steam version of DRG.");
        }

        if (SteamInstallation.Discover() is not { } installation ||
            SteamModListReporter.FindSteamLibrary(installation) is not { } library)
        {
            return Error("Could not locate DRG’s Steamworks library.");
        }

        using var native = SteamLobbyClient.Open(library);
        if (native is null) return Error("Steamworks could not initialize. Start Steam with DRG available on this account.");

        ISteamLobbyData steam = native;
        for (int attempt = 0; lobby == 0 && attempt < 20; attempt++)
        {
            lobby = SteamLobbyInspection.FindLocalDrgLobby(steam);
            if (lobby == 0) await Task.Delay(PollInterval);
        }

        if (lobby == 0)
        {
            return Error("Steamworks initialized, but Steam did not identify a current DRG lobby. Host a non-public test lobby or provide its Steam lobby ID.");
        }

        var snapshot = await WaitForLobbyDataAsync(steam, lobby);
        return snapshot is null
            ? Error("Steam did not expose DRG metadata for that lobby. Check its ID and visibility.")
            : await ShowAsync(snapshot);
    }

    private static async Task<SteamLobbySnapshot?> WaitForLobbyDataAsync(ISteamLobbyData steam, ulong lobby)
    {
        _ = steam.RequestLobbyData(lobby);
        using var timer = new PeriodicTimer(PollInterval);
        for (int attempt = 0; attempt < 32; attempt++)
        {
            await timer.WaitForNextTickAsync();
            _ = steam.GetLocalGame(); // Runs Steam's callback pump.
            if (SteamLobbyInspection.Read(steam, lobby) is { } snapshot)
            {
                return snapshot;
            }
        }

        return null;
    }

    private static async Task<int> ShowAsync(SteamLobbySnapshot snapshot)
    {
        Console.WriteLine($"Steam lobby {snapshot.LobbyId}");
        Console.WriteLine($"Server name {JsonSerializer.Serialize(snapshot.ServerName)}");
        SteamTooltipPreview preview;
        try
        {
            preview = SteamLobbyInspection.ReadTooltipPreview(snapshot.Mods);
            if (string.IsNullOrWhiteSpace(snapshot.Mods))
            {
                Console.WriteLine("Mods_s (empty)");
            }
            else
            {
                using var raw = JsonDocument.Parse(snapshot.Mods);
                Console.WriteLine($"Mods_s {JsonSerializer.Serialize(raw.RootElement)}");
            }
        }
        catch (JsonException)
        {
            Console.WriteLine($"Mods_s {JsonSerializer.Serialize(snapshot.Mods)}");
            return Error("Steam returned a mod list with invalid JSON or unexpected fields.");
        }

        if (preview.Mods.Count == 0)
        {
            Console.WriteLine("Tooltip preview: no visible mod.io entries.");
            return 0;
        }

        using var modIo = OpenModIo();
        Console.WriteLine("Tooltip preview for a client without these mods");
        foreach (var mod in preview.Mods)
        {
            string label = $"mod.io #{mod.ModIoId}";
            if (modIo is not null)
            {
                try
                {
                    label = (await modIo.GetModAsync(mod.ModIoId)).Name;
                }
                catch (ModIoException)
                {
                    // A hidden or inaccessible mod can still be shown by ID.
                }
            }

            var version = mod.Version.Length == 0 ? "" : $" · {JsonSerializer.Serialize(mod.Version)}";
            Console.WriteLine($"  {JsonSerializer.Serialize(label)}{version} · category {mod.Category}");
        }
        if (preview.AdditionalCount > 0) Console.WriteLine($"  Additional mods: {preview.AdditionalCount}");

        return 0;
    }

    private static ModIoClient? OpenModIo()
    {
        try
        {
            var key = Environment.GetEnvironmentVariable("MOLLY_MODIO_API_KEY");
            if (!string.IsNullOrWhiteSpace(key))
                return new ModIoClient(new ModIoCredential(ModIoCredentialKind.ApiKey, key));

            var token = Environment.GetEnvironmentVariable("MOLLY_MODIO_OAUTH_TOKEN");
            if (!string.IsNullOrWhiteSpace(token))
                return new ModIoClient(new ModIoCredential(ModIoCredentialKind.OAuthToken, token));
        }
        catch (ArgumentException)
        {
            Console.Error.WriteLine("The mod.io credential is invalid. The preview will use mod IDs.");
        }
        return null;
    }

    private static int Error(string message, int exitCode = 1)
    {
        Console.Error.WriteLine(message);
        return exitCode;
    }
}
