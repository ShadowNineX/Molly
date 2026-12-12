using Molly.Unreal.Blueprints;
using UAssetAPI.ExportTypes;
using static Molly.Unreal.Tests.Blueprints.BlueprintFixture;

namespace Molly.Unreal.Tests.Blueprints;

public sealed class UnrealImportsTests
{
    [Fact]
    public void RepeatedImportsReuseIndicesWithoutMergingDifferentOwnersOrTypes()
    {
        var asset = NewAsset();
        var package = asset.ImportPackage("/Script/First");
        var original = package.Class("Library").Function("Run");
        var repeated = asset.ImportPackage("/Script/First").Class("Library").Function("Run");
        Assert.Equal(original.Index, repeated.Index);
        Assert.Equal(3, asset.Imports.Count);

        var other = asset.ImportPackage("/Script/Second").Class("Library").Function("Run");
        Assert.NotEqual(original.Index, other.Index);
        Assert.NotEqual(package.Class("Library").Reference.Index, package.ScriptStruct("Library").Index);
        Assert.Equal(7, asset.Imports.Count);

        var graph = new FunctionExport { CreateBeforeSerializationDependencies = [] };
        graph.RequireImports(other, original, repeated);
        graph.RequireImports(other);
        Assert.Equal([other.Index, original.Index], graph.CreateBeforeSerializationDependencies.Select(item => item.Index));
    }

    [Fact]
    public void PackageClassAndFunctionKeepTheirOuterChainAndIndices()
    {
        var asset = NewAsset();
        var package = asset.ImportPackage("/Script/Engine");
        var library = package.Class("KismetStringLibrary");
        var function = library.Function("Trim");
        var alternate = package.Class("Other").Function("Trim");

        Assert.Equal(-1, package.Reference.Index);
        Assert.Equal(-2, library.Reference.Index);
        Assert.Equal(-3, function.Index);
        Assert.NotEqual(function.Index, alternate.Index);
        Assert.Equal([0, -1, -2, -1, -4], asset.Imports.Select(item => item.OuterIndex.Index));
        Assert.Equal(["Package", "Class", "Function", "Class", "Function"],
            asset.Imports.Select(item => item.ClassName.ToString()));
        Assert.All(asset.Imports, item => Assert.Equal("/Script/CoreUObject", item.ClassPackage.ToString()));
        Assert.Equal("Trim", asset.Imports[2].ObjectName.ToString());
    }

    [Fact]
    public void ImportedNamesAndDependenciesAreScopedToOneAsset()
    {
        var first = NewAsset();
        var second = NewAsset();
        var firstStruct = first.ImportPackage("/Script/CoreUObject").ScriptStruct("Transform");
        var unrelated = second.ImportPackage("/Script/Engine").Class("Actor");
        var secondStruct = second.ImportPackage("/Script/CoreUObject").ScriptStruct("Transform");
        Assert.NotEqual(firstStruct.Index, secondStruct.Index);
        Assert.Equal(2, first.Imports.Count);
        Assert.Equal(4, second.Imports.Count);

        var export = new FunctionExport { CreateBeforeSerializationDependencies = [unrelated.Reference] };
        export.RequireImports();
        export.RequireImports(secondStruct, unrelated.Reference, secondStruct);
        Assert.Equal([-2, -4], export.CreateBeforeSerializationDependencies.Select(i => i.Index));
    }
}
