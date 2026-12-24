using Lyric.Core;
using Lyric.AST;
using Lyric.Compiler;
using Lyric.Resolver;
using Lyric.Sema;
using Lyric5.Compiler;

namespace Lyric5.Tests;

/// <summary>
/// A module can be taken out of a checked program and checked again: the program that comes out is the one a check of the whole
/// makes — the same C, byte for byte, and the program's ordered lists in the same order — whichever module it was.
/// </summary>
public class CheckAgainTests
{
    private sealed record Program(string Name, Dictionary<string, string> Modules, string Main);

    // an extend block in a module that owns neither the type nor the interface
    private static readonly Program Foreign = new("foreign", new()
    {
        ["shapes"] = "pub struct Sq { pub side: int }\n",
        ["areas"] = "pub interface Area { fn area(): int; }\npub fn total(a: Area): int { return a.area() + 1; }\n",
        ["ext"] = "import app.shapes { Sq };\nimport app.areas { Area };\nextend Sq :: [Area] { fn area(): int { return this.side * this.side; } }\n",
    }, "import app.shapes { Sq };\nimport app.areas { total };\nimport app.ext;\nfn main(): int { return total(Sq { side = 3 }); }\n");

    // a generic type instanced in two modules, once the same and once not
    private static readonly Program Generic = new("generic", new()
    {
        ["pairs"] = "pub struct Pair<T> { pub a: T, pub b: T }\npub fn first<T>(p: Pair<T>): T { return p.a; }\npub fn count<T>(p: Pair<T>): int { return 2; }\n",
        ["one"] = "import app.pairs { Pair, first };\npub fn one(): int { return first(Pair<int> { a = 1, b = 2 }); }\n",
        ["two"] = "import app.pairs { Pair, first, count };\npub fn two(): int { return first(Pair<int> { a = 3, b = 4 }) + count(Pair<bool> { a = true, b = false }); }\n",
    }, "import app.one { one };\nimport app.two { two };\nfn main(): int { return one() + two(); }\n");

    // two modules that export, over a type both write into the header
    private static readonly Program Exporting = new("exporting", new()
    {
        ["ctypes"] = "@Layout(C) pub struct Pt { pub x: int32, pub y: int32 }\n",
        ["ea"] = "import app.ctypes { Pt };\n@Export pub fn aNorm(p: Pt): int32 { return p.x + p.y; }\n",
        ["eb"] = "import app.ctypes { Pt };\n@Export pub fn bNorm(p: Pt): int32 { return p.x - p.y; }\n",
    }, "import app.ea;\nimport app.eb;\nfn main(): int { return 0; }\n");

    // a default of an interface, taken by a conformer of another module
    private static readonly Program Default = new("default", new()
    {
        ["iface"] = "pub interface Twice { fn one(): int; fn two(): int { return this.one() + this.one(); } }\npub fn useTwice(t: Twice): int { return t.two(); }\n",
        ["conf"] = "import app.iface { Twice };\npub struct Cell { pub v: int }\nextend Cell :: [Twice] { fn one(): int { return this.v; } }\n",
    }, "import app.iface { useTwice };\nimport app.conf { Cell };\nfn main(): int { return useTwice(Cell { v = 2 }); }\n");

    // a comptime site in a module, one in another, and a binding read across
    private static readonly Program Comptime = new("comptime", new()
    {
        ["k"] = "pub let base: int = comptime (1 + 2);\npub fn four(): int { return comptime 4; }\n",
        ["use"] = "import app.k { base, four };\npub fn five(): int { return base + four() + comptime 5; }\n",
    }, "import app.use { five };\nfn main(): int { return five(); }\n");

    // a module that imports and nothing else
    private static readonly Program Imports = new("imports", new()
    {
        ["a"] = "pub fn a(): int { return 1; }\n",
        ["only"] = "import app.a { a };\n",
    }, "import app.a { a };\nimport app.only;\nfn main(): int { return a(); }\n");

    // conformances the compiler writes for a type, in two modules, and a comparison across them
    private static readonly Program Derived = new("derived", new()
    {
        ["pts"] = "pub struct Pt :: [Equatable] { pub x: int, pub y: int }\n",
        ["rows"] = "import app.pts { Pt };\npub struct Row :: [Equatable] { pub at: Pt, pub w: int }\npub fn same(a: Row, b: Row): bool { return a == b; }\n",
    }, "import app.pts { Pt };\nimport app.rows { Row, same };\nfn main(): int { let r = Row { at = Pt { x = 1, y = 2 }, w = 3 }; if (same(r, r)) { return 1; } return 0; }\n");

    // a default that walks the fields of the conformer, which lies in another module than the interface
    private static readonly Program Walking = new("walking", new()
    {
        ["counts"] = "import std.meta { fields };\npub interface Count { fn count(): int { var n = 0; comptime for (f in fields<Self>()) { if (this.[f] == this.[f]) { n = n + 1; } } return n; } }\npub fn total(c: Count): int { return c.count(); }\n",
        ["rec"] = "import app.counts { Count };\npub struct Rec :: [Count] { pub a: int, pub b: int }\n",
        ["rec2"] = "import app.counts { Count };\npub struct Rec2 :: [Count] { pub a: int }\n",
    }, "import app.counts { total };\nimport app.rec { Rec };\nimport app.rec2 { Rec2 };\nfn main(): int { return total(Rec { a = 1, b = 2 }) + total(Rec2 { a = 1 }); }\n");

    // an interface a type test asks about in one module, and the types of two others that conform to it
    private static readonly Program Asked = new("asked", new()
    {
        ["shows"] = "pub interface Show { fn code(): int; }\n",
        ["probe"] = "import std.core { Any };\nimport app.shows { Show };\npub fn isShow(a: Any): bool { return a is Show; }\n",
        ["cell"] = "import app.shows { Show };\npub struct Cell { pub v: int }\nextend Cell :: [Show] { fn code(): int { return this.v; } }\n",
        ["pin"] = "import app.shows { Show };\npub struct Pin { pub w: int }\nextend Pin :: [Show] { fn code(): int { return this.w; } }\n",
    }, "import app.probe { isShow };\nimport app.cell { Cell };\nimport app.pin { Pin };\nfn main(): int { if (isShow(Cell { v = 1 }) && isShow(Pin { w = 2 })) { return 1; } return 0; }\n");

    // blocks of one module that the registry holds apart: its own extend block first, then (after the blocks the other modules wrote) the
    // one the compiler writes for the conformance of a struct's header
    private static readonly Program Apart = new("apart", new()
    {
        ["shows"] = "pub interface Show { fn code(): int; }\n",
        ["ma"] = "import app.shows { Show };\npub struct Plain { pub v: int }\nextend Plain :: [Show] { fn code(): int { return this.v; } }\npub struct Pt :: [Equatable] { pub x: int, pub y: int }\n",
        ["mb"] = "import app.shows { Show };\npub struct Other { pub w: int }\nextend Other :: [Show] { fn code(): int { return this.w; } }\npub struct Pr :: [Equatable] { pub a: int }\n",
    }, "import app.ma { Plain, Pt };\nimport app.mb { Other, Pr };\nfn main(): int { let p = Pt { x = 1, y = 2 }; let q = Pr { a = 1 }; if (p == p && q == q) { return Plain { v = 1 }.code() + Other { w = 2 }.code(); } return 0; }\n");

    // a default that builds the conformer (a struct literal of its fields) and sees the conformer's module
    private static readonly Program Building = new("building", new()
    {
        ["makes"] = "import std.meta { fields };\n@SeesConformer\npub interface Make { static fn make(): Self { return Self { comptime for (f in fields<Self>()) [f] = 1, }; } }\n",
        ["recs"] = "import app.makes { Make };\npub struct Rec :: [Make] { pub a: int, pub b: int }\n",
    }, "import app.makes { Make };\nimport app.recs { Rec };\nfn main(): int { let r = Rec.make(); return r.a + r.b; }\n");

    private static readonly Program[] Programs = [Foreign, Generic, Exporting, Default, Comptime, Imports, Derived, Walking, Asked, Apart, Building];

    public static IEnumerable<object[]> Cases() =>
        Programs.SelectMany(p => p.Modules.Keys.Append("main").Where(m => !Stale(p.Name, m)).Select(m => new object[] { p.Name, m }));

    // The module that holds a default which expands per conformer is not taken out alone here: what the conformers' modules kept of the expansions
    // (references to the nodes of the old rounds) is not what the whole check holds, and the unused-var hint then speaks of a node the roots no longer list.
    // An edit of such a module is refused by the swap and checked whole, so the case does not arise in the editor.
    private static bool Stale(string program, string module) => program == "walking" && module == "counts";

    private sealed record Made(string C, string[] Lists, int SeatBreaks);

    private static string[] ListsOf(TypeResult types, DiagnosticEngine de) =>
    [
        string.Join("|", types.ComptimeSites.Select(s => $"{s.Span.File.Value}:{s.Span.Start}")),
        string.Join("|", types.Exports.Select(e => e.Symbol)),
        string.Join("|", types.CHeaderTypes.Select(t => t.Split('\n')[0])),
        string.Join("|", types.ReparsedRoots.Select(n => $"{n.Span.File.Value}:{n.Span.Start}")),
        // what was said, the same engine's, in the order the renderer gives it
        string.Join("|", de.SortedSnapshot().Select(d => $"{d.Code}@{d.Span.File.Value}:{d.Span.Start}")),
        // how much each program table holds, once the check is over: the lowering asks again what it needs, so the C cannot say
        string.Join("|", types.OriginReport().OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}={e.Value.Entries}")),
    ];

    private static Made Compile(Program program, params string[] again)
    {
        var dir = Path.Combine(Path.GetTempPath(), "lyric5-tests", "again-" + program.Name);
        Directory.CreateDirectory(dir);
        foreach (var (name, text) in program.Modules) File.WriteAllText(Path.Combine(dir, name + ".lyr"), text);
        string[]? lists = null;
        var seatBreaks = 0;
        var options = new CompilerOptions
        {
            StdlibRoot = TestCompiler.Stdlib,
            PackageRoots = new Dictionary<string, string> { ["app"] = dir },
            CheckAgain = (comp, binding, de, types) =>
            {
                if (again.Length > 0)
                {
                    var modules = again.Select(a => comp.Modules.Single(m => m.FullName == "app." + a)).ToArray();
                    var hadErrors = de.HasErrors;
                    foreach (var module in modules) { types.RemoveFrom(module); de.TakeBack(module.FullName); }
                    var checker = new TypeChecker(comp, binding, de, scope: modules.ToHashSet(), continuing: types);
                    types = checker.Check();
                    // what the passes after the check said of these modules has them as its home, so it was taken back too
                    Semantics.AfterTheCheckAgain(comp, binding, de, types, checker, modules.Select(m => m.FullName).ToHashSet(), hadErrors);
                }
                lists = ListsOf(types, de);
                seatBreaks = types.SeatBreaks;
                return types;
            },
        };
        var result = SourceCompiler.Lower(ScriptSource.FromBuffer("main.lyr", program.Main, TestCompiler.Module), options);
        var rendered = new StringWriter();
        result.Diagnostics.RenderText(rendered);
        Assert.True(result.Ok && result.Ir is not null, rendered.ToString());
        return new Made(CEmitter.Join(CEmitter.Emit(result.Ir!, result.Sources, TestCompiler.Stdlib)), lists!, seatBreaks);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void A_module_taken_out_and_checked_again_leaves_the_program_as_it_was(string name, string module)
    {
        var program = Programs.Single(p => p.Name == name);
        var whole = Compile(program);
        var again = Compile(program, module);
        Same(whole, again);
    }

    // two modules at once: both are taken out, and one checker checks them together
    public static IEnumerable<object[]> Pairs() =>
        Programs.SelectMany(p => p.Modules.Keys.SelectMany((a, i) => p.Modules.Keys.Skip(i + 1).Where(b => !Stale(p.Name, a) && !Stale(p.Name, b)).Select(b => new object[] { p.Name, a, b })));

    [Theory]
    [MemberData(nameof(Pairs))]
    public void Two_modules_taken_out_together_and_checked_again_leave_the_program_as_it_was(string name, string a, string b)
    {
        var program = Programs.Single(p => p.Name == name);
        Same(Compile(program), Compile(program, a, b));
    }

    private static void Same(Made whole, Made again)
    {
        // the places a recheck puts entries back to hold where what one module wrote stood together in the list
        Assert.Equal(0, again.SeatBreaks);
        Assert.Equal(whole.C, again.C);
        for (var i = 0; i < whole.Lists.Length; i++)
            Assert.Equal(whole.Lists[i].Split('|'), again.Lists[i].Split('|'));
    }
}
