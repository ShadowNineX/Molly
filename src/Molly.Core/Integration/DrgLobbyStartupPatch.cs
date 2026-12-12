using Molly.Core.Steam;
using UAssetAPI.ExportTypes;
using UAssetAPI.Kismet.Bytecode;
using UAssetAPI.Kismet.Bytecode.Expressions;

namespace Molly.Core.Integration;

internal static class DrgLobbyStartupPatch
{
    private const string Package = "FSD/Content/Game/BP_GameInstance";
    internal const string HeaderPath = Package + CookedPackage.AssetExtension;
    internal const string ExportsPath = Package + CookedPackage.ExportsExtension;

    // Older PAKs and mods with their own game instance must not opt in by accident.
    internal static bool IsInstalled(ModArchive archive)
    {
        if (!archive.Contains(HeaderPath) || !archive.Contains(ExportsPath)) return false;
        var asset = CookedPackage.Read(archive.Read(HeaderPath), archive.Read(ExportsPath));
        var init = asset.Exports.OfType<FunctionExport>().SingleOrDefault(f => f.ObjectName.ToString() == "ReceiveInit");
        return init?.ScriptBytecode is [
            EX_LocalFinalFunction dispatch, EX_JumpIfNot { BooleanExpression: EX_CallMath guard } skip,
            EX_CallMath launch, EX_Return, EX_EndOfScript] &&
            skip.CodeOffset == dispatch.GetSize(asset) + skip.GetSize(asset) + launch.GetSize(asset) &&
            IsLinkCall(guard, "CanLaunchURL") && IsLinkCall(launch, "LaunchURL");

        bool IsLinkCall(EX_CallMath call, string function) =>
            call.StackNode.IsImport() && call.StackNode.ToImport(asset) is { } import && import.ObjectName.ToString() == function &&
            import.OuterIndex.ToImport(asset)?.ObjectName.ToString() == "KismetSystemLibrary" &&
            call.Parameters is [EX_StringConst uri] && uri.Value == SteamModListReporter.LobbyUri;
    }

    // ReceiveInit runs once for the game, unlike the player controller created on map changes.
    internal static (byte[] Header, byte[] Exports) Apply(ModArchive stock)
    {
        var asset = CookedPackage.Read(stock.Read(HeaderPath), stock.Read(ExportsPath));
        var init = asset.Exports.OfType<FunctionExport>().Single(f => f.ObjectName.ToString() == "ReceiveInit");
        if (init.OuterIndex.ToExport(asset) is not ClassExport owner || owner.ObjectName.ToString() != "BP_GameInstance_C" ||
            owner.SuperIndex.ToImport(asset)?.ObjectName.ToString() != "FSDGameInstance" ||
            init.ScriptBytecode is not [
                EX_LocalFinalFunction { Parameters: [EX_IntConst] } dispatch,
                EX_Return { ReturnExpression: EX_Nothing } done, EX_EndOfScript end])
            throw new InvalidDataException("DRG uses an unsupported game startup layout.");

        var system = asset.ImportPackage("/Script/Engine").Class("KismetSystemLibrary");
        var canLaunch = system.Function("CanLaunchURL");
        var launch = system.Function("LaunchURL");
        init.RequireImports(canLaunch, launch);
        var uri = new EX_StringConst();
        uri.SetObject(SteamModListReporter.LobbyUri);
        var skip = new EX_JumpIfNot
        {
            BooleanExpression = new EX_CallMath { StackNode = canLaunch, Parameters = [uri] }
        };
        var start = new EX_CallMath { StackNode = launch, Parameters = [uri] };
        skip.CodeOffset = checked(dispatch.GetSize(asset) + skip.GetSize(asset) + start.GetSize(asset));
        init.ScriptBytecode = [dispatch, skip, start, done, end];

        asset.Write(out var header, out var exports);
        using (header)
        using (exports)
        {
            if (exports is null) throw new InvalidDataException("Missing game startup exports.");
            return (header.ToArray(), exports.ToArray());
        }
    }
}
