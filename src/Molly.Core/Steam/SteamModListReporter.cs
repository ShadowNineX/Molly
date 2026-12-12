using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Molly.Core.Integration;
using Molly.Unreal;

namespace Molly.Core.Steam;

// Payload and inspection helpers shared by Molly's manager and NativeAOT runtime.
// The runtime owns all work that must continue after the manager closes.
public static class SteamModListReporter
{
    private const int SteamValueLimit = 8192;
    private const int InformationalCategory = 3;

    internal static string? ReadAppliedPayload(SteamInstallation installation, ModDeployment deployment,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (deployment.GetAppliedLobbyTag(installation) is not true) return null;
        using var archive = ModArchive.Open(Path.Combine(installation.PackageDirectory, DrgPackageBuilder.OutputFileName), cancellationToken);
        var manifest = JsonSerializer.Deserialize(archive.Read(DrgPackageBuilder.ManifestPath), BundleJsonContext.Default.BundleManifest);
        return manifest is { PublishLobbyMods: true } ? BuildPayload(manifest.Mods) : null;
    }

    internal static string? BuildPayload(IEnumerable<BundleMod> mods) =>
        EncodePayload(mods.Where(mod => mod.ModIoId is > 0).DistinctBy(mod => mod.ModIoId)
            .Select(mod => new SteamModListEntry(mod.ModIoId!.Value.ToString(CultureInfo.InvariantCulture),
                mod.Version ?? "", InformationalCategory)));

    internal static string? BuildPayload(IEnumerable<(long Id, string? Version)> mods) =>
        EncodePayload(mods.Where(mod => mod.Id > 0).DistinctBy(mod => mod.Id)
            .Select(mod => new SteamModListEntry(mod.Id.ToString(CultureInfo.InvariantCulture),
                mod.Version ?? "", InformationalCategory)));

    internal static string? IncludeNativePak(string payload, string existing)
    {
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
