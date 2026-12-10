using System.Runtime.InteropServices;

namespace Molly.Core.Steam;

internal sealed class SteamLobbyClient : IDisposable
{
    private const string ServerNameKey = "DRG_SERVERNAME_s";
    private const string ModsKey = "Mods_s";
    private readonly nint _library;
    private readonly VoidCall _shutdown;
    private readonly VoidCall _runCallbacks;
    private readonly GetGameCall _getGame;
    private readonly GetOwnerCall _getOwner;
    private readonly RequestDataCall _requestData;
    private readonly GetDataCall _getData;
    private readonly SetDataCall _setData;
    private readonly nint _friends;
    private readonly nint _matchmaking;
    private readonly ulong _owner;
    private ulong _lobby;

    private SteamLobbyClient(nint library, nint friends, nint matchmaking, ulong owner)
    {
        _library = library;
        _friends = friends;
        _matchmaking = matchmaking;
        _owner = owner;
        _shutdown = Export<VoidCall>(library, "SteamAPI_Shutdown");
        _runCallbacks = Export<VoidCall>(library, "SteamAPI_RunCallbacks");
        _getGame = Export<GetGameCall>(library, "SteamAPI_ISteamFriends_GetFriendGamePlayed");
        _getOwner = Export<GetOwnerCall>(library, "SteamAPI_ISteamMatchmaking_GetLobbyOwner");
        _requestData = Export<RequestDataCall>(library, "SteamAPI_ISteamMatchmaking_RequestLobbyData");
        _getData = Export<GetDataCall>(library, "SteamAPI_ISteamMatchmaking_GetLobbyData");
        _setData = Export<SetDataCall>(library, "SteamAPI_ISteamMatchmaking_SetLobbyData");
    }

    internal static SteamLobbyClient? Open(string libraryPath)
    {
        if (!NativeLibrary.TryLoad(libraryPath, out var library)) return null;

        SteamLobbyClient? client = null;
        VoidCall? shutdown = null;
        var oldId = Environment.GetEnvironmentVariable("SteamAppId");
        var oldGameId = Environment.GetEnvironmentVariable("SteamGameId");
        try
        {
            Environment.SetEnvironmentVariable("SteamAppId", SteamInstallation.AppId);
            Environment.SetEnvironmentVariable("SteamGameId", SteamInstallation.AppId);
            if (!Export<InitCall>(library, "SteamAPI_Init")()) return null;
            shutdown = Export<VoidCall>(library, "SteamAPI_Shutdown");
            var user = Export<GetInterfaceCall>(library, "SteamAPI_SteamUser_v021")();
            var friends = Export<GetInterfaceCall>(library, "SteamAPI_SteamFriends_v017")();
            var matchmaking = Export<GetInterfaceCall>(library, "SteamAPI_SteamMatchmaking_v009")();
            if (user == nint.Zero || friends == nint.Zero || matchmaking == nint.Zero)
                return null;
            var owner = Export<GetIdCall>(library, "SteamAPI_ISteamUser_GetSteamID")(user);
            if (owner == 0) return null;
            client = new SteamLobbyClient(library, friends, matchmaking, owner);
            return client;
        }
        finally
        {
            Environment.SetEnvironmentVariable("SteamAppId", oldId);
            Environment.SetEnvironmentVariable("SteamGameId", oldGameId);
            if (client is null)
            {
                shutdown?.Invoke();
                NativeLibrary.Free(library);
            }
        }
    }

    internal LobbyReportState Publish(string payload)
    {
        _runCallbacks();
        if (!_getGame(_friends, _owner, out var game) || game.Lobby == 0 ||
            (game.GameId & 0xFFFFFF) != SteamInstallation.AppIdNumber)
        {
            _lobby = 0;
            return LobbyReportState.Waiting;
        }

        if (_lobby != game.Lobby)
        {
            if (_requestData(_matchmaking, game.Lobby)) _lobby = game.Lobby;
            return LobbyReportState.Waiting;
        }

        if (_getOwner(_matchmaking, _lobby) != _owner ||
            !Read(ServerNameKey).StartsWith(DrgLobbyName.Prefix, StringComparison.OrdinalIgnoreCase))
            return LobbyReportState.Waiting;

        var previous = Read(ModsKey);
        if (previous == payload) return LobbyReportState.Published;
        if (previous.Length != 0) return LobbyReportState.Waiting;

        return _setData(_matchmaking, _lobby, ModsKey, payload) ? LobbyReportState.Published : LobbyReportState.Waiting;
    }

    public void Dispose()
    {
        _shutdown();
        NativeLibrary.Free(_library);
    }

    private string Read(string key) => Marshal.PtrToStringUTF8(_getData(_matchmaking, _lobby, key)) ?? "";

    private static T Export<T>(nint library, string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));

    [StructLayout(LayoutKind.Sequential)]
    private struct GameInfo
    {
        public ulong GameId;
        public uint RemoteIp;
        public ushort GamePort;
        public ushort QueryPort;
        public ulong Lobby;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    private delegate bool InitCall();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void VoidCall();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint GetInterfaceCall();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate ulong GetIdCall(nint user);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    private delegate bool GetGameCall(nint friends, ulong user, out GameInfo game);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate ulong GetOwnerCall(nint matchmaking, ulong lobby);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    private delegate bool RequestDataCall(nint matchmaking, ulong lobby);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint GetDataCall(nint matchmaking, ulong lobby, [MarshalAs(UnmanagedType.LPUTF8Str)] string key);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    private delegate bool SetDataCall(nint matchmaking, ulong lobby, [MarshalAs(UnmanagedType.LPUTF8Str)] string key,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
}

internal enum LobbyReportState
{
    Waiting,
    Published
}
