using Molly.Unreal.Blueprints;
using Molly.Unreal.Runtime;
using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.FieldTypes;
using UAssetAPI.Kismet.Bytecode;
using UAssetAPI.Kismet.Bytecode.Expressions;
using UAssetAPI.UnrealTypes;
using static Molly.Unreal.Blueprints.BlueprintFunction;
using static Molly.Unreal.Blueprints.UnrealImports;

namespace Molly.Unreal.Drg;

// Publish a request only for a missing numeric title. A stock result immediately clears it.
internal static class DrgLobbyTitleRequest
{
    internal const string PendingField = "MollyPendingId";

    internal static KismetExpression Add(BlueprintFunction function, Guid session, EX_InstanceVariable announced,
        KismetExpression title, EX_Return exit)
    {
        var asset = function.Asset;
        var metadata = function.Export;
        var widget = (ClassExport)metadata.OuterIndex.ToExport(asset);
        var owner = FPackageIndex.FromExport(asset.Exports.IndexOf(metadata));
        BlueprintPackage.Edit(asset).EditFunction("Construct", ShowFallbackWhileWaiting);
        var pending = new FGenericProperty().AsLocal(asset, PendingField, "StrProperty", 16);
        widget.LoadedProperties = [.. widget.LoadedProperties, pending];
        var requestId = function.Instance(PendingField, "StrProperty");
        var text = new FGenericProperty().AsLocal(asset, "MollyTitle", "StrProperty", 16);
        metadata.LoadedProperties = [.. metadata.LoadedProperties, text];
        var selected = Local(Pointer(text.Name, owner));
        var strings = function.Library("KismetStringLibrary");
        var numeric = strings.Call("Conv_StringToInt", announced);
        var canonical = strings.Call("Conv_IntToString", numeric);
        var prefix = Literal(new LobbyTitleEndpoint(session).Prefix);
        var code = function.Script;
        function.Script =
        [
            new EX_Let { Variable = requestId, Value = requestId.Variable, Expression = Literal("") },
            new EX_Let { Variable = selected, Value = selected.Variable, Expression = title },
            .. code[..^2],
            function.Unless(strings.Call("EqualEqual_StrStr", announced, selected), exit),
            function.Unless(strings.Call("EqualEqual_StrStr", announced, canonical), exit),
            function.Unless(function.Library("KismetMathLibrary").Call("Less_IntInt", new EX_IntZero(), numeric), exit),
            new EX_Let { Variable = requestId, Value = requestId.Variable,
                Expression = strings.Call("Concat_StrStr", prefix, canonical) },
            exit, code[^1]
        ];
        return selected;
    }

    // If the disabled mod manager never completes the latent metadata request, the
    // stock graph can leave the row on its spinner without calling SetMetaData.
    private static void ShowFallbackWhileWaiting(BlueprintFunction construct)
    {
        var asset = construct.Asset;
        if (construct.Script is not [EX_LocalFinalFunction dispatch, EX_Return exit, EX_EndOfScript end] ||
            dispatch.StackNode.ToExport(asset)?.ObjectName.ToString() != "ExecuteUbergraph_ITM_Modding_ToolTip_Entry")
            throw new InvalidDataException("Unexpected tooltip construction graph.");

        var switcher = construct.Instance("HasMetaData_Switcher", "ObjectProperty");
        var getter = asset.ImportPackage("/Script/UMG").Class("WidgetSwitcher").Function("GetActiveWidgetIndex");
        construct.Export.RequireImports(getter);
        var active = Context(asset, switcher, new EX_FinalFunction { StackNode = getter, Parameters = [] },
            Pointer(Name(asset, "ReturnValue"), getter));
        var loading = construct.Library("KismetMathLibrary").Call("EqualEqual_IntInt", active, new EX_IntZero());
        construct.Script =
        [
            dispatch, construct.Unless(loading, exit),
            new EX_LocalVirtualFunction { VirtualFunctionName = Name(asset, "SetMetaData"), Parameters = [new EX_NoObject()] },
            Invoke(asset, switcher, "SetActiveWidgetIndex", new EX_IntOne()),
            exit, end
        ];
    }

    private static EX_Context Invoke(UAsset asset, KismetExpression target, string name, params KismetExpression[] arguments) =>
        Context(asset, target, new EX_VirtualFunction { VirtualFunctionName = Name(asset, name), Parameters = arguments },
            new KismetPropertyPointer(new FFieldPath([], FPackageIndex.FromRawIndex(0))));

    private static EX_Context Context(UAsset asset, KismetExpression target, KismetExpression value, KismetPropertyPointer pointer) =>
        new() { ObjectExpression = target, ContextExpression = value, Offset = value.GetSize(asset), RValuePointer = pointer };
}
