using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Molly.Core.Integration;

namespace Molly.Core.Steam;

public static class SteamModListReporter
{
    private const int SteamValueLimit = 8192;
    // DRG displays nonzero categories in the tooltip. Only 1 and 2 trigger its
    // approved/sandbox joining workflow. A Molly entry is informational.
    private const int InformationalCategory = 3;
    private static readonly SemaphoreSlim SteamContext = new(1, 1);
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);

    public static async Task WatchAsync(SteamInstallation installation, ModDeployment deployment, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
        await SteamContext.WaitAsync(cancellationToken).ConfigureAwait(false);
        SteamLobbyClient? client = null;
        try
        {
            if (FindSteamLibrary(installation) is not { } library ||
                !installation.IsRunning() ||
                ReadAppliedReport(installation, deployment, cancellationToken) is not { } report)
                return;

            using var timer = new PeriodicTimer(RefreshInterval);
            do
            {
                if (!installation.IsRunning()) return;
                cancellationToken.ThrowIfCancellationRequested();
                client ??= SteamLobbyClient.Open(library);
                client?.Publish(report.Payload, report.RequiresModdedTag);
            } while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or
            EntryPointNotFoundException or DllNotFoundException or BadImageFormatException or InvalidOperationException or Win32Exception)
        {
            Debug.WriteLine($"Steam lobby mod report stopped ({exception.GetType().Name}).");
        }
        finally
        {
            try { client?.Dispose(); }
            finally { SteamContext.Release(); }
        }
    }

    internal static AppliedSteamModReport? ReadAppliedReport(SteamInstallation installation, ModDeployment deployment,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (deployment.GetAppliedLobbyTag(installation) is not bool requiresModdedTag) return null;

        using var archive = ModArchive.Open(Path.Combine(installation.PackageDirectory, DrgPackageBuilder.OutputFileName), cancellationToken);
        var manifest = JsonSerializer.Deserialize(archive.Read(DrgPackageBuilder.ManifestPath), BundleJsonContext.Default.BundleManifest);
        return manifest is not null && BuildPayload(manifest.Mods) is { } payload
            ? new AppliedSteamModReport(payload, requiresModdedTag) : null;
    }

    internal static string? BuildPayload(IEnumerable<BundleMod> mods)
    {
        using var buffer = new MemoryStream();
        buffer.WriteByte((byte)'[');
        foreach (var mod in mods.Where(mod => mod.ModIoId is > 0).DistinctBy(mod => mod.ModIoId))
        {
            var entry = new SteamModListEntry(mod.ModIoId!.Value.ToString(CultureInfo.InvariantCulture),
                mod.Version ?? "", InformationalCategory);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(entry, SteamModListJsonContext.Default.SteamModListEntry);
            // Leave room for the closing bracket and Steam's terminating NUL.
            if (buffer.Length + bytes.Length + 3 > SteamValueLimit) continue;
            if (buffer.Length > 1) buffer.WriteByte((byte)',');
            buffer.Write(bytes);
        }

        if (buffer.Length == 1) return null;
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

internal sealed record AppliedSteamModReport(string Payload, bool RequiresModdedTag);

internal sealed record SteamModListEntry(
    [property: JsonPropertyName("name")] string Id,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("category")] int Category);

[JsonSerializable(typeof(SteamModListEntry))]
[JsonSerializable(typeof(SteamModListEntry[]))]
internal sealed partial class SteamModListJsonContext : JsonSerializerContext;
