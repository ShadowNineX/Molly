using Molly.Core.Steam;
using Molly.Unreal;
using Molly.Unreal.Blueprints;
using Molly.Unreal.Drg;
using Molly.Unreal.Runtime;
using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.Kismet.Bytecode;
using UAssetAPI.Kismet.Bytecode.Expressions;

namespace Molly.Smoke;

internal static class SteamTooltipAssetProbe
{
    public static void VerifyFallback(ModArchive output, bool live = false, Guid? session = null)
    {
        var entry = CookedPackage.Read(output.Read(DrgLobbyTooltipPatch.HeaderPath), output.Read(DrgLobbyTooltipPatch.ExportsPath));
        var code = Expressions(entry, "SetMetaData");
        if (!Calls(entry, code, "Conv_StringToText") || !Calls(entry, code, "Left") ||
            code.OfType<EX_StringConst>().Any(c => c.Value == "Error"))
            throw new InvalidDataException("Lobby tooltip labels or fallback are invalid.");

        var script = entry.Exports.OfType<FunctionExport>().Single(f => f.ObjectName.ToString() == "SetMetaData").ScriptBytecode;
        uint offset = 0;
        var positions = new Dictionary<KismetExpression, uint>(ReferenceEqualityComparer.Instance);
        foreach (var instruction in script)
            instruction.Visit(entry, ref offset, (expression, position) => positions[expression] = position);
        if (script.OfType<EX_Jump>().Single().CodeOffset != positions[script[^2]] ||
            script.OfType<EX_JumpIfNot>().First().CodeOffset != positions[script[Array.IndexOf(script, script.OfType<EX_Jump>().Single()) + 1]])
            throw new InvalidDataException("Invalid jump in the cooked tooltip.");

        if (Calls(entry, code, "DownloadImage") || entry.Exports.Any(item => item.ObjectName.ToString() == "MollyTitleImage"))
            throw new InvalidDataException("A legacy HTTP title image was packaged.");
        var requests = script.OfType<EX_Let>().Where(set =>
            set.Value.New.Path is [var field] && field.ToString() == DrgLobbyTitleRequest.PendingField).ToArray();
        if (session is { } id)
        {
            var construct = Expressions(entry, "Construct");
            if (!Calls(entry, construct, "GetActiveWidgetIndex") || !Calls(entry, construct, "SetActiveWidgetIndex") ||
                !construct.OfType<EX_LocalVirtualFunction>().Any(call =>
                    call.VirtualFunctionName.ToString() == "SetMetaData" && call.Parameters is [EX_NoObject]))
                throw new InvalidDataException("A stalled native metadata request can leave the tooltip loading.");
            if (requests is not [{ Expression: EX_StringConst { Value: "" } }, { Expression: EX_CallMath }] ||
                !code.OfType<EX_StringConst>().Any(c => c.Value == new LobbyTitleEndpoint(id).Prefix) ||
                !code.OfType<EX_InstanceVariable>().Any(v => v.Variable.New.Path is [var f] && f.ToString() == "Name_Label") ||
                script.OfType<EX_JumpIfNot>().Count() != 4 ||
                script.OfType<EX_JumpIfNot>().Skip(1).Any(branch => branch.CodeOffset != positions[script[^2]]))
                throw new InvalidDataException("The UE4SS title request or its fallback guards were lost.");
        }
        else if (requests.Length != 0)
            throw new InvalidDataException("An offline tooltip contains a live lookup.");

        if (entry.Imports.Any(import => import.ObjectName.ToString() is
                "LoadGameFromSlot" or "SaveGameToSlot" or "DoesSaveGameExist" or "SaveGame") ||
            entry.Exports.Any(export => export.ObjectName.ToString() == "MollyLobbyReply_C"))
            throw new InvalidDataException("Lobby title lookup must not touch the save system.");

        var graph = Expressions(entry, "ExecuteUbergraph_ITM_Modding_ToolTip_Entry");
        if (!Calls(entry, graph, "K2_RequestModMetaData") || !Calls(entry, graph, "GetCachedModioModMetaData"))
            throw new InvalidDataException("The stock mod.io metadata path was lost.");

        var selection = code.OfType<EX_SwitchValue>().SingleOrDefault(s => s.IndexTerm is EX_InstanceVariable);
        if (live != (selection is not null)) throw new InvalidDataException("Unexpected lookup mode.");
        if (selection is not null &&
            (selection.Cases is not [
                {
                    CaseIndexValueTerm: EX_StringConst { Value: "42" },
                    CaseTerm: EX_StringConst { Value: "First" }
                }] ||
            selection.Cases[0].NextOffset != positions[selection.DefaultTerm] ||
            selection.EndGotoOffset != positions[selection.DefaultTerm] + selection.DefaultTerm.GetSize(entry)))
            throw new InvalidDataException("The cooked profile title lookup is invalid.");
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
