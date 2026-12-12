using System.Globalization;
using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.Kismet.Bytecode;
using UAssetAPI.Kismet.Bytecode.Expressions;
using UAssetAPI.UnrealTypes;
using static Molly.Core.Integration.UnrealImports;

namespace Molly.Core.Integration;

// Keep DRG's successful metadata path and replace only SetMetaData(null)'s red "Error" row.
internal static class DrgLobbyTooltipPatch
{
    private const string Package = "FSD/Content/UI/Modding/ITM_Modding_ToolTip_Entry";
    internal const string HeaderPath = Package + CookedPackage.AssetExtension;
    internal const string ExportsPath = Package + CookedPackage.ExportsExtension;

    internal static (byte[] Header, byte[] Exports) Apply(ModArchive stock, IReadOnlyDictionary<long, string> names)
    {
        var asset = CookedPackage.Read(stock.Read(HeaderPath), stock.Read(ExportsPath));
        var function = asset.Exports.OfType<FunctionExport>().Single(f => f.ObjectName.ToString() == "SetMetaData");
        if (function.OuterIndex.ToExport(asset) is not ClassExport owner ||
            !owner.LoadedProperties.Any(p => p.Name.ToString() == "Name" && p.SerializedType.ToString() == "StrProperty") ||
            function.ScriptBytecode is not [
                _, EX_JumpIfNot missing, .., EX_Jump done, EX_Context label, EX_Context color,
                EX_Context clearApproval, EX_Return exit, EX_EndOfScript end] code ||
            label.ContextExpression is not EX_VirtualFunction { Parameters: [EX_TextConst] } setter ||
            setter.VirtualFunctionName.ToString() != "SetText" ||
            color.ContextExpression is not EX_VirtualFunction { VirtualFunctionName: var colorName } ||
            colorName.ToString() != "SetTextColor" ||
            clearApproval.ObjectExpression is not EX_InstanceVariable { Variable.New.Path: [var approval] } ||
            approval.ToString() != "Approval_Label")
            throw Unsupported();

        var prefix = code[..^5];
        uint start = Size(prefix);
        if (missing.CodeOffset != start || done.CodeOffset != start + Size(code[^5..^2]))
            throw Unsupported();

        var engine = asset.ImportPackage("/Script/Engine");
        var toText = engine.Class("KismetTextLibrary").Function("Conv_StringToText");
        var strings = engine.Class("KismetStringLibrary");
        var left = strings.Function("Left");
        var replace = strings.Function("Replace");
        function.RequireImports(toText, left, replace);
        var announced = new EX_InstanceVariable
        {
            Variable = new KismetPropertyPointer(new FFieldPath([Name(asset, "Name")], function.OuterIndex))
        };

        // Plain names and unknown IDs stay visible. Bound untrusted text from the remote host.
        KismetExpression fallback = new EX_CallMath
        {
            StackNode = left, Parameters = [announced, new EX_IntConst { Value = 160 }]
        };
        foreach (string marker in new[] { ";V;", ";A;", ";S;" })
            fallback = new EX_CallMath
            {
                StackNode = replace,
                Parameters = [fallback, Literal(marker), Literal(" | "), new EX_ByteConst { Value = 1 }]
            };

        var lookup = new EX_SwitchValue
        {
            IndexTerm = announced,
            Cases = names.Where(pair => pair.Key > 0 && !string.IsNullOrWhiteSpace(pair.Value))
                .Take(1024).OrderBy(pair => pair.Key)
                .Select(pair => new FKismetSwitchCase(Literal(pair.Key.ToString(CultureInfo.InvariantCulture)),
                    0, Literal(CleanName(pair.Value)))).ToArray(),
            DefaultTerm = fallback
        };

        setter.Parameters[0] = new EX_CallMath { StackNode = toText, Parameters = [lookup] };
        label.Offset = setter.GetSize(asset);
        uint cursor = start;
        label.Visit(asset, ref cursor, (expression, position) =>
        {
            if (!ReferenceEquals(expression, lookup)) return;
            // UE4 switch targets are absolute script offsets, including the opcode, case count and end address.
            uint next = checked(position + 1 + sizeof(ushort) + sizeof(uint) + lookup.IndexTerm.GetSize(asset));
            for (int i = 0; i < lookup.Cases.Length; i++)
            {
                var item = lookup.Cases[i];
                next = checked(next + item.CaseIndexValueTerm.GetSize(asset) + sizeof(uint) + item.CaseTerm.GetSize(asset));
                lookup.Cases[i] = new FKismetSwitchCase(item.CaseIndexValueTerm, next, item.CaseTerm);
            }
            lookup.EndGotoOffset = checked(next + lookup.DefaultTerm.GetSize(asset));
        });
        if (lookup.EndGotoOffset == 0) throw Unsupported();
        done.CodeOffset = checked(cursor + clearApproval.GetSize(asset));
        function.ScriptBytecode = [.. prefix, label, clearApproval, exit, end];
        asset.Write(out var header, out var exports);
        using (header)
        using (exports)
        {
            if (exports is null) throw Unsupported();
            return (header.ToArray(), exports.ToArray());
        }

        uint Size(KismetExpression[] instructions) =>
            instructions.Aggregate(0u, (offset, e) => checked(offset + e.GetSize(asset)));
    }

    private static KismetExpression Literal(string value)
    {
        KismetExpression expression = value.All(char.IsAscii) ? new EX_StringConst() : new EX_UnicodeStringConst();
        expression.SetObject(value);
        return expression;
    }

    internal static string CleanName(string name) =>
        new string(name.Where(c => !char.IsControl(c) && !char.IsSurrogate(c)).Take(96).ToArray()).Trim();

    private static InvalidDataException Unsupported() => new("DRG uses an unsupported lobby tooltip layout.");
}
