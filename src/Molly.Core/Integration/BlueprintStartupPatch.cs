using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.FieldTypes;
using UAssetAPI.Kismet.Bytecode;
using UAssetAPI.Kismet.Bytecode.Expressions;
using UAssetAPI.UnrealTypes;
using static Molly.Core.Integration.UnrealImports;

namespace Molly.Core.Integration;

internal sealed record BlueprintInitializer(string ClassPath, bool IsSpaceRig)
{
    public static BlueprintInitializer FromAsset(string path, UAsset asset)
    {
        const string contentPrefix = "FSD/Content/";
        var initializerName = Path.GetFileNameWithoutExtension(path);
        bool isSpaceRig = initializerName.Equals("InitSpaceRig", StringComparison.OrdinalIgnoreCase);
        if (!path.StartsWith(contentPrefix, StringComparison.OrdinalIgnoreCase) ||
            (!isSpaceRig && !initializerName.Equals("InitCave", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException($"Invalid DRG Blueprint initializer path: {path}.");
        }

        var expectedClass = initializerName + "_C";
        var classes = asset.Exports.OfType<ClassExport>().Where(export => export.OuterIndex.Index == 0 &&
            export.ObjectName.ToString().Equals(expectedClass, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (classes.Length != 1)
        {
            throw new InvalidDataException($"The cooked initializer {path} does not export the expected class.");
        }

        var package = Path.ChangeExtension(path[contentPrefix.Length..], null).Replace('\\', '/');
        return new($"/Game/{package}.{classes[0].ObjectName}", isSpaceRig);
    }
}

internal static class BlueprintStartupPatch
{
    private const string EnginePackage = "/Script/Engine";
    private const string GamePackage = "/Script/FSD";
    private const string ControllerClass = "BP_PlayerControllerBase_C";

    public static (byte[] Header, byte[] Exports) Apply(
        byte[] uasset,
        byte[] uexp,
        IReadOnlyList<BlueprintInitializer> initializers)
    {
        if (initializers.Count == 0)
        {
            return (uasset, uexp);
        }

        var asset = CookedPackage.Read(uasset, uexp);
        var controller = asset.Exports.OfType<ClassExport>().SingleOrDefault(export =>
            export.OuterIndex.Index == 0 && export.ObjectName.ToString() == ControllerClass);
        if (controller is null || !controller.SuperIndex.IsImport() ||
            controller.SuperIndex.ToImport(asset) is not { } superclass ||
            superclass.ObjectName.ToString() != "FSDPlayerController" ||
            superclass.OuterIndex.ToImport(asset)?.ObjectName.ToString() != GamePackage)
        {
            throw UnsupportedController();
        }

        var controllerIndex = FPackageIndex.FromExport(asset.Exports.IndexOf(controller));
        var beginPlay = asset.Exports.OfType<FunctionExport>().SingleOrDefault(export =>
            export.OuterIndex.Index == controllerIndex.Index && export.ObjectName.ToString() == "ReceiveBeginPlay");
        if (beginPlay?.ScriptBytecode is not [
            EX_LocalFinalFunction { Parameters: [EX_IntConst] } dispatch,
            EX_Return { ReturnExpression: EX_Nothing },
            EX_EndOfScript
        ] original || !dispatch.StackNode.IsExport() ||
            dispatch.StackNode.ToExport(asset) is not FunctionExport graph ||
            graph.OuterIndex.Index != controllerIndex.Index ||
            graph.ObjectName.ToString() != "ExecuteUbergraph_BP_PlayerControllerBase")
        {
            throw UnsupportedController();
        }

        var owner = FPackageIndex.FromExport(asset.Exports.IndexOf(beginPlay));
        var engine = asset.ImportPackage(EnginePackage);
        var actor = engine.Class("Actor").Reference;
        var core = asset.ImportPackage(CorePackage);
        var classType = core.Class("Class").Reference;
        var transformType = core.ScriptStruct("Transform");
        var isLocalController = engine.Class("Controller").Function("IsLocalPlayerController");
        var system = engine.Class("KismetSystemLibrary");
        var loadClass = system.Function("LoadClassAsset_Blocking");
        var isValid = system.Function("IsValid");
        var math = engine.Class("KismetMathLibrary");
        var notBool = math.Function("Not_PreBool");
        var makeTransform = math.Function("MakeTransform");
        var gameplay = engine.Class("GameplayStatics");
        var findExisting = gameplay.Function("GetActorOfClass");
        var beginSpawn = gameplay.Function("BeginDeferredActorSpawnFromClass");
        var finishSpawn = gameplay.Function("FinishSpawningActor");

        var properties = new FProperty[]
        {
            new FClassProperty { PropertyClass = classType, MetaClass = actor }.AsLocal(asset, "MollyInitClass", "ClassProperty", 8),
            new FObjectProperty { PropertyClass = actor }.AsLocal(asset, "MollyInitActor", "ObjectProperty", 8),
            new FStructProperty { Struct = transformType }.AsLocal(asset, "MollyInitTransform", "StructProperty", 48)
        };
        if (beginPlay.LoadedProperties.Any(property => properties.Any(added => added.Name == property.Name)))
        {
            throw UnsupportedController();
        }

        beginPlay.LoadedProperties = [..beginPlay.LoadedProperties, ..properties];
        var classPointer = Pointer(properties[0].Name, owner);
        var actorPointer = Pointer(properties[1].Name, owner);
        var transformPointer = Pointer(properties[2].Name, owner);
        var spaceRigPointer = Pointer(Name(asset, "IsOnSpaceRig"), controller.SuperIndex);

        var script = new List<KismetExpression> { dispatch };
        var branches = new List<(KismetExpression Instruction, int Target)>();
        var skipRemoteController = new EX_JumpIfNot
        {
            BooleanExpression = new EX_FinalFunction { StackNode = isLocalController, Parameters = [] }
        };
        script.Add(skipRemoteController);

        script.Add(new EX_Let
        {
            Value = transformPointer,
            Variable = Local(transformPointer),
            Expression = Call(makeTransform, Vector(0), new EX_RotationConst { Value = new FRotator(0f, 0f, 0f) }, Vector(1))
        });

        var branchToCave = new EX_JumpIfNot { BooleanExpression = new EX_InstanceVariable { Variable = spaceRigPointer } };
        script.Add(branchToCave);
        foreach (var initializer in initializers.Where(initializer => initializer.IsSpaceRig).Distinct())
        {
            AppendInitializer(initializer);
        }

        var skipCave = new EX_Jump();
        script.Add(skipCave);
        branches.Add((branchToCave, script.Count));
        foreach (var initializer in initializers.Where(initializer => !initializer.IsSpaceRig).Distinct())
        {
            AppendInitializer(initializer);
        }

        branches.Add((skipCave, script.Count));
        branches.Add((skipRemoteController, script.Count));
        script.Add(original[1]);
        script.Add(original[2]);
        ApplyBranchOffsets(asset, script, branches);
        beginPlay.ScriptBytecode = script.ToArray();

        asset.Write(out var header, out var exports);
        using (header)
        using (exports)
        {
            if (exports is null)
            {
                throw new InvalidDataException("The generated DRG player controller did not include its export data.");
            }

            return (header.ToArray(), exports.ToArray());
        }

        void AppendInitializer(BlueprintInitializer initializer)
        {
            var path = new EX_StringConst();
            path.SetObject(initializer.ClassPath);
            var softClass = new EX_SoftObjectConst();
            softClass.SetObject(path);
            script.Add(new EX_LetObj { VariableExpression = Local(classPointer), AssignmentExpression = Call(loadClass, softClass) });

            var skipMissingClass = new EX_JumpIfNot { BooleanExpression = Call(isValid, Local(classPointer)) };
            script.Add(skipMissingClass);
            var skipDuplicate = new EX_JumpIfNot
            {
                BooleanExpression = Call(notBool, Call(isValid, Call(findExisting, new EX_Self(), Local(classPointer))))
            };
            script.Add(skipDuplicate);

            var collisions = new EX_ByteConst();
            collisions.SetObject((byte)1); // Always spawn, even if the neutral transform overlaps geometry.
            script.Add(new EX_LetObj
            {
                VariableExpression = Local(actorPointer),
                AssignmentExpression = Call(beginSpawn, new EX_Self(), Local(classPointer), Local(transformPointer), collisions, new EX_Self())
            });
            var skipFailedSpawn = new EX_JumpIfNot { BooleanExpression = Call(isValid, Local(actorPointer)) };
            script.Add(skipFailedSpawn);
            script.Add(Call(finishSpawn, Local(actorPointer), Local(transformPointer)));
            branches.Add((skipMissingClass, script.Count));
            branches.Add((skipDuplicate, script.Count));
            branches.Add((skipFailedSpawn, script.Count));
        }
    }

    private static void ApplyBranchOffsets(UAsset asset, List<KismetExpression> script,
        List<(KismetExpression Instruction, int Target)> branches)
    {
        var offsets = new uint[script.Count];
        for (var index = 1; index < offsets.Length; index++)
        {
            offsets[index] = checked(offsets[index - 1] + script[index - 1].GetSize(asset));
        }

        foreach (var (instruction, target) in branches)
        {
            if (instruction is EX_JumpIfNot conditional)
            {
                conditional.CodeOffset = offsets[target];
            }
            else if (instruction is EX_Jump jump)
            {
                jump.CodeOffset = offsets[target];
            }
        }
    }

    private static KismetPropertyPointer Pointer(FName name, FPackageIndex owner) =>
        new(new FFieldPath([name], owner));

    private static EX_LocalVariable Local(KismetPropertyPointer pointer) =>
        new() { Variable = pointer };

    private static EX_CallMath Call(FPackageIndex function, params KismetExpression[] arguments) =>
        new() { StackNode = function, Parameters = arguments };

    private static EX_VectorConst Vector(float value) =>
        new() { Value = new FVector(value, value, value) };

    private static InvalidDataException UnsupportedController() =>
        new("The DRG player controller uses an unsupported startup layout. Molly left this build unmodified.");
}
