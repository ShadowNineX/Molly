using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Molly.Core.Integration;
using Molly.Core.ModIo;
using Molly.Core.Profiles;

namespace Molly.Core.Steam;

public static class SteamModListReporter
{
    public const string Scheme = "molly-drg";
    internal const string LobbyUri = Scheme + "://lobby/";
    private const int SteamValueLimit = 8192;
    // DRG displays nonzero categories in the tooltip. Only 1 and 2 trigger its
    // approved/sandbox joining workflow. A Molly entry is informational.
    private const int InformationalCategory = 3;
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);

    internal static bool IsLobbyActivation(string? uri) => string.Equals(uri, LobbyUri, StringComparison.OrdinalIgnoreCase);

    // Steam tracks the caller until its process exits, even after SteamAPI_Shutdown.
    // Run only in the headless protocol activation, never in the manager window.
    public static async Task RunForActivationAsync(string? uri, string dataDirectory, CancellationToken cancellationToken = default,
        ModIoClientFactory? clients = null)
    {
        if (!IsLobbyActivation(uri) || !OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var options = await new ProfileStore(dataDirectory).ReadLobbyOptionsAsync(cancellationToken).ConfigureAwait(false);
            if (options?.AppliedProfile?.GamePakPath is not { } path) return;
            var installation = SteamInstallation.FromPakPath(path);
            using var game = installation.OpenRunningGame();
            if (game is null) return;
            using var session = TryClaimSession(game.Id);
            if (session is null) return;
            var deployment = new ModDeployment(dataDirectory);
            await RunUntilExitAsync(game, token => RunSessionAsync(installation, deployment, options, clients, token), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or
            EntryPointNotFoundException or DllNotFoundException or BadImageFormatException or InvalidOperationException or Win32Exception)
        {
            Debug.WriteLine($"Steam lobby mod report stopped ({exception.GetType().Name}).");
        }
    }

    [SupportedOSPlatform("windows")]
    internal static EventWaitHandle? TryClaimSession(int gameId)
    {
        var session = new EventWaitHandle(false, EventResetMode.ManualReset,
            $@"Local\Molly.SteamLobby.{gameId}", out bool first);
        if (first) return session;
        session.Dispose();
        return null;
    }

    internal static async Task RunUntilExitAsync(Process game, Func<CancellationToken, Task> report, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (game.HasExited) return;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var exit = game.WaitForExitAsync(stop.Token);
        var reporting = Task.Run(() => report(stop.Token), stop.Token);
        await Task.WhenAny(exit, reporting).ConfigureAwait(false);
        await stop.CancelAsync().ConfigureAwait(false);
        // Let SteamAPI_Shutdown finish, but never keep the helper alive on a stuck native call.
        try { await reporting.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (TimeoutException) when (!reporting.IsCompleted) { }
    }

    private static async Task RunSessionAsync(SteamInstallation installation, ModDeployment deployment,
        ModProfileCollection options, ModIoClientFactory? clients, CancellationToken token)
    {
        var (manifest, tagged) = ReadAppliedManifest(installation, deployment, token);
        if (manifest is null) return;
        var lookup = options.LookupLobbyMods && manifest.LookupLobbyMods && clients is not null
            ? LobbyModLookup.RunAsync(installation, clients, token) : Task.CompletedTask;
        var publish = options.ShowLobbyModList && tagged && manifest.PublishLobbyMods &&
            BuildPayload(manifest.Mods) is { } payload && FindSteamLibrary(installation) is { } library
            ? PublishAsync(library, payload, token) : Task.CompletedTask;
        await Task.WhenAll(lookup, publish).ConfigureAwait(false);
    }

    private static async Task PublishAsync(string library, string payload, CancellationToken token)
    {
        SteamLobbyClient? client = null;
        try
        {
            using var timer = new PeriodicTimer(RefreshInterval);
            do
            {
                token.ThrowIfCancellationRequested();
                client ??= SteamLobbyClient.Open(library);
                client?.Publish(payload);
            } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        finally { client?.Dispose(); }
    }

    internal static string? ReadAppliedPayload(SteamInstallation installation, ModDeployment deployment,
        CancellationToken cancellationToken = default)
    {
        var (manifest, tagged) = ReadAppliedManifest(installation, deployment, cancellationToken);
        return tagged && manifest is { PublishLobbyMods: true } ? BuildPayload(manifest.Mods) : null;
    }

    private static (BundleManifest? Manifest, bool Tagged) ReadAppliedManifest(SteamInstallation installation,
        ModDeployment deployment, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (deployment.GetAppliedLobbyTag(installation) is not bool tagged) return default;
        using var archive = ModArchive.Open(Path.Combine(installation.PackageDirectory, DrgPackageBuilder.OutputFileName), cancellationToken);
        if (!DrgLobbyStartupPatch.IsInstalled(archive)) return default;
        var manifest = JsonSerializer.Deserialize(archive.Read(DrgPackageBuilder.ManifestPath), BundleJsonContext.Default.BundleManifest);
        return (manifest, tagged);
    }

    internal static string? BuildPayload(IEnumerable<BundleMod> mods) =>
        EncodePayload(mods.Where(mod => mod.ModIoId is > 0).DistinctBy(mod => mod.ModIoId)
            .Select(mod => new SteamModListEntry(mod.ModIoId!.Value.ToString(CultureInfo.InvariantCulture),
                mod.Version ?? "", InformationalCategory)));

    internal static string? IncludeNativePak(string payload, string existing)
    {
        // With built-in modding enabled, DRG advertises our entire PAK as one local file.
        // Keep its exact record and joining policy. Never replace another manager's list.
        try
        {
            if (JsonSerializer.Deserialize(existing, SteamModListJsonContext.Default.SteamModListEntryArray)
                is not [{ Id: "mods_P;h", Category: 2, Version: "EUGCDownloadVersion::Optional" }]) return null;
            var entries = JsonSerializer.Deserialize(payload, SteamModListJsonContext.Default.SteamModListEntryArray);
            return entries is null ? null : EncodePayload(entries, existing.Trim()[1..^1]);
        }
        catch (JsonException) { return null; }
    }

    private static string? EncodePayload(IEnumerable<SteamModListEntry> entries, string? nativeRecord = null)
    {
        using var buffer = new MemoryStream();
        buffer.WriteByte((byte)'[');
        var suffix = nativeRecord is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes("," + nativeRecord);
        foreach (var entry in entries)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(entry, SteamModListJsonContext.Default.SteamModListEntry);
            // Leave room for the closing bracket and Steam's terminating NUL.
            if (buffer.Length + bytes.Length + suffix.Length + 3 > SteamValueLimit) continue;
            if (buffer.Length > 1) buffer.WriteByte((byte)',');
            buffer.Write(bytes);
        }

        if (buffer.Length == 1) return null;
        buffer.Write(suffix);
        buffer.WriteByte((byte)']');
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    internal static string? FindSteamLibrary(SteamInstallation installation)
    {
        var root = new DirectoryInfo(installation.PackageDirectory).Parent?.Parent?.Parent;
        if (root is null) return null;
        var steamworks = Path.Combine(root.FullName, "Engine", "Binaries", "ThirdParty", "Steamworks");
        if (!Directory.Exists(steamworks)) return null;

        return Directory.EnumerateDirectories(steamworks, "Steamv*")
            .OrderByDescending(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
            .Select(path => Path.Combine(path, "Win64", "steam_api64.dll"))
            .FirstOrDefault(File.Exists);
    }
}

internal sealed record SteamModListEntry(
    [property: JsonPropertyName("name")] string Id,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("category")] int Category);

[JsonSerializable(typeof(SteamModListEntry))]
[JsonSerializable(typeof(SteamModListEntry[]))]
internal sealed partial class SteamModListJsonContext : JsonSerializerContext;
