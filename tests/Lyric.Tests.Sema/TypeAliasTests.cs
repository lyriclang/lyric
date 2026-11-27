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
}
