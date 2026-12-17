using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// A type alias in a pattern is the type it names: the program builds and runs, and what a pattern
/// through an alias matches is what the pattern through the type matches; an alias of another
/// instance is refused by the driver. Through <c>Main</c>, so in the console collection.
/// </summary>
[Collection("console")]
public class AliasPatternRunTests
{
    [Fact]
    public void A_program_that_matches_through_aliases_builds_and_runs()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };

            enum Color { Red, Green, Num(int), Rect { w: int, h: int } }
            enum Opt<T> { Some(T), None }
            struct P { x: int, y: int }
            class K { var v: int, }

            type C = Color;
            type CC = C;
            type OI = Opt<int>;
            type PO<T> = Opt<T>;
            type Q = P;
            type KA = K;

            fn name(c: CC): int {
                return match (c) {
                    C.Red => 1,
                    C.Green => 2,
                    C.Num(n) => n,
                    C.Rect { w, h = 4 } => w * 100,
                    C.Rect { w, h } => w + h,
                };
            }

            fn orZero(o: OI): int { return match (o) { OI.Some(v) => v, OI.None => 0 }; }
            fn present(o: Opt<string>): bool { return match (o) { PO.Some(_) => true, PO.None => false }; }
            fn sum(p: Q): int { let Q { x, y } = p; return x + y; }
            fn value(k: K): int { return match (k) { KA { v } => v }; }

            fn main(): void {
                println(f"{name(C.Red)} {name(.Green)} {name(.Num(7))} {name(.Rect { w = 3, h = 4 })} {name(.Rect { w = 3, h = 5 })}");
                println(f"{orZero(OI.Some(9))} {orZero(.None)} {present(.Some("a"))} {present(.None)} {sum(P { x = 1, y = 2 })} {value(K { v = 5 })}");
            }
            """));
        Assert.Equal("1 2 7 300 8\n9 0 true false 3 5\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    [Fact]
    public void A_pattern_through_an_alias_of_another_instance_is_refused_by_the_driver()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            enum Opt<T> { Some(T), None }
            type OS = Opt<string>;

            fn get(o: Opt<int>): int { return match (o) { OS.Some(_) => 1, OS.None => 0 }; }

            fn main(): int { return get(.None); }
            """));
        var (exit, _, error) = Run("check", "-C", dir);
        Assert.NotEqual(0, exit);
        Assert.Contains("LYR-SEM0029", error);
        Assert.Contains("'OS'", error);
        Assert.DoesNotContain("LYR-ICE", error);
    }
}
