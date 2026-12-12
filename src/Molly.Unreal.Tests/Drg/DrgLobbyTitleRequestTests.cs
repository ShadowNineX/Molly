using Molly.Unreal.Blueprints;
using Molly.Unreal.Drg;
using Molly.Unreal.Tests.Blueprints;
using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.FieldTypes;
using UAssetAPI.Kismet.Bytecode.Expressions;
using UAssetAPI.UnrealTypes;
using static Molly.Unreal.Blueprints.BlueprintFunction;
using static Molly.Unreal.Blueprints.UnrealImports;

namespace Molly.Unreal.Tests.Drg;

public sealed class DrgLobbyTitleRequestTests
{
    [Fact]
    public void MetadataAlwaysClearsThePendingRequestBeforeUpdatingText()
    {
        var (asset, metadata) = Tooltip();
        Patch(asset);

        var reset = Assert.IsType<EX_Let>(metadata.ScriptBytecode[0]);
        Assert.Equal("MollyPendingId", Assert.Single(reset.Value.New.Path).ToString());
        Assert.Equal("", Assert.IsType<EX_StringConst>(reset.Expression).Value);
        Assert.Empty(metadata.ScriptBytecode.OfType<EX_BindDelegate>());
        Assert.DoesNotContain(asset.Imports, item => item.ObjectName.ToString() == "DownloadImage");
    }

    [Fact]
    public void RequestUsesTheAppliedSessionAndReformattedNumericId()
    {
        var (asset, metadata) = Tooltip();
        Patch(asset);

        var request = Assert.IsType<EX_Let>(metadata.ScriptBytecode[^3]);
        Assert.Equal("MollyPendingId", Assert.Single(request.Value.New.Path).ToString());
        var message = Assert.IsType<EX_CallMath>(request.Expression);
        Assert.Equal("Concat_StrStr", message.StackNode.ToImport(asset).ObjectName.ToString());
        Assert.Equal("0000002a123440008000000000000001:", Assert.IsType<EX_StringConst>(message.Parameters[0]).Value);
        AssertCanonicalId(Assert.IsType<EX_CallMath>(message.Parameters[1]));

        var guards = metadata.ScriptBytecode.OfType<EX_JumpIfNot>().ToArray();
        Assert.Equal(["EqualEqual_StrStr", "EqualEqual_StrStr", "Less_IntInt"],
            guards.Select(g => Assert.IsType<EX_CallMath>(g.BooleanExpression).StackNode.ToImport(asset).ObjectName.ToString()));
        AssertCanonicalId(Assert.IsType<EX_CallMath>(Assert.IsType<EX_CallMath>(guards[1].BooleanExpression).Parameters[1]));
        var positive = Assert.IsType<EX_CallMath>(guards[2].BooleanExpression);
        Assert.IsType<EX_IntZero>(positive.Parameters[0]);
        AssertNumericId(Assert.IsType<EX_CallMath>(positive.Parameters[1]));
        BlueprintPackage.Edit(asset).EditFunction("SetMetaData", fn =>
            Assert.All(guards, guard => Assert.True(fn.Targets(guard, fn.Script[^2]))));

        void AssertCanonicalId(EX_CallMath canonical)
        {
            Assert.Equal("Conv_IntToString", canonical.StackNode.ToImport(asset).ObjectName.ToString());
            AssertNumericId(Assert.IsType<EX_CallMath>(Assert.Single(canonical.Parameters)));
        }

        void AssertNumericId(EX_CallMath numeric)
        {
            Assert.Equal("Conv_StringToInt", numeric.StackNode.ToImport(asset).ObjectName.ToString());
            var name = Assert.IsType<EX_InstanceVariable>(Assert.Single(numeric.Parameters));
            Assert.Equal("Name", Assert.Single(name.Variable.New.Path).ToString());
        }
    }

    [Fact]
    public void ConstructShowsTheFallbackOnlyWhenTheStockSwitcherIsStillLoading()
    {
        var (asset, _) = Tooltip();
        Patch(asset);
        BlueprintPackage.Edit(asset).EditFunction("Construct", fn =>
        {
            Assert.IsType<EX_LocalFinalFunction>(fn.Script[0]);
            var guard = Assert.IsType<EX_JumpIfNot>(fn.Script[1]);
            var loading = Assert.IsType<EX_CallMath>(guard.BooleanExpression);
            Assert.Equal("EqualEqual_IntInt", fn.ImportName(loading.StackNode));
            var getter = Assert.IsType<EX_Context>(loading.Parameters[0]);
            Assert.Equal("GetActiveWidgetIndex", fn.ImportName(Assert.IsType<EX_FinalFunction>(getter.ContextExpression).StackNode));
            Assert.IsType<EX_IntZero>(loading.Parameters[1]);
            var fallback = Assert.IsType<EX_LocalVirtualFunction>(fn.Script[2]);
            Assert.Equal("SetMetaData", fallback.VirtualFunctionName.ToString());
            Assert.IsType<EX_NoObject>(Assert.Single(fallback.Parameters));
            var switcher = Assert.IsType<EX_Context>(fn.Script[3]);
            var show = Assert.IsType<EX_VirtualFunction>(switcher.ContextExpression);
            Assert.Equal("SetActiveWidgetIndex", show.VirtualFunctionName.ToString());
            Assert.IsType<EX_IntOne>(Assert.Single(show.Parameters));
            Assert.True(fn.Targets(guard, Assert.IsType<EX_Return>(fn.Script[4])));
        });
    }

    private static void Patch(UAsset asset) =>
        BlueprintPackage.Edit(asset).EditFunction("SetMetaData", fn =>
            DrgLobbyTitleRequest.Add(fn, new("0000002a-1234-4000-8000-000000000001"),
                fn.Instance("Name", "StrProperty"), Literal("fallback"), (EX_Return)fn.Script[^2]));

    private static (UAsset Asset, FunctionExport Metadata) Tooltip()
    {
        var (asset, metadata) = BlueprintFixture.Package(new EX_Return { ReturnExpression = new EX_Nothing() }, new EX_EndOfScript());
        metadata.ObjectName = Name(asset, "SetMetaData");
        metadata.LoadedProperties = [];
        metadata.OuterIndex = Add(new ClassExport
        {
            ObjectName = Name(asset, "Tooltip_C"),
            FuncMap = new(),
            Children = [],
            CreateBeforeSerializationDependencies = [],
            LoadedProperties =
            [
                new FGenericProperty().AsLocal(asset, "Name", "StrProperty", 16),
                new FObjectProperty().AsLocal(asset, "Name_Label", "ObjectProperty", 8),
                new FObjectProperty().AsLocal(asset, "HasMetaData_Switcher", "ObjectProperty", 8)
            ]
        });
        var graph = Add(new FunctionExport { ObjectName = Name(asset, "ExecuteUbergraph_ITM_Modding_ToolTip_Entry") });
        Add(new FunctionExport
        {
            ObjectName = Name(asset, "Construct"),
            OuterIndex = metadata.OuterIndex,
            CreateBeforeSerializationDependencies = [],
            ScriptBytecode =
            [
                new EX_LocalFinalFunction { StackNode = graph, Parameters = [new EX_IntZero()] },
                new EX_Return { ReturnExpression = new EX_Nothing() }, new EX_EndOfScript()
            ]
        });
        return (asset, metadata);

        FPackageIndex Add(Export export)
        {
            asset.Exports.Add(export);
            return FPackageIndex.FromExport(asset.Exports.Count - 1);
        }
    }
}
