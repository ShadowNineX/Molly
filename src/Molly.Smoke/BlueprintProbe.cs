using CUE4Parse.UE4.AssetRegistry;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.Versions;
using Molly.Core.Integration;
using Molly.Core.Profiles;
using Molly.Unreal;
using Molly.Unreal.Blueprints;
using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.Kismet.Bytecode.Expressions;
using UAssetAPI.UnrealTypes;

namespace Molly.Smoke;

internal static class BlueprintProbe
{
    private const string TemplatePath = "FSD/Content/GameElements/Drone/BP_BoscoStateDisplay";
    private const string TemplateName = "BP_BoscoStateDisplay";
    private const string ProbeFolder = "MollyProbe";
    private const string ProbeDirectory = "GameElements/Drone/" + ProbeFolder;
    private const string ControllerExports = "FSD/Content/Game/BP_PlayerControllerBase" + CookedPackage.ExportsExtension;

    public static void VerifyServerNameEditor(ModArchive stock, ModArchive built)
    {
        const string editor = "FSD/Content/UI/Menu_Options/Options_GameServerName";
        const string serverRow = "FSD/Content/UI/Menu_ServerList/ITM_ServerList_Entry";
        var knownCalls = CookedPackage.Read(
            stock.Read(serverRow + CookedPackage.AssetExtension), stock.Read(serverRow + CookedPackage.ExportsExtension));
        var editorAsset = CookedPackage.Read(
            built.Read(editor + CookedPackage.AssetExtension), built.Read(editor + CookedPackage.ExportsExtension));
        var nativeSelect = knownCalls.Imports.Single(import => import.ObjectName.ToString() == "SelectString");
        var patchedSelect = editorAsset.Imports.Single(import => import.ObjectName.ToString() == "SelectString");
        if (nativeSelect.OuterIndex.ToImport(knownCalls)?.ObjectName.ToString() !=
            patchedSelect.OuterIndex.ToImport(editorAsset)?.ObjectName.ToString())
        {
            throw new InvalidDataException("Molly’s server-name editor could not resolve the stock string selection function.");
        }
    }

    public static string BuildAndVerify(ModArchive stock, string stockPath, string workDirectory)
    {
        const string spaceRig = "InitSpaceRig";
        const string cave = "InitCave";
        var sourcePak = Path.Combine(workDirectory, "blueprint-probe-input.pak");
        using (var stream = File.Open(sourcePak, FileMode.CreateNew, FileAccess.Write))
        using (var builder = new PakBuilder())
        using (var writer = builder.Writer(stream, PakVersion.V11))
        {
            var header = stock.Read(TemplatePath + CookedPackage.AssetExtension);
            var exports = stock.Read(TemplatePath + CookedPackage.ExportsExtension);
            WriteInitializer(writer, header, exports, spaceRig);
            WriteInitializer(writer, header, exports, cave);
            writer.WriteIndex();
        }

        var profile = new ModProfile("Blueprint runtime probe", stockPath,
            [new ProfileMod(Guid.NewGuid(), "Blueprint probe", sourcePak)]);
        var output = Path.Combine(workDirectory, DrgPackageBuilder.OutputFileName);
        var result = new DrgPackageBuilder().Build(stockPath, profile, output);

        using var pack = ModArchive.Open(output);
        if (result.BlueprintInitializerCount != 2 || pack.Read(ControllerExports).SequenceEqual(stock.Read(ControllerExports)))
            throw new InvalidDataException("The generated package is missing its patched Blueprint controller.");

        var controller = CookedPackage.Read(pack.Read(Path.ChangeExtension(ControllerExports, ".uasset")), pack.Read(ControllerExports));
        var beginPlay = controller.Exports.OfType<FunctionExport>().Single(fn => fn.ObjectName.ToString() == "ReceiveBeginPlay");
        var dependencies = beginPlay.CreateBeforeSerializationDependencies.Select(reference => reference.Index).ToHashSet();
        var missing = new HashSet<string>();
        uint offset = 0;
        foreach (var instruction in beginPlay.ScriptBytecode)
            instruction.Visit(controller, ref offset, (expression, _) =>
            {
                if (expression is EX_FinalFunction call && call.StackNode.IsImport() && !dependencies.Contains(call.StackNode.Index))
                    missing.Add(call.StackNode.ToImport(controller).ObjectName.ToString());
            });
        if (missing.Count > 0)
            throw new InvalidDataException("Missing startup dependencies for " + string.Join(", ", missing));
        BlueprintPackage.Edit(controller).EditFunction("ReceiveBeginPlay", _ => { });

        var versions = new VersionContainer(EGame.GAME_UE4_27);
        using var registryBytes = new FByteArchive("AssetRegistry.bin", pack.Read("FSD/AssetRegistry.bin"), versions);
        var registry = new FAssetRegistryState(registryBytes);
        var packages = registry.PreallocatedAssetDataBuffers.Select(asset => asset.PackageName.ToString()).ToHashSet(StringComparer.Ordinal);
        foreach (var initializer in new[] { spaceRig, cave })
        {
            var path = $"FSD/Content/{ProbeDirectory}/{initializer}";
            if (!pack.Paths.Contains(path + CookedPackage.AssetExtension, StringComparer.Ordinal) ||
                !pack.Paths.Contains(path + CookedPackage.ExportsExtension, StringComparer.Ordinal))
            {
                throw new InvalidDataException($"The generated PAK did not match stock directory casing for {initializer}.");
            }

            if (!packages.Contains($"/Game/{ProbeDirectory}/{initializer}"))
                throw new InvalidDataException($"The generated registry is missing the {initializer} probe package.");
        }

        return output;
    }

    private static void WriteInitializer(PakWriter writer, byte[] header, byte[] exports, string initializer)
    {
        var asset = CookedPackage.Read(header, exports);
        var names = asset.GetNameMapIndexList();
        for (var index = 0; index < names.Count; index++)
        {
            var name = names[index].ToString();
            var renamed = name.Replace($"/Game/GameElements/Drone/{TemplateName}", $"/Game/{ProbeDirectory}/{initializer}", StringComparison.Ordinal)
                .Replace(TemplateName, initializer, StringComparison.Ordinal);
            if (name != renamed) asset.SetNameReference(index, new FString(renamed));
        }

        // This fixture only checks packaging and discovery. Even if run, it must never write a save.
        var marker = BlueprintPackage.Edit(asset)
            .EditFunction("ReceiveBeginPlay", function =>
                function.Script = [new EX_Return { ReturnExpression = new EX_Nothing() }, new EX_EndOfScript()])
            .Write();
        var target = $"fsd/content/gameelements/drone/{ProbeFolder}/{initializer}";
        writer.WriteFile(target + CookedPackage.AssetExtension, marker.Header);
        writer.WriteFile(target + CookedPackage.ExportsExtension, marker.Exports);
    }
}
