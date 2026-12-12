using CUE4Parse.UE4.AssetRegistry;
using CUE4Parse.UE4.Pak;
using CUE4Parse.UE4.Pak.Objects;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.Versions;
using Molly.Unreal.Blueprints;
using UAssetAPI;

namespace Molly.Unreal.Drg;

public sealed record DrgModEntry(string ArchivePath, string Name, string? Version, string SourceLabel,
    long? ModIoId, Func<DrgThumbnail?> ReadThumbnail);

public sealed record DrgThumbnail(string FileName, byte[] Image);

public sealed record DrgBundleResult(int FileCount, int BlueprintInitializerCount, IReadOnlyList<string> Warnings)
{
    public Guid? LookupSession { get; init; }
}

public sealed class DrgBundleWriter
{
    public string? LobbyPrefix { get; init; }
    public bool LookupLobbyMods { get; init; }
    public Guid? LookupSession { get; init; }
    public required string ManifestPath { get; init; }
    public required Func<bool, byte[]> SerializeManifest { get; init; }

    private const string RegistryPath = "FSD/AssetRegistry.bin";
    private const string PlayerController = "FSD/Content/Game/BP_PlayerControllerBase";
    private const string PlayerControllerHeader = PlayerController + CookedPackage.AssetExtension;
    private const string PlayerControllerExports = PlayerController + CookedPackage.ExportsExtension;

    public DrgBundleResult Build(string stockPakPath, string profileName, IReadOnlyList<DrgModEntry> mods,
        string outputPath, CancellationToken cancellationToken = default)
    {
        using var stock = ModArchive.Open(stockPakPath, cancellationToken);
        var stockPaths = IndexStockPaths(stock.Paths);
        var archives = new List<ModArchive>();
        var warnings = new List<string>();
        try
        {
            var files = new Dictionary<string, ModArchive>(StringComparer.OrdinalIgnoreCase);
            var claimedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var mod in mods)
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

            return WriteBundle(stock, files, profileName, mods, outputPath, warnings, cancellationToken);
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

    private DrgBundleResult WriteBundle(ModArchive stock, Dictionary<string, ModArchive> files,
        string profileName, IReadOnlyList<DrgModEntry> mods, string outputPath,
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

        (byte[] Header, byte[] Exports)? lobbyName = LobbyPrefix is null ? null : PatchLobbyName(stock, files, LobbyPrefix);
        var tooltip = TryBuildTooltip(stock, files, mods, warnings, out var lookupSession);
        var profileScreen = TryBuildProfileScreen(stock, files, profileName, mods, warnings);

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

                if (lobbyName is { } patchedName)
                {
                    writer.WriteFile(DrgLobbyNamePatch.HeaderPath, patchedName.Header);
                    writer.WriteFile(DrgLobbyNamePatch.ExportsPath, patchedName.Exports);
                    expectedPaths.Add(DrgLobbyNamePatch.HeaderPath);
                    expectedPaths.Add(DrgLobbyNamePatch.ExportsPath);
                }
                writer.WriteFile(RegistryPath, registry.Build());
                writer.WriteFile(ManifestPath, SerializeManifest(LookupLobbyMods && tooltip is not null));
                writer.WriteIndex();
            }

            cancellationToken.ThrowIfCancellationRequested();
            Verify(temporaryPath, expectedPaths);
            File.Move(temporaryPath, outputPath, overwrite: false);
            return new DrgBundleResult(expectedPaths.Count, initializers.Count, warnings) { LookupSession = lookupSession };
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

    private static (byte[] Header, byte[] Exports) PatchLobbyName(ModArchive stock, Dictionary<string, ModArchive> files, string prefix)
    {
        var nameHeader = files.GetValueOrDefault(DrgLobbyNamePatch.HeaderPath, stock);
        var nameExports = files.GetValueOrDefault(DrgLobbyNamePatch.ExportsPath, stock);
        if (!ReferenceEquals(nameHeader, nameExports))
            throw new InvalidDataException("A mod replaces only part of DRG’s server-name editor.");

        var lobbyName = DrgLobbyNamePatch.Apply(nameHeader.Read(DrgLobbyNamePatch.HeaderPath),
            nameExports.Read(DrgLobbyNamePatch.ExportsPath), prefix);
        files.Remove(DrgLobbyNamePatch.HeaderPath);
        files.Remove(DrgLobbyNamePatch.ExportsPath);
        return lobbyName;
    }

    private (byte[] Header, byte[] Exports)? TryBuildTooltip(ModArchive stock,
        Dictionary<string, ModArchive> files, IReadOnlyList<DrgModEntry> mods, List<string> warnings,
        out Guid? lookupSession)
    {
        lookupSession = null;
        if (files.ContainsKey(DrgLobbyTooltipPatch.HeaderPath) || files.ContainsKey(DrgLobbyTooltipPatch.ExportsPath))
        {
            warnings.Add("A selected mod replaces the lobby tooltip, so Molly kept that mod’s tooltip.");
            return null;
        }

        if (LookupLobbyMods && LookupSession is { } session)
        {
            try
            {
                var patched = DrgLobbyTooltipPatch.Apply(stock, mods, session);
                lookupSession = session;
                return patched;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
            {
                warnings.Add("Live lobby titles are unavailable. Molly will use known profile titles.");
            }
        }

        try { return DrgLobbyTooltipPatch.Apply(stock, LookupLobbyMods ? mods : []); }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            warnings.Add("Lobby tooltips are unavailable for this version of DRG.");
            return null;
        }
    }

    private static IReadOnlyDictionary<string, byte[]>? TryBuildProfileScreen(ModArchive stock,
        Dictionary<string, ModArchive> files, string profileName, IReadOnlyList<DrgModEntry> mods, List<string> warnings)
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

    private bool IsEligible(string path) =>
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
