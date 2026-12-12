using Molly.Unreal.Blueprints;
using Molly.Unreal.Drg;
using UAssetAPI.Kismet.Bytecode.Expressions;
using static Molly.Unreal.Blueprints.BlueprintFunction;
using static Molly.Unreal.Tests.Blueprints.BlueprintFixture;

namespace Molly.Unreal.Tests.Drg;

public sealed class DrgLobbyLookupTests
{
    [Fact]
    public void TooltipSelectsKnownTitlesWithoutImportingAnySaveOrFileFunctions()
    {
        static DrgModEntry Mod(long? id, string name) => new("", name, null, "", id, () => null);
        var (asset, function) = Package(new EX_EndOfScript());
        var fallback = Literal("unknown");
        DrgModEntry[] mods = [Mod(42, " Dv\närg "), Mod(42, "duplicate"), Mod(null, "local"), Mod(11, " ")];

        BlueprintPackage.Edit(asset).EditFunction("Run", fn =>
        {
            Assert.Same(fallback, DrgLobbyLookup.Resolve(fn, Literal("id"), [], fallback));
            fn.Script = [DrgLobbyLookup.Resolve(fn, Literal("id"), mods, fallback), new EX_EndOfScript()];
        });

        var select = Assert.IsType<EX_SwitchValue>(function.ScriptBytecode[0]);
        var choice = Assert.Single(select.Cases);
        Assert.Equal("42", Assert.IsType<EX_StringConst>(choice.CaseIndexValueTerm).Value);
        Assert.Equal("Dvärg", Assert.IsType<EX_UnicodeStringConst>(choice.CaseTerm).Value);
        Assert.Same(fallback, select.DefaultTerm);
        Assert.Empty(asset.Imports);
    }

    [Fact]
    public void ProfileLookupUsesTheSamePositiveIdRangeAsTheLiveResolver()
    {
        var (asset, function) = Package(new EX_EndOfScript());
        var entries = new long[] { -1, 0, int.MaxValue, (long)int.MaxValue + 1 }
            .Select(id => new DrgModEntry("", "Name", null, "", id, () => null));
        BlueprintPackage.Edit(asset).EditFunction("Run", fn =>
            fn.Script = [DrgLobbyLookup.Resolve(fn, Literal("id"), entries, Literal("unknown")), new EX_EndOfScript()]);

        var title = Assert.IsType<EX_SwitchValue>(function.ScriptBytecode[0]);
        var choice = Assert.Single(title.Cases);
        Assert.Equal("2147483647", Assert.IsType<EX_StringConst>(choice.CaseIndexValueTerm).Value);
    }

    [Fact]
    public void OnlyDistinctUsableTitlesConsumeTheProfileLookupBudget()
    {
        var (asset, function) = Package(new EX_EndOfScript());
        var entries = Enumerable.Range(1, 257)
            .Select(id => new DrgModEntry("", $"Mod {id}", null, "", id, () => null))
            .Prepend(new("", " ", null, "", 500, () => null))
            .Prepend(new("", "First", null, "", 1, () => null));
        var fallback = Literal("unknown");

        BlueprintPackage.Edit(asset).EditFunction("Run", fn =>
            fn.Script = [DrgLobbyLookup.Resolve(fn, Literal("id"), entries, fallback), new EX_EndOfScript()]);

        var select = Assert.IsType<EX_SwitchValue>(function.ScriptBytecode[0]);
        Assert.Equal(256, select.Cases.Length);
        Assert.Equal("First", Assert.IsType<EX_StringConst>(select.Cases[0].CaseTerm).Value);
        Assert.Equal(Enumerable.Range(1, 256).Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            select.Cases.Select(choice => Assert.IsType<EX_StringConst>(choice.CaseIndexValueTerm).Value));
        Assert.Same(fallback, select.DefaultTerm);
    }
}
