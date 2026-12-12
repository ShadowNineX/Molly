using UAssetAPI;
using UAssetAPI.FieldTypes;
using UAssetAPI.UnrealTypes;
using static Molly.Unreal.Blueprints.UnrealImports;

namespace Molly.Unreal.Blueprints;

internal static class CookedPackage
{
    public const string AssetExtension = ".uasset";
    public const string ExportsExtension = ".uexp";

    public static FProperty AsLocal(this FProperty property, UAsset asset, string name, string type, int size)
    {
        property.Name = Name(asset, name);
        property.SerializedType = Name(asset, type);
        property.Flags = EObjectFlags.RF_Public;
        property.ArrayDim = (EArrayDim)1;
        property.ElementSize = size;
        property.RepNotifyFunc = Name(asset, "None");
        property.BlueprintReplicationCondition = ELifetimeCondition.COND_None;
        return property;
    }

    public static UAsset Read(byte[] header, byte[]? exports)
    {
        using var joined = new MemoryStream(checked(header.Length + (exports?.Length ?? 0)));
        joined.Write(header);
        if (exports is not null)
        {
            joined.Write(exports);
        }

        joined.Position = 0;
        using var reader = new AssetBinaryReader(joined);
        return new UAsset(reader, EngineVersion.VER_UE4_27, useSeparateBulkDataFiles: exports is not null);
    }
}
