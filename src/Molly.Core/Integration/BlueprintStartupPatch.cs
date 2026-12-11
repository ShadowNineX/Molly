using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.FieldTypes;
using UAssetAPI.Kismet.Bytecode;
using UAssetAPI.Kismet.Bytecode.Expressions;
using UAssetAPI.UnrealTypes;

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
    private const string CorePackage = "/Script/CoreUObject";
    private const string EnginePackage = "/Script/Engine";
    private const string GamePackage = "/Script/FSD";
    private const string ControllerClass = "BP_PlayerControllerBase_C";
    private const string ClassImport = "Class";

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
        FPackageIndex ImportType(string package, string type, string name)
        {
            var packageIndex = FindOrAddImport(asset, CorePackage, "Package", FPackageIndex.FromRawIndex(0), package);
            return FindOrAddImport(asset, CorePackage, type, packageIndex, name);
        }
        FPackageIndex ImportFunction(string className, string name) =>
            FindOrAddImport(asset, CorePackage, "Function", ImportType(EnginePackage, ClassImport, className), name);

        var actor = ImportType(EnginePackage, ClassImport, "Actor");
        var classType = ImportType(CorePackage, ClassImport, "Class");
        var transformType = ImportType(CorePackage, "ScriptStruct", "Transform");
        var isLocalController = ImportFunction("Controller", "IsLocalPlayerController");
        var loadClass = ImportFunction("KismetSystemLibrary", "LoadClassAsset_Blocking");
        var isValid = ImportFunction("KismetSystemLibrary", "IsValid");
        var notBool = ImportFunction("KismetMathLibrary", "Not_PreBool");
        var makeTransform = ImportFunction("KismetMathLibrary", "MakeTransform");
        var findExisting = ImportFunction("GameplayStatics", "GetActorOfClass");
        var beginSpawn = ImportFunction("GameplayStatics", "BeginDeferredActorSpawnFromClass");
        var finishSpawn = ImportFunction("GameplayStatics", "FinishSpawningActor");

        var properties = new FProperty[]
        {
            new FClassProperty { PropertyClass = classType, MetaClass = actor },
            new FObjectProperty { PropertyClass = actor },
            new FStructProperty { Struct = transformType }
        };
        ConfigureProperty(asset, properties[0], "MollyInitClass", "ClassProperty", 8);
        ConfigureProperty(asset, properties[1], "MollyInitActor", "ObjectProperty", 8);
        ConfigureProperty(asset, properties[2], "MollyInitTransform", "StructProperty", 48);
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

    private static void ConfigureProperty(UAsset asset, FProperty property, string name, string type, int size)
    {
        property.Name = Name(asset, name);
        property.SerializedType = Name(asset, type);
        property.Flags = EObjectFlags.RF_Public;
        property.ArrayDim = (EArrayDim)1;
        property.ElementSize = size;
        property.RepNotifyFunc = Name(asset, "None");
        property.BlueprintReplicationCondition = ELifetimeCondition.COND_None;
    }

    private static FPackageIndex FindOrAddImport(
        UAsset asset,
        string classPackage,
        string className,
        FPackageIndex outer,
        string objectName)
    {
        for (var index = 0; index < asset.Imports.Count; index++)
        {
            var import = asset.Imports[index];
            if (import.OuterIndex.Index == outer.Index && import.ClassPackage.ToString() == classPackage &&
                import.ClassName.ToString() == className && import.ObjectName.ToString() == objectName)
            {
                return FPackageIndex.FromImport(index);
            }
        }

        return asset.AddImport(new Import(Name(asset, classPackage), Name(asset, className), outer, Name(asset, objectName), false));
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

    private static FName Name(UAsset asset, string value) =>
        new(asset, asset.AddNameReference(new FString(value)));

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
