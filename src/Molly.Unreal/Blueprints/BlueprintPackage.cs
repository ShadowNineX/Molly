using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.Kismet.Bytecode;
using UAssetAPI.Kismet.Bytecode.Expressions;
using UAssetAPI.UnrealTypes;

namespace Molly.Unreal.Blueprints;

/// <summary>Edits split cooked UE4.27 Blueprints in memory and writes both package parts together.</summary>
public sealed class BlueprintPackage
{
    private readonly UAsset _asset;

    private BlueprintPackage(UAsset asset) => _asset = asset;

    public static BlueprintPackage Open(ModArchive archive, string packagePath) =>
        Read(archive.Read(packagePath + CookedPackage.AssetExtension), archive.Read(packagePath + CookedPackage.ExportsExtension));

    public static BlueprintPackage Read(byte[] header, byte[] exports) => new(CookedPackage.Read(header, exports));

    public static BlueprintPackage Edit(UAsset asset) => new(asset);

    public BlueprintPackage EditFunction(string name, Action<BlueprintFunction> edit)
    {
        var functions = _asset.Exports.OfType<FunctionExport>()
            .Where(item => item.ObjectName.ToString() == name).Take(2).ToArray();
        if (functions is not [{ ScriptBytecode.Length: > 0 } export])
            throw new InvalidDataException($"Expected one cooked Blueprint function named {name}.");

        var function = new BlueprintFunction(_asset, export);
        edit(function);
        function.Commit();
        return this;
    }

    public (byte[] Header, byte[] Exports) Write()
    {
        _asset.Write(out var header, out var exports);
        using (header)
        using (exports)
        {
            if (exports is null) throw new InvalidDataException("A split Blueprint package must include its export data.");
            return (header.ToArray(), exports.ToArray());
        }
    }
}

/// <summary>Builds typed Kismet calls and preserves jumps to surviving statements across an edit.</summary>
public sealed class BlueprintFunction
{
    private readonly UAsset _asset;
    private readonly FunctionExport _export;
    private readonly List<(KismetExpression Source, KismetExpression Destination, Action<uint> Set)> _branches = [];

    internal BlueprintFunction(UAsset asset, FunctionExport export)
    {
        _asset = asset;
        _export = export;
        Script = export.ScriptBytecode;
        var targets = Offsets().ToDictionary(item => item.Value, item => item.Key);
        foreach (var statement in Script)
        {
            switch (statement)
            {
                case EX_Jump jump:
                    _branches.Add((jump, Target(jump.CodeOffset), value => jump.CodeOffset = value));
                    break;
                case EX_JumpIfNot condition:
                    _branches.Add((condition, Target(condition.CodeOffset), value => condition.CodeOffset = value));
                    break;
                case EX_PushExecutionFlow push:
                    _branches.Add((push, Target(push.PushingAddress), value => push.PushingAddress = value));
                    break;
            }
        }

        // ExecuteUbergraph callers pass byte offsets to a computed jump in the graph.
        if (Script[0] is EX_ComputedJump)
        {
            var graph = FPackageIndex.FromExport(asset.Exports.IndexOf(export));
            var callers = asset.Exports.OfType<FunctionExport>().SelectMany(fn => fn.ScriptBytecode.OfType<EX_LocalFinalFunction>())
                .Where(call => call.StackNode.Index == graph.Index).ToArray();
            if (callers.Length == 0) throw Unsupported();
            foreach (var caller in callers)
            {
                if (caller.Parameters is not [EX_IntConst { Value: >= 0 } entry]) throw Unsupported();
                _branches.Add((caller, Target((uint)entry.Value), value => entry.Value = checked((int)value)));
            }
        }

        KismetExpression Target(uint offset) => targets.TryGetValue(offset, out var node) ? node : throw Unsupported();
    }

    public KismetExpression[] Script { get; set; }

    internal UAsset Asset => _asset;
    internal FunctionExport Export => _export;

    internal EX_JumpIfNot Unless(KismetExpression condition, KismetExpression destination)
    {
        var branch = new EX_JumpIfNot { BooleanExpression = condition };
        _branches.Add((branch, destination, offset => branch.CodeOffset = offset));
        return branch;
    }

    public bool Targets(KismetExpression branch, KismetExpression destination) =>
        _branches.Any(item => ReferenceEquals(item.Source, branch) && ReferenceEquals(item.Destination, destination));

    public BlueprintLibrary Library(string name, string package = "/Script/Engine") =>
        new(_export, _asset.ImportPackage(package).Class(name));

    public string? ImportName(FPackageIndex reference) =>
        reference.IsImport() ? reference.ToImport(_asset)?.ObjectName.ToString() : null;

    public EX_InstanceVariable Instance(string name, string propertyType)
    {
        if (_export.OuterIndex.ToExport(_asset) is not ClassExport owner ||
            !owner.LoadedProperties.Any(p => p.Name.ToString() == name && p.SerializedType.ToString() == propertyType))
            throw new InvalidDataException($"Expected a {propertyType} named {name} on the Blueprint class.");

        return new EX_InstanceVariable
        {
            Variable = Pointer(UnrealImports.Name(_asset, name), _export.OuterIndex)
        };
    }

    public void SetArgument(EX_Context context, int index, KismetExpression value)
    {
        var arguments = context.ContextExpression switch
        {
            EX_FinalFunction call => call.Parameters,
            EX_VirtualFunction call => call.Parameters,
            _ => throw Unsupported()
        };
        arguments[index] = value;
        context.Offset = context.ContextExpression.GetSize(_asset);
    }

    public static KismetPropertyPointer Pointer(FName name, FPackageIndex owner) =>
        new(new FFieldPath([name], owner));

    public static EX_LocalVariable Local(KismetPropertyPointer pointer) =>
        new() { Variable = pointer };

    public static EX_CallMath Call(FPackageIndex function, params KismetExpression[] arguments) =>
        new() { StackNode = function, Parameters = arguments };

    public static EX_VectorConst Vector(float value) =>
        new() { Value = new FVector(value, value, value) };

    public static KismetExpression Literal(string value)
    {
        KismetExpression literal = value.All(char.IsAscii) ? new EX_StringConst() : new EX_UnicodeStringConst();
        literal.SetObject(value);
        return literal;
    }

    public EX_SwitchValue SelectString(KismetExpression key, IReadOnlyDictionary<string, string> choices,
        KismetExpression fallback)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(choices.Count, ushort.MaxValue);
        return new EX_SwitchValue
        {
            IndexTerm = key,
            Cases = choices.Select(item => new FKismetSwitchCase(Literal(item.Key), 0, Literal(item.Value))).ToArray(),
            DefaultTerm = fallback
        };
    }

    internal void Commit()
    {
        var offsets = Offsets();
        foreach (var (_, target, set) in _branches)
        {
            if (!offsets.TryGetValue(target, out var position)) throw Unsupported();
            set(position);
        }

        uint offset = 0;
        foreach (var statement in Script)
            statement.Visit(_asset, ref offset, RelocateSwitch);

        _export.ScriptBytecode = Script;
    }

    private void RelocateSwitch(KismetExpression expression, uint position)
    {
        if (expression is not EX_SwitchValue select) return;

        // The same fallback expression can appear at a different address in another switch.
        // Measure each switch independently, including those read from an existing package.
        var positions = new Dictionary<KismetExpression, uint>(ReferenceEqualityComparer.Instance);
        select.Visit(_asset, ref position, (term, offset) => positions[term] = offset);
        select.EndGotoOffset = position;
        var next = positions[select.DefaultTerm];
        for (int i = select.Cases.Length - 1; i >= 0; i--)
        {
            select.Cases[i].NextOffset = next;
            next = positions[select.Cases[i].CaseIndexValueTerm];
        }
    }

    private Dictionary<KismetExpression, uint> Offsets()
    {
        var offsets = new Dictionary<KismetExpression, uint>(ReferenceEqualityComparer.Instance);
        uint offset = 0;
        foreach (var statement in Script)
        {
            offsets.Add(statement, offset);
            offset = checked(offset + statement.GetSize(_asset));
        }
        return offsets;
    }

    private InvalidDataException Unsupported() => new($"Invalid branch target or call in {_export.ObjectName}.");
}

public readonly struct BlueprintLibrary
{
    private readonly FunctionExport _function;
    private readonly UnrealImports.ImportedClass _class;

    internal BlueprintLibrary(FunctionExport function, UnrealImports.ImportedClass library)
    {
        _function = function;
        _class = library;
    }

    public EX_CallMath Call(string name, params KismetExpression[] arguments)
    {
        var reference = _class.Function(name);
        _function.RequireImports(reference);
        return BlueprintFunction.Call(reference, arguments);
    }
}
