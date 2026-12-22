using Lyric.AST;
using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Sema;

/// <summary>
/// A module can be taken out of a checked result: its container, and of the program's tables what only it asked for.
/// What another module asked for too stays.
/// </summary>
public class RemoveModuleTests
{
    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    /// <summary><c>first</c> and <c>second</c> ask the same things of <c>base</c>: its layout type in an export and
    /// its generic block at one instance.</summary>
    private static (TypeResult Types, Compilation Comp) Program()
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de) { ModuleLoader = StdlibLoader.ForRoot(Path.Combine(RepoRoot(), "stdlib5"), sm, de) };
        void Module(string name, string text) =>
            comp.AddModule(new Parser(sm, sm.AddVirtual(name + ".lyr", text), de).ParseModule(), name);
        Module("base", """
            @Layout(C) pub struct Pt { pub x: int32, pub y: int32 }
            pub interface Show { fn show(): int; }
            pub struct Pair<T> { pub a: T, pub b: T }
            extend<T> Pair<T> :: [Show] { fn show(): int { return 2; } }
            pub let baseK: int = comptime (1 + 2);
            """);
        foreach (var name in new[] { "first", "second" })
            Module(name, $$"""
                import base;
                @Export pub fn {{name}}Norm(p: base.Pt): int32 { return p.x + p.y; }
                fn {{name}}Use(s: base.Show): int { return s.show(); }
                pub fn {{name}}Run(): int { let k = comptime 4; return {{name}}Use(base.Pair<int> { a = 1, b = 2 }) + k; }
                """);
        Module("main", """
            import first;
            import second;
            fn main(): void { let _ = first.firstRun() + second.secondRun(); }
            """);
        var types = new TypeChecker(comp, comp.Resolve(), de).Check();
        Assert.False(de.HasErrors, string.Join("; ", de.Diagnostics.Where(d => d.Severity == Severity.Error)));
        return (types, comp);
    }

    private static ModuleSymbol Of(Compilation comp, string name) => comp.Modules.Single(m => m.FullName == name);

    private static int Count(TypeResult types, string table, string origin) =>
        types.OriginReport()[table].Origins.Count(o => o == origin);

    private static readonly string[] Tables = ["ComptimeSites", "Exports", "CHeaderTypes", "ReparsedRoots", "_assocAnswers",
        "_blockAnswers", "_blockConformances", "_conformanceImpls", "_expansions", "_witnessArguments"];

    [Fact]
    public void Nothing_of_a_removed_module_is_left_and_the_others_keep_theirs()
    {
        var (types, comp) = Program();
        Assert.Contains("first", ResultContainers.Of(types).Select(c => c.Module));
        var before = Tables.ToDictionary(t => t, t => types.OriginReport()[t].Origins.Where(o => o != "first").ToList());

        types.RemoveFrom(Of(comp, "first"));

        Assert.DoesNotContain("first", ResultContainers.Of(types).Select(c => c.Module));
        foreach (var table in Tables)
        {
            Assert.DoesNotContain("first", types.OriginReport()[table].Origins);
            // an entry it shared has passed to the next asker, so a table of the others never shrinks
            foreach (var group in before[table].GroupBy(o => o))
                Assert.True(Count(types, table, group.Key) >= group.Count(), $"{table} lost entries of {group.Key}");
        }
        Assert.DoesNotContain(types.Exports, e => e.Symbol == "firstNorm");
        Assert.Contains(types.Exports, e => e.Symbol == "secondNorm");
    }

    [Fact]
    public void An_entry_two_modules_asked_for_stays_until_both_are_gone()
    {
        var (types, comp) = Program();
        var header = types.CHeaderTypes.Single(t => t.Contains("base_Pt"));
        // the first asker is the origin, and the only one a report names
        Assert.Equal(1, Count(types, "CHeaderTypes", "first"));
        Assert.True(types.OriginReport()["_blockConformances"].Entries > 0);
        var conformances = types.OriginReport()["_blockConformances"].Entries;

        types.RemoveFrom(Of(comp, "first"));
        Assert.Contains(header, types.CHeaderTypes);
        Assert.Equal(1, Count(types, "CHeaderTypes", "second"));
        // what only the first asked for is gone; what the second asked for too is not
        Assert.InRange(types.OriginReport()["_blockConformances"].Entries, 1, conformances);

        types.RemoveFrom(Of(comp, "second"));
        Assert.DoesNotContain(header, types.CHeaderTypes);
        Assert.Empty(types.Exports);
    }

    /// <summary>Two modules export the same layout types and an interface: the header holds each once, in the order
    /// the first export met them, whichever module wrote them first or again.</summary>
    [Fact]
    public void Header_types_two_modules_export_are_written_once_in_the_order_of_first_appearance()
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de) { ModuleLoader = StdlibLoader.ForRoot(Path.Combine(RepoRoot(), "stdlib5"), sm, de) };
        void Module(string name, string text) =>
            comp.AddModule(new Parser(sm, sm.AddVirtual(name + ".lyr", text), de).ParseModule(), name);
        Module("base", """
            @Layout(C) pub struct Pt { pub x: int32, pub y: int32 }
            @Layout(C) pub struct Qt { pub p: Pt, pub z: int32 }
            @Layout(C) pub interface Show { fn show(): int; }
            """);
        Module("first", """
            import base;
            @Export pub fn firstNorm(p: base.Pt, s: base.Show): int32 { return p.x; }
            """);
        Module("second", """
            import base;
            @Export pub fn secondNorm(s: base.Show, q: base.Qt, p: base.Pt): int32 { return q.z; }
            """);
        Module("main", """
            import first;
            import second;
            fn main(): void { }
            """);
        var types = new TypeChecker(comp, comp.Resolve(), de).Check();
        Assert.False(de.HasErrors, string.Join("; ", de.Diagnostics.Where(d => d.Severity == Severity.Error)));

        Assert.Equal(
        [
            "typedef struct base_Pt {",
            "typedef struct base_Show base_Show;",
            "typedef struct base_Show_vtable {",
            "typedef struct base_Qt {",
        ], types.CHeaderTypes.Select(t => t.Split('\n')[0].TrimEnd('\r')).ToList());
        Assert.Equal("typedef struct base_Pt {\n    int32_t x;\n    int32_t y;\n} base_Pt;", types.CHeaderTypes[0]);
        Assert.Equal("typedef struct base_Qt {\n    base_Pt p;\n    int32_t z;\n} base_Qt;", types.CHeaderTypes[3]);
    }

    [Fact]
    public void The_sites_that_stay_keep_their_order_and_are_numbered_again()
    {
        var (types, comp) = Program();
        var first = Of(comp, "first");
        var file = comp.AstOf(first).Span.File;
        var stay = types.ComptimeSites.Where(s => s.Span.File != file).ToList();
        Assert.True(stay.Count < types.ComptimeSites.Count);

        types.RemoveFrom(first);

        Assert.Equal(stay, types.ComptimeSites.ToList(), ReferenceEqualityComparer.Instance);
        for (var i = 0; i < stay.Count; i++) Assert.Equal(i, types.ComptimeSites.IndexOf(stay[i]));
    }

    /// <summary>A default of one module that walks the fields of <c>Self</c>, taken by a type of another.</summary>
    [Theory]
    [InlineData("user")]
    [InlineData("shapes")]
    public void A_default_set_in_place_goes_with_either_of_its_modules(string removed)
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de) { ModuleLoader = StdlibLoader.ForRoot(Path.Combine(RepoRoot(), "stdlib5"), sm, de) };
        void Module(string name, string text) =>
            comp.AddModule(new Parser(sm, sm.AddVirtual(name + ".lyr", text), de).ParseModule(), name);
        Module("shapes", """
            import std.meta { fields };
            pub interface Countable {
                fn count(): int { var n = 0; comptime for (f in fields<Self>()) { let _ = this.[f]; n += 1; } return n; }
            }
            """);
        Module("user", """
            import shapes;
            struct Two :: shapes.Countable { a: int, b: int }
            fn main(): void { let _ = Two { a = 1, b = 2 }.count(); }
            """);
        var types = new TypeChecker(comp, comp.Resolve(), de).Check();
        Assert.False(de.HasErrors, string.Join("; ", de.Diagnostics.Where(d => d.Severity == Severity.Error)));
        var count = comp.Modules.Single(m => m.FullName == "shapes");
        var two = (TypeSymbol)Of(comp, "user").Members.LookupLocal("Two")!;
        var method = comp.AstOf(count).Declarations.OfType<InterfaceDecl>().Single().Members.OfType<FunctionDecl>().Single();
        Assert.NotNull(types.ExpansionOf(method, two));
        Assert.Contains("user", types.OriginReport()["ReparsedRoots"].Origins);

        types.RemoveFrom(Of(comp, removed), withWhatNamesIt: true);

        Assert.Null(types.ExpansionOf(method, two));
        if (removed == "user") Assert.DoesNotContain("user", types.OriginReport()["ReparsedRoots"].Origins);
        Assert.DoesNotContain(removed, ResultContainers.Of(types).Select(c => c.Module));
    }

    [Fact]
    public void The_registry_drops_a_modules_blocks()
    {
        var (_, comp) = Program();
        var baseModule = Of(comp, "base");
        Assert.Contains(comp.Extensions.Blocks, b => ReferenceEquals(b.Module, baseModule));
        var others = comp.Extensions.Blocks.Count(b => !ReferenceEquals(b.Module, baseModule));

        comp.Extensions.RemoveFrom(baseModule);

        Assert.DoesNotContain(comp.Extensions.Blocks, b => ReferenceEquals(b.Module, baseModule));
        Assert.Equal(others, comp.Extensions.Blocks.Count);
    }

    [Fact]
    public void A_module_whose_entries_of_one_pass_do_not_stand_together_is_counted()
    {
        var (types, comp) = Program();
        var (first, second) = (Of(comp, "first"), Of(comp, "second"));
        // first, second, first: taken out, first's two would come back side by side
        types.Writing = first; types.CHeaderTypes.Add("a");
        types.Writing = second; types.CHeaderTypes.Add("b");
        types.Writing = first; types.CHeaderTypes.Add("c");
        types.Writing = null;
        var before = types.SeatBreaks;
        types.RemoveFrom(first);
        Assert.Equal(before + 1, types.SeatBreaks);
        // what stands together does not count
        types.Writing = second; types.CHeaderTypes.Add("d");
        types.Writing = null;
        before = types.SeatBreaks;
        types.RemoveFrom(second);
        Assert.Equal(before, types.SeatBreaks);
    }
}
