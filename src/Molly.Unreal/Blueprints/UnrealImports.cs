using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.UnrealTypes;

namespace Molly.Unreal.Blueprints;

internal static class UnrealImports
{
    internal const string CorePackage = "/Script/CoreUObject";

    public static FName Name(UAsset asset, string value) =>
        new(asset, asset.AddNameReference(new FString(value)));

    public static ImportedPackage ImportPackage(this UAsset asset, string path) =>
        new(asset, FindOrAdd(asset, "Package", FPackageIndex.FromRawIndex(0), path));

    internal readonly struct ImportedPackage(UAsset asset, FPackageIndex reference)
    {
        public FPackageIndex Reference { get; } = reference;

        public ImportedClass Class(string name) => new(asset, FindOrAdd(asset, "Class", Reference, name));
        public FPackageIndex ScriptStruct(string name) => FindOrAdd(asset, "ScriptStruct", Reference, name);
    }

    internal readonly struct ImportedClass(UAsset asset, FPackageIndex reference)
    {
        public FPackageIndex Reference { get; } = reference;

        public FPackageIndex Function(string name) => FindOrAdd(asset, "Function", Reference, name);
    }

    // Keep existing indices stable. Identical names under different owners are distinct imports.
    private static FPackageIndex FindOrAdd(UAsset asset, string type, FPackageIndex outer, string name)
    {
        for (int i = 0; i < asset.Imports.Count; i++)
        {
            var import = asset.Imports[i];
            if (import.OuterIndex.Index == outer.Index && import.ClassPackage.ToString() == CorePackage &&
                import.ClassName.ToString() == type && import.ObjectName.ToString() == name)
                return FPackageIndex.FromImport(i);
        }

        return asset.AddImport(new Import(Name(asset, CorePackage), Name(asset, type), outer, Name(asset, name), false));
    }

    public static void RequireImports(this FunctionExport function, params ReadOnlySpan<FPackageIndex> imports)
    {
        var dependencies = function.CreateBeforeSerializationDependencies;
        foreach (var import in imports)
            if (!dependencies.Any(current => current.Index == import.Index))
                dependencies.Add(import);
    }
}
