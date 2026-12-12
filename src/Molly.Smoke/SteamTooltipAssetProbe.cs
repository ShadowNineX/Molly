using Molly.Core.Integration;
using Molly.Core.Steam;
using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.Kismet.Bytecode;
using UAssetAPI.Kismet.Bytecode.Expressions;

namespace Molly.Smoke;

internal static class SteamTooltipAssetProbe
{
    public static void VerifyFallback(ModArchive output, bool live = false)
    {
        var entry = CookedPackage.Read(output.Read(DrgLobbyTooltipPatch.HeaderPath), output.Read(DrgLobbyTooltipPatch.ExportsPath));
        var code = Expressions(entry, "SetMetaData");
        if (code.OfType<EX_SwitchValue>().Any(s => s.IndexTerm is EX_InstanceVariable) ||
            !Calls(entry, code, "Conv_StringToText") || !Calls(entry, code, "Left") ||
            code.OfType<EX_StringConst>().Any(c => c.Value == "Error"))
            throw new InvalidDataException("Lobby tooltip labels or fallback are invalid.");

        var script = entry.Exports.OfType<FunctionExport>().Single(f => f.ObjectName.ToString() == "SetMetaData").ScriptBytecode;
        uint offset = 0;
        var positions = new Dictionary<KismetExpression, uint>(ReferenceEqualityComparer.Instance);
        foreach (var instruction in script)
            instruction.Visit(entry, ref offset, (expression, position) => positions[expression] = position);
        if (script.OfType<EX_Jump>().Single().CodeOffset != positions[script[^2]] ||
            script.OfType<EX_JumpIfNot>().Single().CodeOffset != positions[script[Array.IndexOf(script, script.OfType<EX_Jump>().Single()) + 1]])
            throw new InvalidDataException("Invalid jump in the cooked tooltip.");

        var resolver = entry.Exports.OfType<FunctionExport>().SingleOrDefault(f => f.ObjectName.ToString() == DrgLobbyLookup.Callback);
        if (live != (resolver is not null)) throw new InvalidDataException("Unexpected lookup mode.");
        if (resolver is null) return;
        var body = Expressions(entry, DrgLobbyLookup.Callback);
        foreach (var call in new[] { "DoesSaveGameExist", "SaveGameToSlot", "LoadGameFromSlot", "K2_SetTimer", "Conv_StringToInt", "SetText" })
            if (!Calls(entry, body, call)) throw new InvalidDataException($"Missing tooltip call {call}.");
        var boundaries = new HashSet<uint>();
        offset = 0;
        foreach (var expression in resolver.ScriptBytecode)
        {
            boundaries.Add(offset);
            offset += expression.GetSize(entry);
        }
        if (body.OfType<EX_Jump>().Any(j => !boundaries.Contains(j.CodeOffset)) ||
            body.OfType<EX_JumpIfNot>().Any(j => !boundaries.Contains(j.CodeOffset)))
            throw new InvalidDataException("Invalid callback jump.");
    }

    public static void Verify(ModArchive stock)
    {
        var serverRow = ReadAsset(stock, "FSD/Content/UI/Menu_ServerList/ITM_ServerList_Entry");
        var missionTooltip = Expressions(serverRow, "GetMissionToolTip");
        bool readsAnnouncedMods = Calls(serverRow, missionTooltip, "FSDGetModsInstalled");
        bool passesModsToTooltip = missionTooltip.OfType<EX_FinalFunction>().Any(call =>
            FunctionName(serverRow, call) == "SetArrayPropertyByName" &&
            call.Parameters is [_, EX_NameConst property, _] && property.Value.ToString() == "ModNames");
        if (!readsAnnouncedMods || !passesModsToTooltip)
            throw new InvalidDataException("DRG changed how the server row passes the announced mod list to its tooltip.");

        var tooltip = ReadAsset(stock, "FSD/Content/UI/Menu_ServerList/TOOLTIP_ServerEntry_Mods");
        if (!Calls(tooltip, Expressions(tooltip, "SplitByInstalled"), "IsModInstalledByIdOrName"))
            throw new InvalidDataException("DRG changed how the tooltip groups mods by the viewer’s installed files.");

        var rows = Expressions(tooltip, "SetModNames");
        bool setsRowLimit = rows.OfType<EX_Let>().Any(assignment => IsRowLimit(assignment.Variable) &&
            assignment.Expression is EX_IntConst { Value: SteamLobbyInspection.TooltipRowsPerGroup });
        bool usesRowLimit = rows.OfType<EX_FinalFunction>().Any(call =>
            FunctionName(tooltip, call) == "Min" && call.Parameters.Any(IsRowLimit));
        if (!setsRowLimit || !usesRowLimit)
            throw new InvalidDataException("DRG changed the number of mod names shown in each tooltip group.");

        var tooltipEntry = ReadAsset(stock, "FSD/Content/UI/Modding/ITM_Modding_ToolTip_Entry");
        var entryGraph = Expressions(tooltipEntry, "ExecuteUbergraph_ITM_Modding_ToolTip_Entry");
        if (!Calls(tooltipEntry, entryGraph, "GetCachedModioModMetaData") ||
            !Calls(tooltipEntry, entryGraph, "K2_RequestModMetaData"))
            throw new InvalidDataException("DRG changed how the tooltip resolves the announced mod.io IDs.");
    }

    private static UAsset ReadAsset(ModArchive stock, string path) =>
        CookedPackage.Read(stock.Read(path + ".uasset"), stock.Read(path + ".uexp"));

    private static List<KismetExpression> Expressions(UAsset asset, string name)
    {
        var function = asset.Exports.OfType<FunctionExport>()
            .SingleOrDefault(export => export.ObjectName.ToString() == name);
        if (function?.ScriptBytecode is not { Length: > 0 } script)
            throw new InvalidDataException($"DRG’s stock tooltip function {name} is missing.");

        var expressions = new List<KismetExpression>();
        uint offset = 0;
        foreach (var instruction in script)
            instruction.Visit(asset, ref offset, (expression, _) => expressions.Add(expression));

        return expressions;
    }

    private static bool IsRowLimit(KismetExpression expression) =>
        expression is EX_LocalVariable { Variable.New.Path: [var field, ..] } && field.ToString() == "MaxShown";

    private static bool Calls(UAsset asset, IEnumerable<KismetExpression> expressions, string name) =>
        expressions.Any(expression => FunctionName(asset, expression) == name);

    private static string? FunctionName(UAsset asset, KismetExpression expression) => expression switch
    {
        EX_FinalFunction call when call.StackNode.IsImport() => call.StackNode.ToImport(asset)?.ObjectName.ToString(),
        EX_VirtualFunction call => call.VirtualFunctionName.ToString(),
        _ => null
    };
}
