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
    public const string OutputFileName = "mods_P.pak";
    internal const string ManifestPath = "Molly/Manifest.json";
    private const string RegistryPath = "FSD/AssetRegistry.bin";
    private const string PlayerController = "FSD/Content/Game/BP_PlayerControllerBase";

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
        var stockPaths = stock.Paths.ToDictionary(path => path, StringComparer.OrdinalIgnoreCase);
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
                        files.Add(stockPaths.GetValueOrDefault(member, member), archive);
                    }
                }
            }

            return WriteBundle(stock, stockPaths, files, profile.Name, enabledMods, outputPath, warnings, cancellationToken);
        }
        finally
        {
            foreach (var archive in archives)
            {
                archive.Dispose();
            }
        }
    }

    private static PackageBuildResult WriteBundle(ModArchive stock, Dictionary<string, string> stockPaths,
        Dictionary<string, ModArchive> files, string profileName, ProfileMod[] mods, string outputPath,
        List<string> warnings, CancellationToken cancellationToken)
    {
        var registry = DrgAssetRegistry.Open(stock.Read(RegistryPath));
        var initializers = new List<BlueprintInitializer>();
        foreach (var (path, archive) in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsAssetHeader(path) || stockPaths.ContainsKey(path))
            {
                continue;
            }

            var exportPath = Path.ChangeExtension(path, ".uexp");
            var basename = Path.GetFileNameWithoutExtension(path);
            var isInitializer = basename.Equals("InitSpaceRig", StringComparison.OrdinalIgnoreCase) ||
                basename.Equals("InitCave", StringComparison.OrdinalIgnoreCase);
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

        byte[]? patchedHeader = null;
        byte[]? patchedExports = null;
        if (initializers.Count != 0)
        {
            var headerPath = PlayerController + ".uasset";
            var exportsPath = PlayerController + ".uexp";
            var headerSource = files.GetValueOrDefault(headerPath, stock);
            var exportsSource = files.GetValueOrDefault(exportsPath, stock);
            if (!ReferenceEquals(headerSource, exportsSource))
            {
                throw new InvalidDataException("A mod replaces only part of the player controller. Its Blueprint files must come from the same package.");
            }

            (patchedHeader, patchedExports) = BlueprintStartupPatch.Apply(headerSource.Read(headerPath),
                exportsSource.Read(exportsPath), initializers);
            files.Remove(headerPath);
            files.Remove(exportsPath);
        }

        if (files.Count == 0 && patchedHeader is null)
        {
            throw new InvalidDataException("The selected archives contain no DRG mod files.");
        }

        bool verifiedOnly = mods.All(mod => mod is
            { ModIoId: > 0, ModIoFileId: > 0, ApprovalCategory: ModIoApprovalCategory.Verified });
        (byte[] Header, byte[] Exports)? lobbyName = null;
        if (!verifiedOnly)
        {
            var nameHeader = files.GetValueOrDefault(DrgLobbyNamePatch.HeaderPath, stock);
            var nameExports = files.GetValueOrDefault(DrgLobbyNamePatch.ExportsPath, stock);
            if (!ReferenceEquals(nameHeader, nameExports))
                throw new InvalidDataException("A mod replaces only part of DRG’s server-name editor.");
            lobbyName = DrgLobbyNamePatch.Apply(nameHeader.Read(DrgLobbyNamePatch.HeaderPath), nameExports.Read(DrgLobbyNamePatch.ExportsPath));
            files.Remove(DrgLobbyNamePatch.HeaderPath);
            files.Remove(DrgLobbyNamePatch.ExportsPath);
        }

        IReadOnlyDictionary<string, byte[]>? profileScreen = null;
        if (DrgProfileScreen.Paths.Any(files.ContainsKey))
        {
            warnings.Insert(0, "A selected mod replaces the Modding tab, so Molly kept that mod’s screen.");
        }
        else
        {
            try
            {
                profileScreen = DrgProfileScreen.Build(stock, profileName, mods);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
            {
                warnings.Insert(0, "Molly’s profile screen is unavailable for this version of DRG’s Modding tab.");
            }
        }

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

                if (patchedHeader is not null && patchedExports is not null)
                {
                    writer.WriteFile(PlayerController + ".uasset", patchedHeader);
                    writer.WriteFile(PlayerController + ".uexp", patchedExports);
                    expectedPaths.Add(PlayerController + ".uasset");
                    expectedPaths.Add(PlayerController + ".uexp");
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

    private static bool IsAssetHeader(string path) => Path.GetExtension(path).ToLowerInvariant() is ".uasset" or ".umap";

    private static string PackageKey(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".uasset" or ".umap" or ".uexp" or ".ubulk" or ".uptnl" => Path.ChangeExtension(path, null),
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
