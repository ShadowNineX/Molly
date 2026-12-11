using CUE4Parse.UE4.AssetRegistry;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.Versions;
using Molly.Core.Integration;
using Molly.Core.Profiles;
using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.Kismet.Bytecode;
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
        var knownCalls = ReadAsset(
            stock.Read(serverRow + CookedPackage.AssetExtension), stock.Read(serverRow + CookedPackage.ExportsExtension));
        var editorAsset = ReadAsset(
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
            WriteInitializer(writer, header, exports, spaceRig, "MollyBlueprintRigProbe");
            WriteInitializer(writer, header, exports, cave, "MollyBlueprintCaveProbe");
            writer.WriteIndex();
        }

        var profile = new ModProfile("Blueprint runtime probe", stockPath,
            [new ProfileMod(Guid.NewGuid(), "Blueprint probe", sourcePak)]);
        var output = Path.Combine(workDirectory, DrgPackageBuilder.OutputFileName);
        var result = new DrgPackageBuilder().Build(stockPath, profile, output);

        using var pack = ModArchive.Open(output);
        if (result.BlueprintInitializerCount != 2 || pack.Read(ControllerExports).SequenceEqual(stock.Read(ControllerExports)))
            throw new InvalidDataException("The generated package is missing its patched Blueprint controller.");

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

    private static void WriteInitializer(PakWriter writer, byte[] header, byte[] exports, string initializer, string slot)
    {
        var asset = ReadAsset(header, exports);
        var names = asset.GetNameMapIndexList();
        for (var index = 0; index < names.Count; index++)
        {
            var name = names[index].ToString();
            var renamed = name.Replace($"/Game/GameElements/Drone/{TemplateName}", $"/Game/{ProbeDirectory}/{initializer}", StringComparison.Ordinal)
                .Replace(TemplateName, initializer, StringComparison.Ordinal);
            if (name != renamed) asset.SetNameReference(index, new FString(renamed));
        }

        var gameplayStatics = ImportType(asset, "/Script/Engine", "GameplayStatics");
        var createSave = AddImport(asset, "Function", gameplayStatics, "CreateSaveGameObject");
        var saveSlot = AddImport(asset, "Function", gameplayStatics, "SaveGameToSlot");
        var saveClass = new EX_ObjectConst();
        saveClass.SetObject(ImportType(asset, "/Script/FSD", "FSDSaveGame"));
        var slotName = new EX_StringConst();
        slotName.SetObject(slot);
        var beginPlay = asset.Exports.OfType<FunctionExport>().Single(function => function.ObjectName.ToString() == "ReceiveBeginPlay");
        // A unique slot in the isolated runtime user directory proves this actor actually began play.
        beginPlay.ScriptBytecode =
        [
            Call(saveSlot, Call(createSave, saveClass), slotName, new EX_IntZero()),
            new EX_Return { ReturnExpression = new EX_Nothing() },
            new EX_EndOfScript(),
        ];

        asset.Write(out var markerHeader, out var markerExports);
        using (markerHeader)
        using (markerExports)
        {
            if (markerExports is null) throw new InvalidDataException("The Blueprint probe is missing its split exports.");
            var target = $"fsd/content/gameelements/drone/{ProbeFolder}/{initializer}";
            writer.WriteFile(target + CookedPackage.AssetExtension, markerHeader.ToArray());
            writer.WriteFile(target + CookedPackage.ExportsExtension, markerExports.ToArray());
        }
    }

    private static UAsset ReadAsset(byte[] header, byte[] exports)
    {
        using var joined = new MemoryStream();
        joined.Write(header);
        joined.Write(exports);
        joined.Position = 0;
        using var reader = new AssetBinaryReader(joined);
        return new UAsset(reader, EngineVersion.VER_UE4_27, useSeparateBulkDataFiles: true);
    }

    private static FPackageIndex ImportType(UAsset asset, string package, string type) =>
        AddImport(asset, "Class", AddImport(asset, "Package", FPackageIndex.FromRawIndex(0), package), type);

    private static FPackageIndex AddImport(UAsset asset, string type, FPackageIndex outer, string name)
    {
        var existing = asset.Imports.FindIndex(import => import.OuterIndex.Index == outer.Index &&
            import.ClassName.ToString() == type && import.ObjectName.ToString() == name);
        if (existing >= 0) return FPackageIndex.FromImport(existing);

        FName Name(string value) => new(asset, asset.AddNameReference(new FString(value)));
        return asset.AddImport(new Import(Name("/Script/CoreUObject"), Name(type), outer, Name(name), false));
    }

    private static EX_CallMath Call(FPackageIndex function, params KismetExpression[] arguments) =>
        new() { StackNode = function, Parameters = arguments };
}
