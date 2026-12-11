using System.Globalization;
using System.Text.Json;

namespace Molly.Core.Steam;

internal static class SteamLobbyInspection
{
    internal const int TooltipRowsPerGroup = 5;

    public static ulong FindLocalDrgLobby(ISteamLobbyData steam)
    {
        var (gameId, lobby) = steam.GetLocalGame();
        return (gameId & 0xFFFFFF) == SteamInstallation.AppIdNumber ? lobby : 0;
    }

    public static SteamLobbySnapshot? Read(ISteamLobbyData steam, ulong lobby)
    {
        if (steam.GetLobbyOwner(lobby) == 0) return null;

        var serverName = steam.GetLobbyData(lobby, SteamLobbyPublication.ServerNameKey);
        var mods = steam.GetLobbyData(lobby, SteamLobbyPublication.ModsKey);
        return serverName.Length > 0 || mods.Length > 0 ? new SteamLobbySnapshot(lobby, serverName, mods) : null;
    }

    public static SteamTooltipPreview ReadTooltipPreview(string mods)
    {
        if (string.IsNullOrWhiteSpace(mods)) return new([], 0);

        var entries = JsonSerializer.Deserialize(mods, SteamModListJsonContext.Default.SteamModListEntryArray)
            ?? throw new JsonException("The Steam mod list must be a JSON array.");
        var result = new List<SteamTooltipMod>(entries.Length);
        foreach (var entry in entries)
        {
            if (entry is { Category: > 0 } &&
                long.TryParse(entry.Id, NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0)
            {
                result.Add(new SteamTooltipMod(id, entry.Version ?? "", entry.Category));
            }
        }

        return new(result.Take(TooltipRowsPerGroup).ToArray(), Math.Max(0, result.Count - TooltipRowsPerGroup));
    }
}

internal sealed record SteamLobbySnapshot(ulong LobbyId, string ServerName, string Mods);
internal sealed record SteamTooltipMod(long ModIoId, string Version, int Category);
internal sealed record SteamTooltipPreview(IReadOnlyList<SteamTooltipMod> Mods, int AdditionalCount);
