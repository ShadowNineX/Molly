using Molly.Unreal.Blueprints;
using UAssetAPI.FieldTypes;
using UAssetAPI.UnrealTypes;
using static Molly.Unreal.Tests.Blueprints.BlueprintFixture;

namespace Molly.Unreal.Tests.Blueprints;

public sealed class CookedPackageTests
{
    [Theory]
    [InlineData("MollyRowText", "TextProperty", 24)]
    [InlineData("MollyThumbnail", "ObjectProperty", 8)]
    [InlineData("MollyInitClass", "ClassProperty", 8)]
    [InlineData("MollyInitTransform", "StructProperty", 48)]
    public void BlueprintLocalPreservesItsConcreteTypeAndInitializesSerializationFields(string name, string type, int size)
    {
        var asset = NewAsset();
        FProperty property = type switch
        {
            "ObjectProperty" => new FObjectProperty(),
            "ClassProperty" => new FClassProperty(),
            "StructProperty" => new FStructProperty(),
            _ => new FGenericProperty()
        };
        var local = property.AsLocal(asset, name, type, size);
        Assert.Same(property, local);
        Assert.Equal(name, local.Name.ToString());
        Assert.Equal(type, local.SerializedType.ToString());
        Assert.Equal(size, local.ElementSize);
        Assert.Equal(1, (int)local.ArrayDim);
        Assert.Equal(EObjectFlags.RF_Public, local.Flags);
        Assert.Equal("None", local.RepNotifyFunc.ToString());
        Assert.Equal(ELifetimeCondition.COND_None, local.BlueprintReplicationCondition);
    }

    [Fact]
    public void AddingLocalMetadataPreservesExistingStructBinding()
    {
        var asset = NewAsset();
        var transform = asset.ImportPackage("/Script/CoreUObject").ScriptStruct("Transform");
        var property = new FStructProperty { Struct = transform };
        property.AsLocal(asset, "MollyInitTransform", "StructProperty", 48);
        Assert.Equal(transform.Index, property.Struct.Index);
        Assert.Equal(2, asset.Imports.Count);
    }
}
