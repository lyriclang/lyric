using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;
using Xunit;

namespace Lyric.Tests.Sema;

/// <summary>A type alias is the type it names, and <c>opaque type</c> is no form of the language.</summary>
public class TypeAliasTests
{
    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    private static DiagnosticEngine Check(string source)
    {
        var sm = new SourceManager();
        var id = sm.AddVirtual("test.lyr", source);
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de)
        {
            ModuleLoader = StdlibLoader.ForRoot(Path.Combine(RepoRoot(), "stdlib5"), sm, de),
        };

        comp.AddModule(new Parser(sm, id, de).ParseModule());
        Semantics.Analyze(comp, comp.Resolve(), de);
        return de;
    }

    [Fact]
    public void A_plain_alias_stays_transparent()
    {
        var de = Check(
            """
            type Meters = int;

            fn main(): int {
                let m: Meters = 42;
                return m + 1;
            }
            """);
        Assert.False(de.HasErrors, string.Join("\n", de.Diagnostics));
    }

    [Fact]
    public void An_opaque_type_is_refused_once_and_then_reads_as_an_alias()
    {
        var de = Check(
            """
            opaque type Entity = int;

            fn main(): int {
                let e: Entity = 42;
                return e + 1;
            }
            """);
        var error = Assert.Single(de.Diagnostics, d => d.Severity == Severity.Error);
        Assert.Equal("LYR-SEM0175", error.Code);
    }

    [Fact]
    public void Concrete_alias_resolves_static_calls_literals_and_enum_variants()
    {
        var de = Check(
            """
            struct Pair<T> {
                x: T,
                y: T,
                static fn new(x: T, y: T): Pair<T> {
                    return Pair<T> { x = x, y = y };
                }
                static fn zero(): int { return 0; }
            }

            class Boxed<T> {
                v: T,
                static fn of(v: T): Boxed<T> {
                    return Boxed<T> { v = v };
                }
            }

            enum Choice<T> {
                One(T),
                Tagged { a: T, b: int },
                Empty,
            }

            struct Point {
                x: int,
                y: int,
                static fn new(x: int, y: int): Point { return Point { x = x, y = y }; }
            }

            type IntPair = Pair<int>;
            type IntBox = Boxed<int>;
            type IntChoice = Choice<int>;
            type PlainPoint = Point;

            fn main(): int {
                let p1 = IntPair.new(1, 2);
                let p2 = IntPair(3, 4);
                let p3 = IntPair { x = 5, y = 6 };
                let b1 = IntBox.of(7);
                let b2 = IntBox { v = 8 };
                let c1 = IntChoice.One(9);
                let c2 = IntChoice.Tagged { a = 10, b = 11 };
                let c3 = IntChoice.Empty;
                let pt1 = PlainPoint(1, 2);
                let pt2 = PlainPoint { x = 3, y = 4 };
                let v = match (c1) {
                    Choice.One(n) => n,
                    Choice.Tagged { a, b } => a + b,
                    Choice.Empty => 0,
                };
                let w = match (c2) {
                    Choice.One(n) => n,
                    Choice.Tagged { a, b } => a + b,
                    Choice.Empty => 0,
                };
                let e = match (c3) {
                    Choice.One(n) => n,
                    Choice.Tagged { a, b } => a + b,
                    Choice.Empty => 1,
                };
                return p1.x + p2.y + p3.x + IntPair.zero() + b1.v + b2.v + v + w + e + pt1.x + pt2.y;
            }
            """);
        Assert.False(de.HasErrors, string.Join("\n", de.Diagnostics));
    }

    // --- an alias in a pattern is the type it names (03 §10 rule 1) ---

    private static DiagnosticEngine CheckModules(string library, string main)
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de)
        {
            ModuleLoader = StdlibLoader.ForRoot(Path.Combine(RepoRoot(), "stdlib5"), sm, de),
        };
        comp.AddModule(new Parser(sm, sm.AddVirtual("lib.lyr", library), de).ParseModule(), "lib");
        comp.AddModule(new Parser(sm, sm.AddVirtual("main.lyr", main), de).ParseModule());
        Semantics.Analyze(comp, comp.Resolve(), de);
        return de;
    }

    private static string Errors(DiagnosticEngine de) =>
        string.Join("\n", de.Diagnostics.Where(d => d.Severity == Severity.Error).Select(d => $"{d.Code}: {d.Message}"));

    private const string PatternTypes = """
        enum Color { Red, Green, Num(int), Rect { w: int, h: int } }
        enum Opt<T> { Some(T), None }
        enum Other { Red, Green }
        struct P { x: int, y: int }
        struct R { x: int, y: int }
        class K { var v: int, }
        struct G<T> { v: T }
        """;

    [Fact]
    public void An_alias_stands_for_its_enum_in_unit_tuple_and_struct_variant_patterns()
    {
        var de = Check(PatternTypes + """
            type C = Color;
            fn name(c: C): int {
                return match (c) { C.Red => 1, C.Green => 2, C.Num(n) => n, C.Rect { w, h = 4 } => w, C.Rect { w, h } => h };
            }
            fn main(): int { return name(C.Red); }
            """);
        Assert.False(de.HasErrors, Errors(de));
    }

    [Fact]
    public void An_alias_of_an_alias_names_the_type_in_a_pattern()
    {
        var de = Check(PatternTypes + """
            type C = Color;
            type CC = C;
            fn name(c: Color): int { return match (c) { CC.Red => 1, CC.Green => 2, CC.Num(n) => n, CC.Rect { w, h } => w + h }; }
            fn main(): int { return name(CC.Red); }
            """);
        Assert.False(de.HasErrors, Errors(de));
    }

    [Fact]
    public void An_alias_of_a_generic_enum_names_it_in_a_pattern()
    {
        var de = Check(PatternTypes + """
            type OI = Opt<int>;
            fn get(o: Opt<int>): int { return match (o) { OI.Some(v) => v, OI.None => 0 }; }
            fn main(): int { return get(OI.Some(1)); }
            """);
        Assert.False(de.HasErrors, Errors(de));
    }

    [Fact]
    public void An_alias_with_parameters_takes_them_from_the_matched_type()
    {
        var de = Check(PatternTypes + """
            type PO<T> = Opt<T>;
            fn len(o: Opt<string>): int { return match (o) { PO.Some(_) => 1, PO.None => 0 }; }
            fn main(): int { return len(.None); }
            """);
        Assert.False(de.HasErrors, Errors(de));
    }

    [Fact]
    public void An_alias_of_another_instance_is_not_the_matched_type()
    {
        var de = Check(PatternTypes + """
            type OS = Opt<string>;
            fn get(o: Opt<int>): int { return match (o) { OS.Some(v) => 1, OS.None => 0 }; }
            fn main(): int { return get(.None); }
            """);
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0029" && d.Message.Contains("'OS'")
            && d.Message.Contains("Opt<string>") && d.Message.Contains("Opt<int>"));
    }

    [Fact]
    public void An_alias_with_parameters_that_ignores_them_is_one_instance_only()
    {
        var de = Check(PatternTypes + """
            type Phantom<T> = Opt<int>;
            fn get(o: Opt<string>): int { return match (o) { Phantom.Some(v) => 1, Phantom.None => 0 }; }
            fn main(): int { return get(.None); }
            """);
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0029" && d.Message.Contains("'Phantom'"));
    }

    [Fact]
    public void An_alias_of_another_enum_or_a_non_enum_is_refused_with_the_name_written()
    {
        var de = Check(PatternTypes + """
            type O = Other;
            type N = int;
            fn a(c: Color): int { return match (c) { O.Red => 1, _ => 2 }; }
            fn b(c: Color): int { return match (c) { N.Red => 1, _ => 2 }; }
            fn main(): int { return a(.Red) + b(.Red); }
            """);
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0029" && d.Message.Contains("'O'") && d.Message.Contains("Other") && d.Message.Contains("Color"));
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0029" && d.Message.Contains("'N'") && d.Message.Contains("int"));
    }

    [Fact]
    public void An_alias_names_a_struct_or_a_class_in_a_field_pattern()
    {
        var de = Check(PatternTypes + """
            type Q = P;
            type QQ = Q;
            type KA = K;
            type GI = G<int>;
            fn a(p: P): int { return match (p) { Q { x, y } => x + y }; }
            fn b(p: P): int { let QQ { x, y } = p; return x * y; }
            fn c(k: K): int { return match (k) { KA { v } => v }; }
            fn d(g: G<int>): int { return match (g) { GI { v } => v }; }
            fn main(): int { return a(P { x = 1, y = 2 }); }
            """);
        Assert.False(de.HasErrors, Errors(de));
    }

    [Fact]
    public void An_alias_of_another_struct_or_another_instance_is_refused_in_a_field_pattern()
    {
        var de = Check(PatternTypes + """
            type Q = R;
            type GS = G<string>;
            fn a(p: P): int { return match (p) { Q { x } => x }; }
            fn b(g: G<int>): int { return match (g) { GS { v } => 1 }; }
            fn main(): int { return 0; }
            """);
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0029" && d.Message.Contains("'Q'") && d.Message.Contains("'R'"));
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0029" && d.Message.Contains("'GS'") && d.Message.Contains("G<string>"));
    }

    [Fact]
    public void A_let_through_an_alias_that_can_fail_still_needs_its_else()
    {
        var de = Check(PatternTypes + """
            type Q = P;
            fn f(p: P): int { let Q { x = 0 } = p; return 1; }
            fn main(): int { return 0; }
            """);
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0098");
    }

    [Fact]
    public void A_match_through_an_alias_is_exhaustive_when_every_variant_is_written()
    {
        var whole = Check(PatternTypes + """
            type C = Color;
            fn f(c: Color): int { return match (c) { C.Red => 1, C.Green => 2, C.Num(_) => 3, C.Rect { w, h } => 4 }; }
            fn main(): int { return f(.Red); }
            """);
        Assert.False(whole.HasErrors, Errors(whole));

        var missing = Check(PatternTypes + """
            type C = Color;
            fn f(c: Color): int { return match (c) { C.Red => 1, C.Green => 2, C.Num(_) => 3 }; }
            fn main(): int { return f(.Red); }
            """);
        Assert.Contains(missing.Diagnostics, d => d.Code == "LYR-SEM0050");
    }

    [Fact]
    public void A_private_alias_only_a_pattern_names_is_used()
    {
        var de = Check(PatternTypes + """
            type C = Color;
            type Q = P;
            fn f(c: Color, p: P): int {
                let a = match (c) { C.Red => 1, _ => 2 };
                let Q { x, y } = p;
                return a + x + y;
            }
            fn main(): int { return f(.Red, P { x = 1, y = 2 }); }
            """);
        Assert.DoesNotContain(de.Diagnostics, d => d.Code == "LYR-SEM0201");
    }

    [Fact]
    public void An_alias_from_another_module_names_the_type_in_a_pattern()
    {
        const string library = """
            pub enum Color { Red, Green, Num(int) }
            pub type C = Color;
            pub struct P { pub x: int, }
            pub type Q = P;
            """;
        var imported = CheckModules(library, """
            import lib { C, Q };

            fn f(c: C, p: Q): int {
                let Q { x } = p;
                return x + match (c) { C.Red => 1, C.Green => 2, C.Num(n) => n };
            }
            fn main(): int { return f(C.Red, Q { x = 1 }); }
            """);
        Assert.False(imported.HasErrors, Errors(imported));
        Assert.DoesNotContain(imported.Diagnostics, d => d.Code == "LYR-SEM0072");

        var qualified = CheckModules(library, """
            import lib;

            fn f(c: lib.C, p: lib.Q): int {
                let lib.Q { x } = p;
                return x + match (c) { lib.C.Red => 1, lib.C.Green => 2, lib.C.Num(n) => n };
            }
            fn main(): int { return f(lib.C.Red, lib.P { x = 1 }); }
            """);
        Assert.False(qualified.HasErrors, Errors(qualified));
        Assert.DoesNotContain(qualified.Diagnostics, d => d.Code == "LYR-SEM0072");
    }
}
