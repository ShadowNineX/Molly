namespace Molly.Core.Steam;

internal sealed class SteamLobbyPublication(ISteamLobbyData steam, ulong localPlayer)
{
    internal const string ServerNameKey = "DRG_SERVERNAME_s";
    internal const string ModsKey = "Mods_s";
    private ulong _requestedLobby;
    private string? _published;

    public LobbyReportState Publish(string payload)
    {
        var lobby = SteamLobbyInspection.FindLocalDrgLobby(steam);
        if (lobby == 0)
        {
            _requestedLobby = 0;
            return LobbyReportState.Waiting;
        }

        if (_requestedLobby != lobby)
        {
            _published = null;
            _requestedLobby = steam.RequestLobbyData(lobby) ? lobby : 0;
            return LobbyReportState.Waiting;
        }

        if (steam.GetLobbyOwner(lobby) != localPlayer ||
            !steam.GetLobbyData(lobby, ServerNameKey).StartsWith(DrgLobbyName.Prefix, StringComparison.OrdinalIgnoreCase))
            return LobbyReportState.Waiting;

        var previous = steam.GetLobbyData(lobby, ModsKey);
        if (previous == payload || previous == _published) return LobbyReportState.Published;
        var next = previous.Length == 0 || IsEmptyList(previous)
            ? payload : SteamModListReporter.IncludeNativePak(payload, previous);
        if (next is null || !steam.SetLobbyData(lobby, ModsKey, next)) return LobbyReportState.Waiting;
        _published = next;
        return LobbyReportState.Published;
    }

    private static bool IsEmptyList(string value)
    {
        var json = value.AsSpan().Trim();
        return json is ['[', .., ']'] && json[1..^1].Trim().IsEmpty;
    }
}

internal interface ISteamLobbyData
{
    (ulong GameId, ulong Lobby) GetLocalGame();
    bool RequestLobbyData(ulong lobby);
    ulong GetLobbyOwner(ulong lobby);
    string GetLobbyData(ulong lobby, string key);
    bool SetLobbyData(ulong lobby, string key, string value);
}

internal enum LobbyReportState
{
    Waiting,
    Published
}
