using System.Buffers.Binary;
using CUE4Parse.UE4.AssetRegistry;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.Versions;
using Molly.Unreal.Drg;
using UAssetAPI.UnrealTypes;

namespace Molly.Unreal.Tests.Drg;

public sealed class DrgAssetRegistryTests
{
    [Theory]
    [InlineData("../../../FSD/Content/Probe/Marker.uasset", "/Game/Probe/Marker")]
    [InlineData(@"Engine\Content\Maps\Marker.umap", "/Engine/Maps/Marker")]
    [InlineData("FSD/Plugins/Mods/Scanner/Content/Marker.uasset", "/Scanner/Marker")]
    [InlineData("Engine/Plugins/Runtime/Scanner/Content/Probe/Marker.uasset", "/Scanner/Probe/Marker")]
    public void IndependentReaderFindsTheExpectedMountAndClass(string file, string package)
    {
        var registry = DrgAssetRegistry.Open(RegistryFixture.Empty());
        registry.AddPackage(file, RegistryFixture.Package("Marker", "Texture2D"));

        var record = Assert.Single(Read(registry.Build()).PreallocatedAssetDataBuffers);
        Assert.Equal(package, record.PackageName.ToString());
        Assert.Equal(package[..package.LastIndexOf('/')], record.PackagePath.ToString());
        Assert.Equal("Marker", record.AssetName.ToString());
        Assert.Equal("Texture2D", record.AssetClass.ToString());
    }

    [Fact]
    public void GeneratedClassAndBlueprintSurviveReopeningWithoutDuplicateRecords()
    {
        var registry = DrgAssetRegistry.Open(RegistryFixture.Empty());
        var asset = RegistryFixture.Package("Glöd_C", "BlueprintGeneratedClass");
        registry.AddPackage("FSD/Content/Probe/Glöd.uasset", asset);
        var first = registry.Build();
        var reopened = DrgAssetRegistry.Open(first);
        reopened.AddPackage("fsd/content/probe/glöd.UASSET", asset);

        var second = reopened.Build();
        Assert.Equal(first, second);
        var records = Read(second).PreallocatedAssetDataBuffers;
        Assert.All(records, record => Assert.Equal("/Game/Probe/Glöd", record.PackageName.ToString()));
        Assert.Equal([("Glöd_C", "BlueprintGeneratedClass"), ("Glöd", "Blueprint")],
            records.Select(record => (record.AssetName.ToString(), record.AssetClass.ToString())));
    }

    [Theory]
    [InlineData("FSD/Content/../Marker.uasset")]
    [InlineData("FSD/Content//Marker.uasset")]
    [InlineData("FSD/Plugins/Probe/Marker.uasset")]
    [InlineData("Other/Content/Marker.uasset")]
    [InlineData("FSD/Content/Marker.uexp")]
    public void InvalidMountOrExtensionLeavesStockBytesUnchanged(string path)
    {
        var original = RegistryFixture.Empty();
        var registry = DrgAssetRegistry.Open(original);
        registry.AddPackage(path, RegistryFixture.Package("Marker", "Texture2D"));
        Assert.Equal(original, registry.Build());
    }

    [Fact]
    public void NestedAndPrivateExportsCannotBeRegisteredAsPublicAssets()
    {
        var registry = DrgAssetRegistry.Open(RegistryFixture.Empty());
        var package = RegistryFixture.Package("Internal", "Texture2D");
        package.Exports[0].OuterIndex = FPackageIndex.FromExport(1);
        registry.AddPackage("FSD/Content/Nested.uasset", package);
        package.Exports[0].OuterIndex = FPackageIndex.FromRawIndex(0);
        package.Exports[0].ObjectFlags = 0;
        registry.AddPackage("FSD/Content/Private.uasset", package);
        Assert.Equal(RegistryFixture.Empty(), registry.Build());
    }

    [Theory]
    [InlineData(0, 0)]   // Registry GUID
    [InlineData(16, 9)]  // Version
    [InlineData(20, -1)] // Name count
    [InlineData(36, 0)]  // Tag store start
    [InlineData(88, 0)]  // Tag store end
    [InlineData(92, 1)]  // More records than bytes
    [InlineData(96, 3)]  // Short dependency section
    [InlineData(96, 5)]  // Overlaps package count
    public void RejectsCorruptRegistrySections(int offset, int replacement)
    {
        var damaged = RegistryFixture.Empty();
        BinaryPrimitives.WriteInt32LittleEndian(damaged.AsSpan(offset), replacement);
        Assert.Throws<InvalidDataException>(() => DrgAssetRegistry.Open(damaged));
    }

    private static FAssetRegistryState Read(byte[] data)
    {
        using var reader = new FByteArchive("AssetRegistry.bin", data, new VersionContainer(EGame.GAME_UE4_27));
        return new FAssetRegistryState(reader);
    }
}
