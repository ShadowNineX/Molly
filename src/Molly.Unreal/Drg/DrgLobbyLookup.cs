using System.Globalization;
using Molly.Unreal.Blueprints;
using Molly.Unreal.Runtime;
using UAssetAPI.Kismet.Bytecode;

namespace Molly.Unreal.Drg;

internal static class DrgLobbyLookup
{
    // Match canonical IDs only. A host-provided plain name or an unknown ID keeps its bounded fallback.
    internal static KismetExpression Resolve(BlueprintFunction function, KismetExpression announced,
        IEnumerable<DrgModEntry> mods, KismetExpression fallback)
    {
        var names = mods.Where(mod => mod.ModIoId is > 0 and <= int.MaxValue)
            .Select(mod => (Id: mod.ModIoId!.Value.ToString(CultureInfo.InvariantCulture),
                Name: LobbyTitleResolver.CleanTitle(mod.Name)))
            .Where(mod => mod.Name.Length > 0)
            .DistinctBy(mod => mod.Id)
            .Take(LobbyTitleResolver.Capacity)
            .ToDictionary(mod => mod.Id, mod => mod.Name);
        return names.Count == 0 ? fallback : function.SelectString(announced, names, fallback);
    }
}
