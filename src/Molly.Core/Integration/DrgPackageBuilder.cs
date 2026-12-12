using System.Text.Json;
using System.Text.Json.Serialization;
using CUE4Parse.UE4.AssetRegistry;
using CUE4Parse.UE4.Pak;
using CUE4Parse.UE4.Pak.Objects;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.Versions;
using Molly.Core.ModIo;
using Molly.Core.Profiles;
using UAssetAPI;

namespace Molly.Core.Integration;

public sealed class DrgPackageBuilder
{
    public bool ShowLobbyModList { get; init; }
    public IReadOnlyDictionary<long, string>? LobbyModNames { get; init; }

    public const string OutputFileName = "mods_P.pak";
    internal const string ManifestPath = "Molly/Manifest.json";
    private const string RegistryPath = "FSD/AssetRegistry.bin";
    private const string PlayerController = "FSD/Content/Game/BP_PlayerControllerBase";
    private const string PlayerControllerHeader = PlayerController + CookedPackage.AssetExtension;
    private const string PlayerControllerExports = PlayerController + CookedPackage.ExportsExtension;

    public PackageBuildResult Build(string stockPakPath, ModProfile profile, string outputPath,
        CancellationToken cancellationToken = default)
    {
        profile.EnsureEnabledDependencies();
        var enabledMods = profile.Mods.Where(mod => mod.Enabled).ToArray();
        if (enabledMods.Length == 0)
        {
            throw new InvalidOperationException("Enable at least one mod before applying the profile.");
        }

        using var stock = ModArchive.Open(stockPakPath, cancellationToken);
        var stockPaths = IndexStockPaths(stock.Paths);
        var archives = new List<ModArchive>();
        var warnings = new List<string>();
        try
        {
            var files = new Dictionary<string, ModArchive>(StringComparer.OrdinalIgnoreCase);
            var claimedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var mod in enabledMods)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var archive = ModArchive.Open(mod.ArchivePath, cancellationToken);
                archives.Add(archive);

                foreach (var group in archive.Paths.Where(IsEligible).GroupBy(PackageKey, StringComparer.OrdinalIgnoreCase))
                {
                    if (!claimedPackages.Add(group.Key))
                    {
                        if (warnings.Count < 20)
                        {
                            warnings.Add($"Higher priority wins for {group.Key}.");
                        }

                        continue;
                    }

                    foreach (var member in group)
                    {
                        files.Add(MatchStockPath(member, stockPaths), archive);
                    }
                }
            }

            return WriteBundle(stock, files, profile.Name, enabledMods, outputPath, warnings, cancellationToken);
        }
        finally
        {
            foreach (var archive in archives)
            {
                archive.Dispose();
            }
        }
    }

    private static Dictionary<string, string> IndexStockPaths(IEnumerable<string> paths)
    {
        var stockPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            stockPaths.Add(path, path);
            for (var slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
            {
                // Keep the slash to distinguish directory prefixes from file entries.
                var directory = path[..(slash + 1)];
                if (!stockPaths.TryAdd(directory, directory)) break;
            }
        }

        return stockPaths;
    }

    private static string MatchStockPath(string path, Dictionary<string, string> stockPaths)
    {
        if (stockPaths.TryGetValue(path, out var existing)) return existing;

        for (var slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
        {
            var prefixLength = slash + 1;
            if (stockPaths.TryGetValue(path[..prefixLength], out var directory))
                return string.Concat(directory, path.AsSpan(prefixLength));
        }

        return path;
    }

    private PackageBuildResult WriteBundle(ModArchive stock, Dictionary<string, ModArchive> files,
        string profileName, ProfileMod[] mods, string outputPath,
        List<string> warnings, CancellationToken cancellationToken)
    {
        var registry = DrgAssetRegistry.Open(stock.Read(RegistryPath));
        var initializers = IndexNewPackages(stock, files, registry, warnings, cancellationToken);

        (byte[] Header, byte[] Exports)? controller = initializers.Count == 0
            ? null
            : PatchController(stock, files, initializers);
        if (files.Count == 0 && controller is null)
        {
            throw new InvalidDataException("The selected archives contain no DRG mod files.");
        }

        bool verifiedOnly = mods.All(mod => mod is
            { ModIoId: > 0, ModIoFileId: > 0, ApprovalCategory: ModIoApprovalCategory.Verified });
        (byte[] Header, byte[] Exports)? lobbyName = verifiedOnly ? null : PatchLobbyName(stock, files);
        var lobbyStartup = ShowLobbyModList && !verifiedOnly && mods.Any(mod => mod.ModIoId is > 0)
            ? TryBuildLobbyStartup(stock, files, warnings) : null;
        var profileScreen = TryBuildProfileScreen(stock, files, profileName, mods, warnings);
        var tooltip = TryBuildTooltip(stock, files, mods, warnings);

        var expectedPaths = new HashSet<string>(files.Keys, StringComparer.OrdinalIgnoreCase)
        {
            RegistryPath, ManifestPath
        };
        var outputDirectory = Path.GetDirectoryName(Path.GetFullPath(outputPath))!;
        Directory.CreateDirectory(outputDirectory);
        var temporaryPath = Path.Combine(outputDirectory, $".molly-build-{Guid.NewGuid():N}.pak");
        try
        {
            using (var stream = File.Create(temporaryPath))
            using (var builder = NativePakSupport.CreateBuilder().Compression([PakCompression.Zlib]))
            using (var writer = builder.Writer(stream, PakVersion.V11))
            {
                foreach (var (path, archive) in files.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WriteFile(path, archive.Read(path));
                }

                if (controller is { } patchedController)
                {
                    writer.WriteFile(PlayerControllerHeader, patchedController.Header);
                    writer.WriteFile(PlayerControllerExports, patchedController.Exports);
                    expectedPaths.Add(PlayerControllerHeader);
                    expectedPaths.Add(PlayerControllerExports);
                }

                if (profileScreen is { } screen)
                {
                    foreach (var (path, data) in screen)
                    {
                        if (expectedPaths.Add(path))
                        {
                            writer.WriteFile(path, data);
                        }
                    }
                }

                if (tooltip is { } entry)
                {
                    writer.WriteFile(DrgLobbyTooltipPatch.HeaderPath, entry.Header);
                    writer.WriteFile(DrgLobbyTooltipPatch.ExportsPath, entry.Exports);
                    expectedPaths.Add(DrgLobbyTooltipPatch.HeaderPath);
                    expectedPaths.Add(DrgLobbyTooltipPatch.ExportsPath);
                }

                if (lobbyStartup is { } startup)
                {
                    writer.WriteFile(DrgLobbyStartupPatch.HeaderPath, startup.Header);
                    writer.WriteFile(DrgLobbyStartupPatch.ExportsPath, startup.Exports);
                    expectedPaths.Add(DrgLobbyStartupPatch.HeaderPath);
                    expectedPaths.Add(DrgLobbyStartupPatch.ExportsPath);
                }

                if (lobbyName is { } patchedName)
                {
                    writer.WriteFile(DrgLobbyNamePatch.HeaderPath, patchedName.Header);
                    writer.WriteFile(DrgLobbyNamePatch.ExportsPath, patchedName.Exports);
                    expectedPaths.Add(DrgLobbyNamePatch.HeaderPath);
                    expectedPaths.Add(DrgLobbyNamePatch.ExportsPath);
                }
                writer.WriteFile(RegistryPath, registry.Build());
                var manifest = new BundleManifest(profileName, mods.Select(mod => new BundleMod(mod.Name, mod.Version, mod.ModIoId)).ToArray());
                writer.WriteFile(ManifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, BundleJsonContext.Default.BundleManifest));
                writer.WriteIndex();
            }

            cancellationToken.ThrowIfCancellationRequested();
            Verify(temporaryPath, expectedPaths);
            File.Move(temporaryPath, outputPath, overwrite: false);
            return new PackageBuildResult(mods.Length, expectedPaths.Count, initializers.Count, warnings)
            {
                VerifiedOnly = verifiedOnly
            };
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    private static List<BlueprintInitializer> IndexNewPackages(ModArchive stock, Dictionary<string, ModArchive> files,
        DrgAssetRegistry registry, List<string> warnings, CancellationToken cancellationToken)
    {
        var initializers = new List<BlueprintInitializer>();
        foreach (var (path, archive) in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsAssetHeader(path) || stock.Contains(path))
            {
                continue;
            }

            var exportPath = Path.ChangeExtension(path, CookedPackage.ExportsExtension);
            var isInitializer = IsBlueprintInitializer(path);
            UAsset asset;
            try
            {
                asset = CookedPackage.Read(archive.Read(path), archive.Contains(exportPath) ? archive.Read(exportPath) : null);
            }
            catch (Exception ex) when (!isInitializer && ex is not OutOfMemoryException and not OperationCanceledException)
            {
                if (warnings.Count < 20)
                {
                    warnings.Add($"Could not index {path} ({ex.GetType().Name}).");
                }

                continue;
            }

            registry.AddPackage(path, asset);
            if (isInitializer)
            {
                initializers.Add(BlueprintInitializer.FromAsset(path, asset));
            }
        }

        return initializers;
    }

    private static bool IsBlueprintInitializer(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        return name.Equals("InitSpaceRig", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("InitCave", StringComparison.OrdinalIgnoreCase);
    }

    private static (byte[] Header, byte[] Exports) PatchController(ModArchive stock,
        Dictionary<string, ModArchive> files, IReadOnlyList<BlueprintInitializer> initializers)
    {
        var headerSource = files.GetValueOrDefault(PlayerControllerHeader, stock);
        var exportsSource = files.GetValueOrDefault(PlayerControllerExports, stock);
        if (!ReferenceEquals(headerSource, exportsSource))
        {
            throw new InvalidDataException("A mod replaces only part of the player controller. Its Blueprint files must come from the same package.");
        }

        var controller = BlueprintStartupPatch.Apply(headerSource.Read(PlayerControllerHeader),
            exportsSource.Read(PlayerControllerExports), initializers);
        files.Remove(PlayerControllerHeader);
        files.Remove(PlayerControllerExports);
        return controller;
    }

    private static (byte[] Header, byte[] Exports) PatchLobbyName(ModArchive stock, Dictionary<string, ModArchive> files)
    {
        var nameHeader = files.GetValueOrDefault(DrgLobbyNamePatch.HeaderPath, stock);
        var nameExports = files.GetValueOrDefault(DrgLobbyNamePatch.ExportsPath, stock);
        if (!ReferenceEquals(nameHeader, nameExports))
            throw new InvalidDataException("A mod replaces only part of DRG’s server-name editor.");

        var lobbyName = DrgLobbyNamePatch.Apply(nameHeader.Read(DrgLobbyNamePatch.HeaderPath),
            nameExports.Read(DrgLobbyNamePatch.ExportsPath));
        files.Remove(DrgLobbyNamePatch.HeaderPath);
        files.Remove(DrgLobbyNamePatch.ExportsPath);
        return lobbyName;
    }

    private (byte[] Header, byte[] Exports)? TryBuildTooltip(ModArchive stock,
        Dictionary<string, ModArchive> files, ProfileMod[] mods, List<string> warnings)
    {
        if (files.ContainsKey(DrgLobbyTooltipPatch.HeaderPath) || files.ContainsKey(DrgLobbyTooltipPatch.ExportsPath))
        {
            warnings.Add("A selected mod replaces the lobby tooltip, so Molly kept that mod’s tooltip.");
            return null;
        }

        var names = new Dictionary<long, string>();
        foreach (var mod in mods)
            if (mod.ModIoId is > 0) names.TryAdd(mod.ModIoId.Value, mod.Name);
        if (LobbyModNames is not null)
            foreach (var pair in LobbyModNames) names.TryAdd(pair.Key, pair.Value);
        try { return DrgLobbyTooltipPatch.Apply(stock, names); }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            warnings.Add("Offline lobby mod names are unavailable for this version of DRG.");
            return null;
        }
    }

    private static (byte[] Header, byte[] Exports)? TryBuildLobbyStartup(ModArchive stock,
        Dictionary<string, ModArchive> files, List<string> warnings)
    {
        if (files.ContainsKey(DrgLobbyStartupPatch.HeaderPath) || files.ContainsKey(DrgLobbyStartupPatch.ExportsPath))
        {
            warnings.Insert(0, "A mod replaces DRG’s game instance, so Molly skipped Steam lobby reporting.");
            return null;
        }

        try { return DrgLobbyStartupPatch.Apply(stock); }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            warnings.Insert(0, "Steam lobby reporting is unavailable for this version of DRG.");
            return null;
        }
    }

    private static IReadOnlyDictionary<string, byte[]>? TryBuildProfileScreen(ModArchive stock,
        Dictionary<string, ModArchive> files, string profileName, ProfileMod[] mods, List<string> warnings)
    {
        if (DrgProfileScreen.Paths.Any(files.ContainsKey))
        {
            warnings.Insert(0, "A selected mod replaces the Modding tab, so Molly kept that mod’s screen.");
            return null;
        }

        try
        {
            return DrgProfileScreen.Build(stock, profileName, mods);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            warnings.Insert(0, "Molly’s profile screen is unavailable for this version of DRG’s Modding tab.");
            return null;
        }
    }

    private static void Verify(string path, HashSet<string> expectedPaths)
    {
        var version = new VersionContainer(EGame.GAME_UE4_27);
        using var verifier = new PakFileReader(path, version);
        verifier.Mount(StringComparer.OrdinalIgnoreCase);
        if (!expectedPaths.SetEquals(verifier.Files.Keys.Select(key => key.TrimStart('/'))))
        {
            throw new InvalidDataException("The generated PAK did not contain the expected file index.");
        }

        var registryFile = verifier.Files.Single(entry => entry.Key.TrimStart('/').Equals(RegistryPath, StringComparison.OrdinalIgnoreCase));
        if (registryFile.Value is not FPakEntry pakEntry)
        {
            throw new InvalidDataException("The generated PAK is missing its Asset Registry.");
        }

        using var registryBytes = new FByteArchive(RegistryPath, verifier.Extract(pakEntry), version);
        var registry = new FAssetRegistryState(registryBytes);
        if (registry.PreallocatedAssetDataBuffers.Length == 0)
        {
            throw new InvalidDataException("The generated Asset Registry contains no records.");
        }
    }

    private static bool IsEligible(string path) =>
        !Path.GetFileName(path).Equals("AssetRegistry.bin", StringComparison.OrdinalIgnoreCase) &&
        !path.EndsWith(".ushaderbytecode", StringComparison.OrdinalIgnoreCase) &&
        !path.Equals(ManifestPath, StringComparison.OrdinalIgnoreCase);

    private static bool IsAssetHeader(string path) => Path.GetExtension(path).ToLowerInvariant() is
        CookedPackage.AssetExtension or ".umap";

    private static string PackageKey(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        CookedPackage.AssetExtension or ".umap" or CookedPackage.ExportsExtension or ".ubulk" or ".uptnl" => Path.ChangeExtension(path, null),
        _ => path
    };
}

public sealed record PackageBuildResult(int ModCount, int FileCount, int BlueprintInitializerCount, IReadOnlyList<string> Warnings)
{
    public bool VerifiedOnly { get; init; }
}

internal sealed record BundleManifest(string Profile, BundleMod[] Mods);
internal sealed record BundleMod(string Name, string? Version, long? ModIoId);

[JsonSerializable(typeof(BundleManifest))]
internal sealed partial class BundleJsonContext : JsonSerializerContext;
