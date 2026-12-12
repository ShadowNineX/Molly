using Molly.Unreal.Drg;
using UAssetAPI;

namespace Molly.Unreal.Tests.Drg;

public sealed class DrgBundleWriterTests : IDisposable
{
    private const string Registry = "FSD/AssetRegistry.bin";
    private const string Marker = "FSD/Content/Fixture/Marker.bin";
    private const string Manifest = "Molly/Manifest.json";
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("molly-bundle-tests-");

    [Fact]
    public void BundlePreservesStockSpellingAndPriorityAndReportsUnavailableLookup()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var registry = FixtureRegistry();
        var stock = Pak("stock", (Registry, registry), (Marker, [1]));
        var first = Pak("first", (Marker.ToLowerInvariant(), [2]), (Manifest, [7]), (Registry, [8]));
        var second = Pak("second", (Marker, [3]));
        var output = Path.Combine(_work.FullName, "output.pak");
        var writer = new DrgBundleWriter
        {
            LookupLobbyMods = true,
            ManifestPath = Manifest,
            SerializeManifest = lookup => lookup ? "true"u8.ToArray() : "false"u8.ToArray()
        };

        var result = writer.Build(stock, "Test", [Mod(first), Mod(second)], output, cancellation);

        Assert.Equal(3, result.FileCount);
        Assert.Equal(0, result.BlueprintInitializerCount);
        Assert.Contains(result.Warnings, warning => warning.Contains("Higher priority", StringComparison.Ordinal));
        using var bundle = ModArchive.Open(output, cancellation);
        Assert.Equal([Registry, Marker, Manifest], bundle.Paths.Order(StringComparer.Ordinal));
        Assert.Equal(new byte[] { 2 }, bundle.Read(Marker));
        Assert.Equal(registry, bundle.Read(Registry));
        Assert.Equal("false"u8.ToArray(), bundle.Read(Manifest));
    }

    [Fact]
    public void AModThatOwnsTheTooltipDisablesTheLiveRouteAndKeepsBothPackageParts()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var stock = Pak("stock", (Registry, FixtureRegistry()));
        var mod = Pak("tooltip", (DrgLobbyTooltipPatch.HeaderPath, [1]), (DrgLobbyTooltipPatch.ExportsPath, [2]));
        var output = Path.Combine(_work.FullName, "output.pak");
        var writer = new DrgBundleWriter
        {
            LookupLobbyMods = true,
            LookupSession = Guid.NewGuid(),
            ManifestPath = Manifest,
            SerializeManifest = lookup => [lookup ? (byte)1 : (byte)0]
        };

        var result = writer.Build(stock, "Test", [Mod(mod)], output, cancellation);

        Assert.Null(result.LookupSession);
        using var bundle = ModArchive.Open(output, cancellation);
        Assert.Equal(new byte[] { 1 }, bundle.Read(DrgLobbyTooltipPatch.HeaderPath));
        Assert.Equal(new byte[] { 2 }, bundle.Read(DrgLobbyTooltipPatch.ExportsPath));
        Assert.Equal(new byte[] { 0 }, bundle.Read(Manifest));
    }

    [Fact]
    public void ManifestFailureLeavesNoPartialBundleAndPreservesPreviousOutput()
    {
        var stock = Pak("stock", (Registry, FixtureRegistry()));
        var mod = Pak("mod", (Marker, [1]));
        var output = Path.Combine(_work.FullName, "output.pak");
        File.WriteAllBytes(output, [5, 6]);
        var failure = new InvalidOperationException("Manifest failure");
        var writer = new DrgBundleWriter { ManifestPath = Manifest, SerializeManifest = _ => throw failure };

        var actual = Assert.Throws<InvalidOperationException>(() =>
            writer.Build(stock, "Test", [Mod(mod)], output, TestContext.Current.CancellationToken));

        Assert.Same(failure, actual);
        Assert.Equal(new byte[] { 5, 6 }, File.ReadAllBytes(output));
        Assert.Empty(_work.GetFiles(".molly-build-*"));
    }

    [Fact]
    public void LowerPriorityArchiveCannotSupplyPartOfAnotherModsPackage()
    {
        const string asset = "FSD/Content/Fixture/Probe";
        var token = TestContext.Current.CancellationToken;
        var stock = Pak("stock", (Registry, FixtureRegistry()), (asset + ".uasset", [0]));
        var first = Pak("first", (asset + ".uasset", [1]), (asset + ".uexp", [2]));
        var second = Pak("second", (asset.ToLowerInvariant() + ".ubulk", [3]), (Marker, [4]));
        var output = Path.Combine(_work.FullName, "output.pak");
        var writer = new DrgBundleWriter { ManifestPath = Manifest, SerializeManifest = _ => [5] };

        writer.Build(stock, "Test", [Mod(first), Mod(second)], output, token);

        using var pack = ModArchive.Open(output, token);
        Assert.Equal(new byte[] { 1 }, pack.Read(asset + ".uasset"));
        Assert.Equal(new byte[] { 2 }, pack.Read(asset + ".uexp"));
        Assert.False(pack.Contains(asset + ".ubulk"));
        Assert.Equal(new byte[] { 4 }, pack.Read(Marker));
    }

    [Theory]
    [InlineData(DrgLobbyNamePatch.HeaderPath)]
    [InlineData(DrgLobbyNamePatch.ExportsPath)]
    public void PartialServerNameOverrideCannotBeMixedWithStockData(string part)
    {
        var stock = Pak("stock", (Registry, FixtureRegistry()),
            (DrgLobbyNamePatch.HeaderPath, [1]), (DrgLobbyNamePatch.ExportsPath, [2]));
        var mod = Pak("mod", (part, [3]));
        var output = Path.Combine(_work.FullName, "output.pak");
        var writer = new DrgBundleWriter { LobbyPrefix = "[MODDED]", ManifestPath = Manifest, SerializeManifest = _ => [1] };

        var error = Assert.Throws<InvalidDataException>(() =>
            writer.Build(stock, "Test", [Mod(mod)], output, TestContext.Current.CancellationToken));

        Assert.Equal("A mod replaces only part of DRG’s server-name editor.", error.Message);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void CancellationDuringManifestCreationDiscardsTheTemporaryPak()
    {
        using var cancellation = new CancellationTokenSource();
        var stock = Pak("stock", (Registry, FixtureRegistry()));
        var mod = Pak("mod", (Marker, [1]));
        var output = Path.Combine(_work.FullName, "output.pak");
        var writer = new DrgBundleWriter
        {
            ManifestPath = Manifest,
            SerializeManifest = _ =>
            {
                cancellation.Cancel();
                return [1];
            }
        };

        var failure = Assert.Throws<OperationCanceledException>(() =>
            writer.Build(stock, "Test", [Mod(mod)], output, cancellation.Token));

        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.False(File.Exists(output));
        Assert.Empty(_work.GetFiles(".molly-build-*"));
    }

    private static DrgModEntry Mod(string path) => new(path, Path.GetFileName(path), null, "Local", null, () => null);

    private string Pak(string name, params (string Path, byte[] Data)[] entries)
    {
        var path = Path.Combine(_work.FullName, name + ".pak");
        using var stream = File.Create(path);
        using var builder = NativePakSupport.CreateBuilder();
        using var writer = builder.Writer(stream, PakVersion.V11);
        foreach (var entry in entries) writer.WriteFile(entry.Path, entry.Data);
        writer.WriteIndex();
        return path;
    }

    private static byte[] FixtureRegistry()
    {
        var registry = DrgAssetRegistry.Open(RegistryFixture.Empty());
        registry.AddPackage("FSD/Content/Fixture/Marker.uasset", RegistryFixture.Package("Marker", "Texture2D"));
        return registry.Build();
    }

    public void Dispose() => _work.Delete(recursive: true);
}
