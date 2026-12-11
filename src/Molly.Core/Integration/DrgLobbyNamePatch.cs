using Molly.Core.Steam;
using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.Kismet.Bytecode;
using UAssetAPI.Kismet.Bytecode.Expressions;
using UAssetAPI.UnrealTypes;

namespace Molly.Core.Integration;

internal static class DrgLobbyNamePatch
{
    private const string Package = "FSD/Content/UI/Menu_Options/Options_GameServerName";
    private const string CorePackage = "/Script/CoreUObject";
    private const string FunctionImport = "Function";
    public const string HeaderPath = Package + CookedPackage.AssetExtension;
    public const string ExportsPath = Package + CookedPackage.ExportsExtension;

    public static (byte[] Header, byte[] Exports) Apply(byte[] header, byte[] exports)
    {
        var asset = CookedPackage.Read(header, exports);
        var functions = asset.Exports.OfType<FunctionExport>().ToArray();
        var graph = functions.SingleOrDefault(function => function.ObjectName.ToString() == "ExecuteUbergraph_Options_GameServerName")
            ?? throw UnsupportedEditor();
        var code = graph.ScriptBytecode;
        if (code is not [EX_ComputedJump, .., EX_Return, EX_EndOfScript])
            throw UnsupportedEditor();

        var display = code.OfType<EX_Let>().Select(let => let.Expression).OfType<EX_CallMath>()
            .SingleOrDefault(call => ImportName(call.StackNode) == "Conv_StringToText" &&
                call.Parameters is [EX_LocalVariable]) ?? throw UnsupportedEditor();
        var commit = code.OfType<EX_Context>().SingleOrDefault(context =>
            context.ContextExpression is EX_FinalFunction { Parameters: [EX_LocalVariable, EX_LocalVariable] } call &&
            ImportName(call.StackNode) == "SetGameServerName") ?? throw UnsupportedEditor();
        var setName = (EX_FinalFunction)commit.ContextExpression;

        var (jumps, redirects) = FindBranchTargets(asset, graph, code, functions);

        var none = FPackageIndex.FromRawIndex(0);
        var engine = Import("Package", none, "/Script/Engine");
        var strings = Import("Class", engine, "KismetStringLibrary");
        var startsWith = Import(FunctionImport, strings, "StartsWith");
        var rightChop = Import(FunctionImport, strings, "RightChop");
        var trim = Import(FunctionImport, strings, "Trim");
        var math = Import("Class", engine, "KismetMathLibrary");
        var select = Import(FunctionImport, math, "SelectString");
        var concat = Import(FunctionImport, strings, "Concat_StrStr");
        foreach (var import in new[] { startsWith, rightChop, trim, select, concat })
            if (!graph.CreateBeforeSerializationDependencies.Any(current => current.Index == import.Index))
                graph.CreateBeforeSerializationDependencies.Add(import);

        // Show the editable portion and apply the mandatory tag only when passing the name to DRG.
        display.Parameters[0] = EditableName(display.Parameters[0]);
        setName.Parameters[1] = Call(concat, Literal(DrgLobbyName.Prefix + " "), EditableName(setName.Parameters[1]));
        commit.Offset = setName.GetSize(asset);
        var newOffsets = Offsets(asset, code);
        foreach (var (jump, target) in jumps) jump.CodeOffset = newOffsets[target];
        foreach (var (entry, target) in redirects) entry.Value = checked((int)newOffsets[target]);

        asset.Write(out var newHeader, out var newExports);
        using (newHeader)
        using (newExports)
        {
            if (newExports is null) throw UnsupportedEditor();
            return (newHeader.ToArray(), newExports.ToArray());
        }

        EX_CallMath EditableName(KismetExpression value)
        {
            var ignoreCase = new EX_ByteConst();
            ignoreCase.SetObject((byte)1);
            return Call(select, Call(trim, Call(rightChop, value, new EX_IntConst { Value = DrgLobbyName.Prefix.Length })),
                value, Call(startsWith, value, Literal(DrgLobbyName.Prefix), ignoreCase));
        }

        string? ImportName(FPackageIndex reference) => reference.IsImport() ? reference.ToImport(asset)?.ObjectName.ToString() : null;

        FPackageIndex Import(string type, FPackageIndex outer, string name)
        {
            var index = asset.Imports.FindIndex(import => import.OuterIndex.Index == outer.Index &&
                import.ClassPackage.ToString() == CorePackage && import.ClassName.ToString() == type && import.ObjectName.ToString() == name);
            return index >= 0
                ? FPackageIndex.FromImport(index)
                : asset.AddImport(new Import(Name(CorePackage), Name(type), outer, Name(name), false));
        }

        FName Name(string value) => new(asset, asset.AddNameReference(new FString(value)));
    }

    private static ((EX_Jump Jump, KismetExpression Target)[] Jumps, (EX_IntConst Entry, KismetExpression Target)[] Redirects)
        FindBranchTargets(UAsset asset, FunctionExport graph, KismetExpression[] code, FunctionExport[] functions)
    {
        // All internal branches in this cooked editor are simple jumps to other statements.
        var graphOwner = FPackageIndex.FromExport(asset.Exports.IndexOf(graph));
        var oldOffsets = Offsets(asset, code).ToDictionary(entry => entry.Value, entry => entry.Key);
        var jumps = code.OfType<EX_Jump>().Select(jump => (Jump: jump, Target: Target(jump.CodeOffset))).ToArray();
        var redirects = functions.SelectMany(function => function.ScriptBytecode.OfType<EX_LocalFinalFunction>())
            .Where(call => call.StackNode.Index == graphOwner.Index)
            .Select(call => call.Parameters is [EX_IntConst entry] ? (Entry: entry, Target: Target(checked((uint)entry.Value))) : throw UnsupportedEditor())
            .ToArray();
        if (redirects.Length == 0 || code.Any(instruction => instruction is EX_JumpIfNot or EX_SwitchValue or EX_PushExecutionFlow))
            throw UnsupportedEditor();

        return (jumps, redirects);

        KismetExpression Target(uint offset) => oldOffsets.TryGetValue(offset, out var node) ? node : throw UnsupportedEditor();
    }

    private static Dictionary<KismetExpression, uint> Offsets(UAsset asset, KismetExpression[] code)
    {
        var result = new Dictionary<KismetExpression, uint>(ReferenceEqualityComparer.Instance);
        uint offset = 0;
        foreach (var instruction in code)
        {
            result.Add(instruction, offset);
            offset = checked(offset + instruction.GetSize(asset));
        }

        return result;
    }

    private static EX_CallMath Call(FPackageIndex function, params KismetExpression[] parameters) =>
        new() { StackNode = function, Parameters = parameters };

    private static EX_StringConst Literal(string value)
    {
        var literal = new EX_StringConst();
        literal.SetObject(value);
        return literal;
    }

    private static InvalidDataException UnsupportedEditor() =>
        new("The game’s server-name editor layout is unsupported. Molly could not protect the session’s modded label.");
}
