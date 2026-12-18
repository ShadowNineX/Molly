using System.Runtime.InteropServices;
using System.Text.Json;
using Molly.Core;
using Molly.Core.ModIo;
using Molly.Core.Steam;
using Molly.Unreal.Runtime;

namespace Molly.Runtime;

public static class RuntimeExports
{
    // Lua passes true as the sole argument to Open and PublishLobby. Returning one
    // result echoes that argument, zero results means nil. No Lua ABI dependency.
    [UnmanagedCallersOnly(EntryPoint = "luaopen_molly")]
    public static int Open(nint luaState)
    {
        if (luaState == 0) return 0;
        try { return ModRuntime.Start() ? 1 : 0; }
        catch (Exception exception) { ModRuntime.Log("Startup", exception); }
        return 0;
    }

    [UnmanagedCallersOnly(EntryPoint = "molly_publish_lobby")]
    public static int PublishLobby(nint luaState)
    {
        if (luaState == 0) return 0;
        try { return ModRuntime.PublishLobby() ? 1 : 0; }
        catch (Exception exception) { ModRuntime.Log("Publication", exception); }
        return 0;
    }

    [UnmanagedCallersOnly(EntryPoint = "molly_shutdown")]
    public static int Shutdown(nint luaState)
    {
        if (luaState == 0) return 0;
        try { ModRuntime.Stop(); }
        catch (Exception exception) { ModRuntime.Log("Shutdown", exception); }
        return 0;
    }
}

internal static class NativeExport
{
    internal static T? Find<T>(nint module, string name) where T : Delegate =>
        NativeLibrary.TryGetExport(module, name, out var address)
            ? Marshal.GetDelegateForFunctionPointer<T>(address) : null;
}

internal static class ModRuntime
{
    private static readonly Lock Gate = new();
    private static bool _pinned;
    private static bool _started;
    private static bool _launchChecked;
    private static CancellationTokenSource? _titles;
    private static Task _server = Task.CompletedTask;
    private static string? _payload;
    private static SteamBridge? _steam;

    internal static bool Start()
    {
        lock (Gate)
        {
            if (_started) return _payload is not null;
            if (!IsDrgProcess()) return false;
            var directory = Path.GetDirectoryName(Environment.ProcessPath)!;
            // NativeAOT does not support unloading when Lua closes its module handles.
            if (!_pinned)
            {
                _ = NativeLibrary.Load(Path.Combine(directory, DrgRuntimeDeployment.RuntimeDllName));
                _pinned = true;
            }
            var path = Path.Combine(directory, DrgRuntimeDeployment.ConfigurationName);
            if (!File.Exists(path)) return false;
            var config = JsonSerializer.Deserialize(File.ReadAllBytes(path), DrgRuntimeJsonContext.Default.DrgRuntimeConfiguration);
            if (config is null) return false;

            if (!_launchChecked)
            {
                _launchChecked = true;
                try { DrgLaunchRepair.RequestIfNeeded(); }
                catch (Exception exception) { Log("Launch check", exception); }
            }

            if (config.LookupLobbyMods && config.LookupSession is { } session && config.ApiKeyProtected is { } key)
            {
                _titles = new CancellationTokenSource();
                var token = _titles.Token;
                _server = Task.Run(() => ServeTitlesAsync(session, key, token), token);
            }
            if (config.PublishLobbyMods && !string.IsNullOrWhiteSpace(config.Payload))
                _payload = config.Payload;
            _started = true;
            return _payload is not null;
        }
    }

    // Only called by UE4SS game-thread timers. Steam tears down its interfaces on
    // exit, so the background title server must never query or retain Steam data.
    internal static bool PublishLobby()
    {
        lock (Gate)
        {
            if (_payload is null) return false;
            _steam = SteamBridge.Attach(_steam);
            if (_steam is null || _steam.Publication.Publish(_payload) == LobbyReportState.Waiting) return true;
            _steam = null;
            return false;
        }
    }

    internal static void Stop()
    {
        lock (Gate)
        {
            _started = false;
            _payload = null;
            _steam = null;
            if (_titles is null) return;
            _ = StopServerAsync(_titles, _server);
            _titles = null;
            _server = Task.CompletedTask;
        }
    }

    private static async Task StopServerAsync(CancellationTokenSource lifetime, Task server)
    {
        using (lifetime)
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            try { await server.ConfigureAwait(false); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }
    }

    private static async Task ServeTitlesAsync(Guid session, string protectedKey, CancellationToken token)
    {
        try
        {
            if (RuntimeSecret.Unprotect(protectedKey) is not { } key) return;
            using var handler = ApiTransport.CreateHandler();
            using var client = new ModIoClient(new ModIoCredential(ModIoCredentialKind.ApiKey, key), null, handler);
            var server = new LobbyTitleServer(new LobbyTitleEndpoint(session), client);
            await server.RunAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            Log("Title lookup", exception);
        }
    }

    private static bool IsDrgProcess() =>
        string.Equals(Path.GetFileName(Environment.ProcessPath), "FSD-Win64-Shipping.exe", StringComparison.OrdinalIgnoreCase);

    internal static void Log(string operation, Exception exception)
    {
        try
        {
            File.AppendAllText(Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "ue4ss", "Molly.log"),
                $"{DateTimeOffset.UtcNow:O} {operation} failed: {exception.GetType().Name}\r\n");
        }
        catch (Exception) { /* A logging failure must never cross the Lua boundary. */ }
    }
}

internal sealed partial class SteamBridge : ISteamLobbyData
{
    private readonly nint _friends;
    private readonly nint _matchmaking;
    private readonly ulong _owner;
    private readonly GetGameCall _getGame;
    private readonly RequestDataCall _requestData;
    private readonly GetOwnerCall _getOwner;
    private readonly GetDataCall _getData;
    private readonly SetDataCall _setData;
    internal SteamLobbyPublication Publication { get; }

    private SteamBridge(nint friends, nint matchmaking, ulong owner, GetGameCall getGame,
        RequestDataCall requestData, GetOwnerCall getOwner, GetDataCall getData, SetDataCall setData)
    {
        _friends = friends;
        _matchmaking = matchmaking;
        _owner = owner;
        _getGame = getGame;
        _requestData = requestData;
        _getOwner = getOwner;
        _getData = getData;
        _setData = setData;
        Publication = new SteamLobbyPublication(this, owner);
    }

    internal static SteamBridge? Attach(SteamBridge? previous)
    {
        var library = GetModuleHandle("steam_api64.dll");
        if (library == 0 || (NativeExport.Find<GetPipeCall>(library, "SteamAPI_GetHSteamPipe")?.Invoke() ?? 0) == 0)
            return null;
        var user = NativeExport.Find<GetInterfaceCall>(library, "SteamAPI_SteamUser_v021")?.Invoke() ?? 0;
        var friends = NativeExport.Find<GetInterfaceCall>(library, "SteamAPI_SteamFriends_v017")?.Invoke() ?? 0;
        var matchmaking = NativeExport.Find<GetInterfaceCall>(library, "SteamAPI_SteamMatchmaking_v009")?.Invoke() ?? 0;
        if (user == 0 || friends == 0 || matchmaking == 0) return null;
        var owner = NativeExport.Find<GetIdCall>(library, "SteamAPI_ISteamUser_GetSteamID")?.Invoke(user) ?? 0;
        if (previous is not null && previous._friends == friends && previous._matchmaking == matchmaking &&
            previous._owner == owner) return previous;
        var getGame = NativeExport.Find<GetGameCall>(library, "SteamAPI_ISteamFriends_GetFriendGamePlayed");
        var requestData = NativeExport.Find<RequestDataCall>(library, "SteamAPI_ISteamMatchmaking_RequestLobbyData");
        var getOwner = NativeExport.Find<GetOwnerCall>(library, "SteamAPI_ISteamMatchmaking_GetLobbyOwner");
        var getData = NativeExport.Find<GetDataCall>(library, "SteamAPI_ISteamMatchmaking_GetLobbyData");
        var setData = NativeExport.Find<SetDataCall>(library, "SteamAPI_ISteamMatchmaking_SetLobbyData");
        return owner == 0 || getGame is null || requestData is null || getOwner is null || getData is null || setData is null
            ? null
            : new SteamBridge(friends, matchmaking, owner, getGame, requestData, getOwner, getData, setData);
    }

    public (ulong GameId, ulong Lobby) GetLocalGame() =>
        _getGame(_friends, _owner, out var game) ? (game.GameId, game.Lobby) : default;
    public bool RequestLobbyData(ulong lobby) => _requestData(_matchmaking, lobby);
    public ulong GetLobbyOwner(ulong lobby) => _getOwner(_matchmaking, lobby);
    public string GetLobbyData(ulong lobby, string key) =>
        Marshal.PtrToStringUTF8(_getData(_matchmaking, lobby, key)) ?? "";
    public bool SetLobbyData(ulong lobby, string key, string value) => _setData(_matchmaking, lobby, key, value);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandle(string moduleName);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int GetPipeCall();
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint GetInterfaceCall();
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate ulong GetIdCall(nint user);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.U1)]
    private delegate bool GetGameCall(nint friends, ulong user, out GameInfo game);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.U1)]
    private delegate bool RequestDataCall(nint matchmaking, ulong lobby);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate ulong GetOwnerCall(nint matchmaking, ulong lobby);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint GetDataCall(nint matchmaking, ulong lobby, [MarshalAs(UnmanagedType.LPUTF8Str)] string key);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.U1)]
    private delegate bool SetDataCall(nint matchmaking, ulong lobby, [MarshalAs(UnmanagedType.LPUTF8Str)] string key,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [StructLayout(LayoutKind.Sequential)]
    private struct GameInfo
    {
        public ulong GameId;
        // Steam writes these fields before the lobby ID, even when only the ID is read.
        public uint RemoteIp;
        public ushort GamePort;
        public ushort QueryPort;
        public ulong Lobby;
    }
}
