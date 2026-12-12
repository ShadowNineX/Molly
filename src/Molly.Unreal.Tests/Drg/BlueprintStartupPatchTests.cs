using Molly.Unreal.Blueprints;
using Molly.Unreal.Drg;
using Molly.Unreal.Tests.Blueprints;
using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.UnrealTypes;

namespace Molly.Unreal.Tests.Drg;

public sealed class BlueprintStartupPatchTests
{
    [Theory]
    [InlineData("FSD/Content/Probe/InitCave.uasset", "InitCave_C", "/Game/Probe/InitCave.InitCave_C", false)]
    [InlineData("fsd/content/Probe/InitSpaceRig.uasset", "InitSpaceRig_C", "/Game/Probe/InitSpaceRig.InitSpaceRig_C", true)]
    public void InitializerUsesTheMatchingRootClassAndLevel(string path, string name, string classPath, bool rig)
    {
        var asset = BlueprintFixture.NewAsset();
        AddClass(asset, name);
        AddClass(asset, name, FPackageIndex.FromExport(0));
        AddClass(asset, "Unrelated_C");

        var initializer = BlueprintInitializer.FromAsset(path, asset);

        Assert.Equal(classPath, initializer.ClassPath);
        Assert.Equal(rig, initializer.IsSpaceRig);
    }

    [Theory]
    [InlineData("Engine/Content/InitCave.uasset")]
    [InlineData("FSD/Content/InitOther.uasset")]
    [InlineData("FSD/Content/InitSpaceRig.uasset")]
    public void WrongMountNameOrClassCannotStartAnInitializer(string path)
    {
        var asset = BlueprintFixture.NewAsset();
        AddClass(asset, "InitCave_C");
        AddClass(asset, "InitOther_C");

        Assert.Throws<InvalidDataException>(() => BlueprintInitializer.FromAsset(path, asset));
    }

    [Fact]
    public void TwoMatchingRootClassesAreAmbiguous()
    {
        var asset = BlueprintFixture.NewAsset();
        AddClass(asset, "InitCave_C");
        AddClass(asset, "InitCave_C");
        Assert.Throws<InvalidDataException>(() => BlueprintInitializer.FromAsset("FSD/Content/InitCave.uasset", asset));
    }

    [Fact]
    public void NoInitializersLeaveBothControllerPartsUntouched()
    {
        byte[] header = [1, 2];
        byte[] exports = [3, 4];
        var controller = BlueprintStartupPatch.Apply(header, exports, []);
        Assert.Equal(header, controller.Header);
        Assert.Equal(exports, controller.Exports);
    }

    private static void AddClass(UAsset asset, string name, FPackageIndex? outer = null) =>
        asset.Exports.Add(new ClassExport
        {
            ObjectName = UnrealImports.Name(asset, name),
            OuterIndex = outer ?? FPackageIndex.FromRawIndex(0)
        });
}
