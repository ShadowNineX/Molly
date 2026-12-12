using Molly.Unreal.Blueprints;
using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.Kismet.Bytecode;
using UAssetAPI.UnrealTypes;

namespace Molly.Unreal.Tests.Blueprints;

internal static class BlueprintFixture
{
    internal static UAsset NewAsset()
    {
        var asset = new UAsset(EngineVersion.VER_UE4_27) { Imports = [], Exports = [] };
        asset.ClearNameIndexList();
        return asset;
    }

    internal static (UAsset Asset, FunctionExport Function) Package(params KismetExpression[] statements)
    {
        var asset = NewAsset();
        var function = new FunctionExport
        {
            ObjectName = UnrealImports.Name(asset, "Run"),
            CreateBeforeSerializationDependencies = [],
            ScriptBytecode = statements
        };
        asset.Exports.Add(function);
        return (asset, function);
    }
}
