using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;
using Xunit;

namespace Lyric.Tests.Sema;

/// <summary>
/// Several conformances to one arithmetic interface (v3.0), from the checker's side: which one an
/// operator picks, what it says when none fits, and what it says when two do.
///
/// <para>Everything else in the language allows a type ONE conformance per interface. These
/// interfaces are the exception because the operator has a second type to select by — the right
/// operand — where an ordinary member call has only a name.</para>
/// </summary>
public class MultiConformanceTests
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

    private const string Vec2 = """
        import std.core { Mul };

        struct Vec2 :: [Mul<Vec2, Vec2>] {
            x: int,
            fn mul(other: Vec2): Vec2 { return Vec2 { x = this.x * other.x }; }
        }

        extend Vec2 :: [Mul<int, Vec2>] {
            fn mul(other: int): Vec2 { return Vec2 { x = this.x * other }; }
        }
        """;

    [Fact]
    public void A_conformance_without_a_matching_implementation_is_reported()
    {
        // Two conformances, one 'mul'. The name is there, so this is not "does not implement" but
        // "does not match": the message has to say what was expected, or the reader sees an
        // implementation standing right there and no reason it does not count.
        var de = Check("""
            import std.core { Mul };

            struct Vec2 :: Mul<Vec2, Vec2> & Mul<int, Vec2> {
                x: int,
                fn mul(other: Vec2): Vec2 { return Vec2 { x = this.x * other.x }; }
            }

            fn main(): int {
                return 0;
            }
            """);
        var error = Assert.Single(de.Diagnostics, d => d.Code == "LYR-SEM0042");
        Assert.Contains("Mul", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Two_conformances_taking_the_same_operand_are_ambiguous()
    {
        // Same operand, different results: nothing in 'a * 2' says which is meant. Reported at the
        // USE, not at the declaration — an extend block from another module only meets the first
        // conformance where both are visible, and that is the call site.
        var de = Check("""
            import std.core { Mul };

            struct Vec2 :: [Mul<int>] {
                type Out = Vec2;
                x: int,
                fn mul(other: int): Vec2 { return Vec2 { x = this.x * other }; }
            }

            extend Vec2 :: [Mul<int>] {
                type Out = int;
                fn mul(other: int): int { return this.x * other; }
            }

            fn main(): int {
                let a = Vec2 { x = 2 };
                let b = a * 3;
                return 0;
            }
            """);
        var error = Assert.Single(de.Diagnostics, d => d.Code == "LYR-SEM0083");
        Assert.Contains("more than once", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_operand_no_conformance_takes_names_both_types()
    {
        var de = Check(Vec2 + """

            fn main(): int {
                let a = Vec2 { x = 2 };
                let b = a * "three";
                return 0;
            }
            """);
        var error = Assert.Single(de.Diagnostics, d => d.Code == "LYR-SEM0003");
        Assert.Contains("'Vec2' and 'string'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_constraint_naming_the_other_conformance_refuses_the_operand()
    {
        // 'T :: [Mul<T, T>]' promises multiplication by a T and nothing else; an int operand has
        // no conformance to reach, even though the instantiating type happens to have one.
        var de = Check(Vec2 + """

            fn scale<T :: [Mul<T, T>]>(value: T, by: int): T {
                return value * by;
            }

            fn main(): int {
                return 0;
            }
            """);
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0003");
    }

    [Fact]
    public void Blanket_into_boxes_values_through_from_binding()
    {
        var de = Check("""
            import std.core { From, Into };

            struct Seed {
                n: int,
            }

            struct Target :: [From<Seed>] {
                value: int,
                static fn from(v: Seed): Target {
                    return Target { value = v.n * 2 };
                }
            }

            fn accept(x: Into<Target>): int {
                return x.into().value;
            }

            fn main(): int {
                let boxed: Into<Target> = Seed { n = 5 };
                return boxed.into().value + accept(Seed { n = 3 });
            }
            """);
        Assert.False(de.HasErrors, string.Join("\n", de.Diagnostics));
    }

    [Fact]
    public void Multi_interface_extend_allows_same_arity_overloads_for_generic_instances()
    {
        var de = Check("""
            import std.core { From };

            struct Cell<T> {
                value: T,
            }

            extend Cell<int> :: From<string> & From<bool> {
                static fn from(s: string): Cell<int> {
                    return Cell<int> { value = s.length() };
                }
                static fn from(b: bool): Cell<int> {
                    return Cell<int> { value = if (b) 1 else 0 };
                }
            }

            fn makeFrom<U, T :: [From<U>]>(u: U): T {
                return T.from(u);
            }

            fn main(): int {
                let a = Cell<int>.from("abc");
                let b = Cell<int>.from(true);
                let c: Cell<int> = makeFrom("hello");
                let d: Cell<int> = makeFrom(false);
                return a.value + b.value + c.value + d.value;
            }
            """);
        Assert.False(de.HasErrors, string.Join("\n", de.Diagnostics));
    }

    [Fact]
    public void Generic_method_constraint_substitutes_owner_type_parameter()
    {
        var de = Check("""
            interface Maker<T> {
                static fn make(v: T): int;
            }

            struct Own<T> {
                seed: T,
                fn run<U :: [Maker<T>]>(): int {
                    return U.make(this.seed);
                }
            }

            struct IntMaker :: [Maker<int>] {
                static fn make(v: int): int { return v + 1; }
            }

            fn main(): int {
                let o = Own<int> { seed = 41 };
                return o.run<IntMaker>();
            }
            """);
        Assert.False(de.HasErrors, string.Join("\n", de.Diagnostics));
    }

    [Fact]
    public void Generic_method_constraint_rejects_mismatched_owner_type_parameter()
    {
        var de = Check("""
            interface Maker<T> {
                static fn make(v: T): int;
            }

            struct Own<T> {
                seed: T,
                fn run<U :: [Maker<T>]>(): int {
                    return U.make(this.seed);
                }
            }

            struct StrMaker :: [Maker<string>] {
                static fn make(v: string): int { return v.length(); }
            }

            fn main(): int {
                let o = Own<int> { seed = 41 };
                return o.run<StrMaker>();
            }
            """);
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0028");
    }
}
