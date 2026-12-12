using Molly.Unreal.Blueprints;
using UAssetAPI.Kismet.Bytecode;
using UAssetAPI.Kismet.Bytecode.Expressions;
using static Molly.Unreal.Blueprints.BlueprintFunction;

namespace Molly.Unreal.Drg;

// Preserve DRG’s successful metadata path and replace only SetMetaData(null)'s red "Error" row.
internal static class DrgLobbyTooltipPatch
{
    private const string Package = "FSD/Content/UI/Modding/ITM_Modding_ToolTip_Entry";
    internal const string HeaderPath = Package + CookedPackage.AssetExtension;
    internal const string ExportsPath = Package + CookedPackage.ExportsExtension;

    internal static (byte[] Header, byte[] Exports) Apply(ModArchive stock, IReadOnlyList<DrgModEntry> knownMods,
        Guid? lookupSession = null) =>
        BlueprintPackage.Open(stock, Package)
            .EditFunction("SetMetaData", function => ReplaceError(function, knownMods, lookupSession))
            .Write();

    private static void ReplaceError(BlueprintFunction function, IReadOnlyList<DrgModEntry> knownMods, Guid? lookupSession)
    {
        if (function.Script is not [
                _, EX_JumpIfNot missing, .., EX_Jump done, EX_Context label, EX_Context color,
                EX_Context clearApproval, EX_Return exit, EX_EndOfScript end] code ||
            label.ContextExpression is not EX_VirtualFunction { Parameters: [EX_TextConst] } setter ||
            setter.VirtualFunctionName.ToString() != "SetText" ||
            color.ContextExpression is not EX_VirtualFunction { VirtualFunctionName: var colorName } ||
            colorName.ToString() != "SetTextColor" ||
            clearApproval.ObjectExpression is not EX_InstanceVariable { Variable.New.Path: [var approval] } ||
            approval.ToString() != "Approval_Label" ||
            !function.Targets(missing, label) || !function.Targets(done, exit))
            throw new InvalidDataException("DRG uses an unsupported lobby tooltip layout.");

        var announced = function.Instance("Name", "StrProperty");
        var strings = function.Library("KismetStringLibrary");
        KismetExpression fallback = strings.Call("Left", announced, new EX_IntConst { Value = 160 });
        foreach (string marker in new[] { ";V;", ";A;", ";S;" })
            fallback = strings.Call("Replace", fallback, Literal(marker), Literal(" | "), new EX_ByteConst { Value = 1 });

        var title = DrgLobbyLookup.Resolve(function, announced, knownMods, fallback);
        function.Script = [.. code[..^5], label, clearApproval, exit, end];
        if (lookupSession is { } session)
            title = DrgLobbyTitleRequest.Add(function, session, announced, title, exit);
        function.SetArgument(label, 0, function.Library("KismetTextLibrary").Call("Conv_StringToText", title));
    }
}
