using static Molly.Core.Steam.LobbyModLookup;
using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.FieldTypes;
using UAssetAPI.Kismet.Bytecode;
using UAssetAPI.Kismet.Bytecode.Expressions;
using UAssetAPI.UnrealTypes;
using static Molly.Core.Integration.DrgLobbyTooltipPatch;
using static Molly.Core.Integration.UnrealImports;

namespace Molly.Core.Integration;

// The game and helper exchange only Molly-owned, temporary slots. No credentials enter a Blueprint.
internal static class DrgLobbyLookup
{
    internal const string Callback = "MollyRefreshLobbyTitle";
    private const string Attempts = "MollyLookupAttempts";

    internal static KismetExpression[] Add(UAsset asset, FunctionExport metadata, ClassExport widget,
        EX_InstanceVariable announced, EX_Context label, EX_VirtualFunction setter, FPackageIndex toText)
    {
        var engine = asset.ImportPackage("/Script/Engine");
        var gameplay = engine.Class("GameplayStatics");
        var strings = engine.Class("KismetStringLibrary");
        var system = engine.Class("KismetSystemLibrary");
        var math = engine.Class("KismetMathLibrary");
        var exists = gameplay.Function("DoesSaveGameExist");
        var save = gameplay.Function("SaveGameToSlot");
        var load = gameplay.Function("LoadGameFromSlot");
        var concat = strings.Function("Concat_StrStr");
        var toInt = strings.Function("Conv_StringToInt");
        var toString = strings.Function("Conv_IntToString");
        var equals = strings.Function("EqualEqual_StrStr");
        var timer = system.Function("K2_SetTimer");
        var less = math.Function("Less_IntInt");
        var add = math.Function("Add_IntInt");
        var valid = system.Function("IsValid");
        var (replyClass, replyDefault) = AddReplyClass(asset, widget);
        var zero = FPackageIndex.FromRawIndex(0);
        var method = new FunctionExport(asset, new byte[8])
        {
            ObjectName = Name(asset, Callback), OuterIndex = metadata.OuterIndex,
            ClassIndex = metadata.ClassIndex, TemplateIndex = metadata.TemplateIndex,
            SuperIndex = zero, SuperStruct = zero, ObjectFlags = EObjectFlags.RF_Public,
            FunctionFlags = EFunctionFlags.FUNC_Public | EFunctionFlags.FUNC_BlueprintCallable,
            CreateBeforeCreateDependencies = [metadata.OuterIndex],
            Data = [], Children = [], LoadedProperties = [], Field = new UField { Next = zero }
        };
        var functionIndex = FPackageIndex.FromExport(asset.Exports.Count);
        asset.Exports.Add(method);
        widget.Children = [.. widget.Children, functionIndex];
        widget.FuncMap.Add(method.ObjectName, functionIndex);
        widget.CreateBeforeSerializationDependencies.Add(functionIndex);
        widget.LoadedProperties = [.. widget.LoadedProperties, new FGenericProperty().AsLocal(asset, Attempts, "IntProperty", 4)];
        metadata.RequireImports(functionIndex);
        method.RequireImports(functionIndex, toText, exists, save, load, concat, toInt, toString, equals,
            timer, less, add, valid, replyClass, replyDefault);
        var attempts = Field(Attempts, metadata.OuterIndex);
        var counter = new EX_InstanceVariable { Variable = attempts };
        var id = Call(toString, Call(toInt, announced));
        var request = Call(concat, Literal(SlotRoot + "/" + Request), id);
        var response = Call(concat, Literal(SlotRoot + "/" + Reply), id);
        var local = new FObjectProperty { PropertyClass = replyClass }.AsLocal(asset, "MollyReply", "ObjectProperty", 8);
        method.LoadedProperties = [local];
        var reply = new EX_LocalVariable { Variable = Field("MollyReply", functionIndex) };
        var title = new EX_InstanceVariable { Variable = Field("Title", replyClass) };
        var show = new EX_VirtualFunction
        {
            VirtualFunctionName = setter.VirtualFunctionName,
            Parameters = [Call(toText, new EX_Context
            {
                ObjectExpression = reply, ContextExpression = title,
                Offset = title.GetSize(asset), RValuePointer = title.Variable
            })]
        };

        // Only canonical positive integers reach slot names. Never concatenate host text into a path.
        var code = new List<KismetExpression>();
        var nonNumeric = Unless(Call(equals, announced, id));
        var nonPositive = Unless(Call(less, new EX_IntZero(), Call(toInt, announced)));
        var stopped = Unless(Call(exists, Literal(SlotRoot + "/" + Ready), new EX_IntZero()));
        var waiting = Unless(Call(exists, response, new EX_IntZero()));
        code.Add(new EX_LetObj { VariableExpression = reply, AssignmentExpression = new EX_DynamicCast
        {
            ClassPtr = replyClass, Target = Call(load, response, new EX_IntZero())
        } });
        var unavailable = Unless(Call(valid, reply));
        code.Add(new EX_Context { ObjectExpression = label.ObjectExpression, ContextExpression = show,
            Offset = show.GetSize(asset), RValuePointer = label.RValuePointer });
        var complete = new EX_Jump();
        code.Add(complete);

        waiting.CodeOffset = Offset();
        var missing = Unless(Call(exists, request, new EX_IntZero()));
        var queued = new EX_Jump();
        code.Add(queued);
        missing.CodeOffset = Offset();
        var failed = Unless(Call(save, new EX_ObjectConst { Value = replyDefault }, request, new EX_IntZero()));
        queued.CodeOffset = Offset();
        var expired = Unless(Call(less, counter, new EX_IntConst { Value = 20 }));
        code.Add(new EX_Let { Variable = counter, Value = attempts, Expression = Call(add, counter, new EX_IntOne()) });
        code.Add(Call(timer, new EX_Self(), Literal(Callback), new EX_FloatConst { Value = 0.25f },
            new EX_False(), new EX_FloatConst(), new EX_FloatConst()));
        complete.CodeOffset = nonNumeric.CodeOffset = nonPositive.CodeOffset = stopped.CodeOffset =
            unavailable.CodeOffset = failed.CodeOffset = expired.CodeOffset = Offset();
        code.Add(new EX_Return { ReturnExpression = new EX_Nothing() });
        code.Add(new EX_EndOfScript());
        method.ScriptBytecode = [.. code];
        return [new EX_Let { Variable = counter, Value = attempts, Expression = new EX_IntZero() },
            new EX_LocalFinalFunction { StackNode = functionIndex, Parameters = [] }];

        uint Offset() => code.Aggregate(0u, (offset, e) => checked(offset + e.GetSize(asset)));
        EX_JumpIfNot Unless(KismetExpression condition)
        {
            var jump = new EX_JumpIfNot { BooleanExpression = condition };
            code.Add(jump);
            return jump;
        }
        KismetPropertyPointer Field(string field, FPackageIndex owner) => new(new FFieldPath([Name(asset, field)], owner));
        static EX_CallMath Call(FPackageIndex target, params KismetExpression[] args) =>
            new() { StackNode = target, Parameters = args };
    }

    // A standalone USaveGame subclass with one string. Never load a DRG character or profile object.
    private static (FPackageIndex Class, FPackageIndex Default) AddReplyClass(UAsset asset, ClassExport widget)
    {
        var engine = asset.ImportPackage("/Script/Engine");
        var generated = engine.Class("BlueprintGeneratedClass").Reference;
        var parent = engine.Class("SaveGame").Reference;
        var template = DefaultObject("BlueprintGeneratedClass");
        var parentDefault = DefaultObject("SaveGame");
        var zero = FPackageIndex.FromRawIndex(0);
        var type = FPackageIndex.FromExport(asset.Exports.Count);
        var instance = FPackageIndex.FromExport(asset.Exports.Count + 1);
        asset.Exports.Add(new ClassExport(asset, [])
        {
            ObjectName = Name(asset, ReplyType), OuterIndex = zero, ClassIndex = generated, TemplateIndex = template,
            SuperIndex = parent, SuperStruct = parent, ObjectFlags = EObjectFlags.RF_Public | EObjectFlags.RF_Transactional,
            ClassFlags = EClassFlags.CLASS_Parsed | EClassFlags.CLASS_CompiledFromBlueprint | EClassFlags.CLASS_ReplicationDataIsSetUp,
            FuncMap = new(), Interfaces = [], ClassGeneratedBy = zero, ClassDefaultObject = instance,
            ClassWithin = widget.ClassWithin, ClassConfigName = widget.ClassConfigName, bCooked = true,
            Children = [], Data = [], ScriptBytecode = [], Field = new UField { Next = zero },
            LoadedProperties = [new FGenericProperty().AsLocal(asset, "Title", "StrProperty", 16)],
            SerializationBeforeSerializationDependencies = [parent, parentDefault],
            SerializationBeforeCreateDependencies = [generated, template], CreateBeforeCreateDependencies = [parent]
        });
        asset.Exports.Add(new NormalExport(asset, [])
        {
            ObjectName = Name(asset, "Default__" + ReplyType), ClassIndex = type, OuterIndex = zero,
            TemplateIndex = parentDefault, SuperIndex = zero, Data = [],
            ObjectFlags = EObjectFlags.RF_Public | EObjectFlags.RF_ClassDefaultObject | EObjectFlags.RF_ArchetypeObject,
            SerializationBeforeCreateDependencies = [type, parentDefault]
        });
        return (type, instance);

        FPackageIndex DefaultObject(string name) => asset.AddImport(new Import(Name(asset, "/Script/Engine"),
            Name(asset, name), engine.Reference, Name(asset, "Default__" + name), false));
    }
}
