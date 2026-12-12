using System.Text.Json;
using System.Text.Json.Serialization;
using Molly.Core.ModIo;
using Molly.Core.Profiles;
using Molly.Core.Steam;
using Molly.Unreal.Drg;

namespace Molly.Core.Integration;

public sealed class DrgPackageBuilder
{
    public bool ShowLobbyModList { get; init; }
    public bool LookupLobbyMods { get; init; }
    public Guid? LookupSession { get; init; }

    public const string OutputFileName = "mods_P.pak";
    internal const string ManifestPath = "Molly/Manifest.json";

    public PackageBuildResult Build(string stockPakPath, ModProfile profile, string outputPath,
        CancellationToken cancellationToken = default)
    {
        profile.EnsureEnabledDependencies();
        var enabled = profile.Mods.Where(mod => mod.Enabled).ToArray();
        if (enabled.Length == 0)
            throw new InvalidOperationException("Enable at least one mod before applying the profile.");

        bool verifiedOnly = enabled.All(mod => mod is
        {
            ModIoId: > 0, ModIoFileId: > 0, ApprovalCategory: ModIoApprovalCategory.Verified
        });
        var entries = enabled.Select(mod => new BundleMod(mod.Name, mod.Version, mod.ModIoId)).ToArray();
        bool publish = ShowLobbyModList && !verifiedOnly && entries.Any(mod => mod.ModIoId is > 0);
        var writer = new DrgBundleWriter
        {
            LobbyPrefix = verifiedOnly ? null : DrgLobbyName.Prefix,
            LookupLobbyMods = LookupLobbyMods,
            LookupSession = LookupSession,
            ManifestPath = ManifestPath,
            SerializeManifest = lookup => JsonSerializer.SerializeToUtf8Bytes(
                new BundleManifest(profile.Name, entries, lookup, publish), BundleJsonContext.Default.BundleManifest)
        };
        var result = writer.Build(stockPakPath, profile.Name, enabled.Select(ToEntry).ToArray(), outputPath, cancellationToken);
        return new PackageBuildResult(enabled.Length, result.FileCount, result.BlueprintInitializerCount, result.Warnings)
        {
            VerifiedOnly = verifiedOnly,
            LookupSession = result.LookupSession
        };
    }

    private static DrgModEntry ToEntry(ProfileMod mod) =>
        new(mod.ArchivePath, mod.Name, mod.Version, mod.SourceLabel, mod.ModIoId, () =>
        {
            if (mod.ModIoId is null || ModIoThumbnail.ReadCached(mod.ArchivePath) is not { } image)
                return null;

            return new DrgThumbnail($"{mod.Id:N}{ModIoThumbnail.ImageExtension(image)}", image);
        });
}

public sealed record PackageBuildResult(int ModCount, int FileCount, int BlueprintInitializerCount, IReadOnlyList<string> Warnings)
{
    public bool VerifiedOnly { get; init; }
    public Guid? LookupSession { get; init; }
}

internal sealed record BundleManifest(string Profile, BundleMod[] Mods, bool LookupLobbyMods = false, bool PublishLobbyMods = true);
internal sealed record BundleMod(string Name, string? Version, long? ModIoId);

[JsonSerializable(typeof(BundleManifest))]
internal sealed partial class BundleJsonContext : JsonSerializerContext;
