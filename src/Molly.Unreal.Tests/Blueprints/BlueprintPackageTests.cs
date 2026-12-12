using Molly.Unreal.Blueprints;
using UAssetAPI.ExportTypes;
using UAssetAPI.Kismet.Bytecode;
using UAssetAPI.Kismet.Bytecode.Expressions;
using UAssetAPI.UnrealTypes;
using static Molly.Unreal.Blueprints.BlueprintFunction;
using static Molly.Unreal.Tests.Blueprints.BlueprintFixture;

namespace Molly.Unreal.Tests.Blueprints;

public sealed class BlueprintPackageTests
{
    [Fact]
    public void EditsReuseLibraryDependenciesAndKeepBranchDestinations()
    {
        var jump = new EX_Jump();
        var conditional = new EX_JumpIfNot { BooleanExpression = new EX_True() };
        var exit = new EX_Return { ReturnExpression = new EX_Nothing() };
        var (asset, function) = Package(conditional, jump, exit, new EX_EndOfScript());
        conditional.CodeOffset = conditional.GetSize(asset);
        jump.CodeOffset = conditional.CodeOffset + jump.GetSize(asset);
        var package = BlueprintPackage.Edit(asset);

        var edited = package.EditFunction("Run", fn =>
        {
            Assert.True(fn.Targets(conditional, jump));
            Assert.True(fn.Targets(jump, exit));
            var strings = fn.Library("KismetStringLibrary");
            fn.Script = [conditional, strings.Call("Trim", Literal("one")), jump,
                strings.Call("Trim", Literal("two")), exit, new EX_EndOfScript()];
        });

        Assert.Same(package, edited);
        var calls = function.ScriptBytecode.OfType<EX_CallMath>().ToArray();
        Assert.Equal(2, calls.Length);
        Assert.Equal(calls[0].StackNode.Index, calls[1].StackNode.Index);
        Assert.Equal("Trim", Assert.Single(function.CreateBeforeSerializationDependencies).ToImport(asset).ObjectName.ToString());
        Assert.Equal(conditional.GetSize(asset) + calls[0].GetSize(asset), conditional.CodeOffset);
        Assert.Equal(conditional.CodeOffset + jump.GetSize(asset) + calls[1].GetSize(asset), jump.CodeOffset);
    }

    [Fact]
    public void InsertingAnInstructionRelocatesBothUbergraphEntriesAndExecutionFlow()
    {
        var computed = new EX_ComputedJump { CodeOffsetExpression = new EX_IntZero() };
        var push = new EX_PushExecutionFlow();
        var exit = new EX_Nothing();
        var (asset, _) = Package(computed, push, exit, new EX_EndOfScript());
        push.PushingAddress = computed.GetSize(asset) + push.GetSize(asset);
        var entry = new EX_IntConst { Value = checked((int)push.PushingAddress) };
        asset.Exports.Add(new FunctionExport
        {
            ObjectName = UnrealImports.Name(asset, "Start"),
            ScriptBytecode = [new EX_LocalFinalFunction { StackNode = FPackageIndex.FromExport(0), Parameters = [entry] },
                new EX_EndOfScript()]
        });

        var inserted = Literal("padding");
        BlueprintPackage.Edit(asset).EditFunction("Run", fn => fn.Script = [computed, push, inserted, exit, new EX_EndOfScript()]);

        var expected = computed.GetSize(asset) + push.GetSize(asset) + inserted.GetSize(asset);
        Assert.Equal(expected, push.PushingAddress);
        Assert.Equal(checked((int)expected), entry.Value);
    }

    [Fact]
    public void StringSelectionUsesUnicodeAndResolvesEveryCaseAndDefaultOffset()
    {
        var (asset, function) = Package(new EX_EndOfScript());
        var fallback = Literal("unknown");
        BlueprintPackage.Edit(asset).EditFunction("Run", fn =>
        {
            var names = new Dictionary<string, string> { ["123"] = "Dvärg", ["456"] = "Dwarf" };
            fn.Script = [fn.SelectString(Literal("id"), names, fallback), new EX_EndOfScript()];
        });

        var select = Assert.IsType<EX_SwitchValue>(function.ScriptBytecode[0]);
        Assert.Equal("Dvärg", Assert.IsType<EX_UnicodeStringConst>(select.Cases[0].CaseTerm).Value);
        Assert.Equal("Dwarf", Assert.IsType<EX_StringConst>(select.Cases[1].CaseTerm).Value);
        Assert.Same(fallback, select.DefaultTerm);
        var positions = new Dictionary<KismetExpression, uint>(ReferenceEqualityComparer.Instance);
        uint offset = 0;
        select.Visit(asset, ref offset, (term, position) => positions[term] = position);
        Assert.Equal(positions[select.Cases[1].CaseIndexValueTerm], select.Cases[0].NextOffset);
        Assert.Equal(positions[fallback], select.Cases[1].NextOffset);
        Assert.Equal(offset, select.EndGotoOffset);
    }

    [Fact]
    public void ReeditingRelocatesExistingSwitchesEvenWhenTheyShareAFallback()
    {
        var (asset, function) = Package(new EX_EndOfScript());
        var fallback = Literal("unknown");
        var choices = new Dictionary<string, string> { ["123"] = "Dvärg" };
        var padding = Literal("padding");
        BlueprintPackage.Edit(asset)
            .EditFunction("Run", fn => fn.Script = [fn.SelectString(Literal("first"), choices, fallback),
                fn.SelectString(Literal("second"), choices, fallback), new EX_EndOfScript()])
            .EditFunction("Run", fn => fn.Script = [padding, .. fn.Script]);

        uint end = padding.GetSize(asset);
        var switches = function.ScriptBytecode.OfType<EX_SwitchValue>().ToArray();
        Assert.Equal(2, switches.Length);
        foreach (var select in switches)
        {
            end += select.GetSize(asset);
            Assert.Equal(end, select.EndGotoOffset);
            Assert.Equal(end - fallback.GetSize(asset), Assert.Single(select.Cases).NextOffset);
        }
    }

    [Fact]
    public void MissingAmbiguousAndMalformedFunctionsAreRejectedBeforeTheEdit()
    {
        var (asset, function) = Package(new EX_Jump { CodeOffset = 1 }, new EX_EndOfScript());
        var package = BlueprintPackage.Edit(asset);
        Assert.Throws<InvalidDataException>(() => package.EditFunction("Missing", _ => Assert.Fail("Unexpected callback")));
        Assert.Throws<InvalidDataException>(() => package.EditFunction("Run", _ => Assert.Fail("Unexpected callback")));
        function.ScriptBytecode = [new EX_EndOfScript()];
        asset.Exports.Add(function);
        Assert.Throws<InvalidDataException>(() => package.EditFunction("Run", _ => Assert.Fail("Unexpected callback")));
    }

    [Fact]
    public void RejectsAnEditThatDropsAJumpTarget()
    {
        var jump = new EX_Jump();
        var (asset, _) = Package(jump, new EX_Nothing(), new EX_EndOfScript());
        jump.CodeOffset = jump.GetSize(asset);
        Assert.Throws<InvalidDataException>(() => BlueprintPackage.Edit(asset)
            .EditFunction("Run", fn => fn.Script = [jump, new EX_EndOfScript()]));
    }

    [Fact]
    public void GuardedCallsStillJumpToTheReturnAfterTheirArgumentGrows()
    {
        var exit = new EX_Return { ReturnExpression = new EX_Nothing() };
        var (asset, function) = Package(exit, new EX_EndOfScript());
        var call = new EX_VirtualFunction
        {
            VirtualFunctionName = UnrealImports.Name(asset, "SetText"),
            Parameters = [Literal("a")]
        };
        var context = new EX_Context
        {
            ObjectExpression = new EX_Self(),
            ContextExpression = call,
            Offset = call.GetSize(asset),
            RValuePointer = Pointer(UnrealImports.Name(asset, "ReturnValue"), FPackageIndex.FromExport(0))
        };
        var originalSize = context.Offset;
        var package = BlueprintPackage.Edit(asset);
        package.EditFunction("Run", fn =>
            fn.Script = [fn.Unless(new EX_True(), exit), context, .. fn.Script]);
        var guard = Assert.IsType<EX_JumpIfNot>(function.ScriptBytecode[0]);
        uint originalTarget = guard.CodeOffset;
        var replacement = Literal("Dvärg i gruvan");

        package.EditFunction("Run", fn => fn.SetArgument(context, 0, replacement));

        Assert.Same(replacement, Assert.Single(call.Parameters));
        Assert.True(context.Offset > originalSize);
        Assert.Equal(call.GetSize(asset), context.Offset);
        Assert.Equal(originalTarget + context.Offset - originalSize, guard.CodeOffset);
        Assert.Equal(guard.GetSize(asset) + context.GetSize(asset), guard.CodeOffset);
    }

    [Fact]
    public void ComputedJumpWithoutAValidEntryPointRejectsTheEdit()
    {
        var (asset, _) = Package(new EX_ComputedJump { CodeOffsetExpression = new EX_IntZero() }, new EX_EndOfScript());
        var package = BlueprintPackage.Edit(asset);
        Assert.Throws<InvalidDataException>(() => package.EditFunction("Run", _ => Assert.Fail("No caller")));

        var caller = new EX_LocalFinalFunction { StackNode = FPackageIndex.FromExport(0), Parameters = [new EX_IntConst { Value = -1 }] };
        asset.Exports.Add(new FunctionExport
        {
            ObjectName = UnrealImports.Name(asset, "Caller"),
            ScriptBytecode = [caller, new EX_EndOfScript()]
        });
        Assert.Throws<InvalidDataException>(() => package.EditFunction("Run", _ => Assert.Fail("Negative offset")));
        caller.Parameters = [new EX_IntConst { Value = 1 }];
        Assert.Throws<InvalidDataException>(() => package.EditFunction("Run", _ => Assert.Fail("Inside instruction")));
    }
}
