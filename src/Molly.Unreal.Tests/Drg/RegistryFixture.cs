using System.Buffers.Binary;
using Molly.Unreal.Blueprints;
using Molly.Unreal.Tests.Blueprints;
using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.UnrealTypes;

namespace Molly.Unreal.Tests.Drg;

internal static class RegistryFixture
{
    internal static byte[] Empty()
    {
        // Empty UE4.27 FixedTags registry with no names, tags, assets, dependencies or packages.
        var empty = new byte[112];
        new Guid("717f9ee7-493a-e9b0-3291-b3880781381b").TryWriteBytes(empty);
        BinaryPrimitives.WriteInt32LittleEndian(empty.AsSpan(16), 8);
        BinaryPrimitives.WriteUInt32LittleEndian(empty.AsSpan(36), 0x12345679);
        BinaryPrimitives.WriteUInt32LittleEndian(empty.AsSpan(88), 0x87654321);
        BinaryPrimitives.WriteInt64LittleEndian(empty.AsSpan(96), sizeof(int));
        return empty;
    }

    internal static UAsset Package(string name, string type)
    {
        var asset = BlueprintFixture.NewAsset();
        asset.Exports.Add(new NormalExport
        {
            ObjectName = UnrealImports.Name(asset, name),
            ClassIndex = asset.ImportPackage("/Script/Engine").Class(type).Reference,
            ObjectFlags = EObjectFlags.RF_Public
        });
        return asset;
    }
}
