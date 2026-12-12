using Molly.Unreal.Blueprints;
using UAssetAPI.Kismet.Bytecode;
using UAssetAPI.Kismet.Bytecode.Expressions;
using static Molly.Unreal.Blueprints.BlueprintFunction;

namespace Molly.Unreal.Drg;

internal static class DrgLobbyNamePatch
{
    private const string Package = "FSD/Content/UI/Menu_Options/Options_GameServerName";
    public const string HeaderPath = Package + CookedPackage.AssetExtension;
    public const string ExportsPath = Package + CookedPackage.ExportsExtension;

    public static (byte[] Header, byte[] Exports) Apply(byte[] header, byte[] exports, string prefix) =>
        BlueprintPackage.Read(header, exports)
            .EditFunction("ExecuteUbergraph_Options_GameServerName", graph => ProtectName(graph, prefix))
            .Write();

    private static void ProtectName(BlueprintFunction graph, string prefix)
    {
        var code = graph.Script;
        if (code is not [EX_ComputedJump, .., EX_Return, EX_EndOfScript] ||
            code.Any(instruction => instruction is EX_JumpIfNot or EX_SwitchValue or EX_PushExecutionFlow))
            throw UnsupportedEditor();

        var display = code.OfType<EX_Let>().Select(let => let.Expression).OfType<EX_CallMath>()
            .SingleOrDefault(call => graph.ImportName(call.StackNode) == "Conv_StringToText" &&
                call.Parameters is [EX_LocalVariable]) ?? throw UnsupportedEditor();
        var commit = code.OfType<EX_Context>().SingleOrDefault(context =>
            context.ContextExpression is EX_FinalFunction { Parameters: [EX_LocalVariable, EX_LocalVariable] } call &&
            graph.ImportName(call.StackNode) == "SetGameServerName") ?? throw UnsupportedEditor();
        var setName = (EX_FinalFunction)commit.ContextExpression;
        var strings = graph.Library("KismetStringLibrary");
        var math = graph.Library("KismetMathLibrary");

        // Show only the editable portion, then restore the tag when committing the name.
        display.Parameters[0] = EditableName(display.Parameters[0]);
        graph.SetArgument(commit, 1, strings.Call("Concat_StrStr", Literal(prefix + " "), EditableName(setName.Parameters[1])));

        EX_CallMath EditableName(KismetExpression value) => math.Call("SelectString",
            strings.Call("Trim", strings.Call("RightChop", value, new EX_IntConst { Value = prefix.Length })),
            value, strings.Call("StartsWith", value, Literal(prefix), new EX_ByteConst { Value = 1 }));
    }

    private static InvalidDataException UnsupportedEditor() =>
        new("The game’s server-name editor layout is unsupported. Molly could not protect the session’s modded label.");
}
