using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

[Collection("console")]
public class TypeAliasRunTests
{
    [Fact]
    public void Concrete_type_aliases_support_static_calls_literals_and_enum_variants_at_runtime()
    {
        var dir = Package(("lyric.toml", AppManifest),
            ("src/main.lyr", """
                import std.io { println };

                struct Pair<T> {
                    x: T,
                    y: T,
                    static fn new(x: T, y: T): Pair<T> {
                        return Pair<T> { x = x, y = y };
                    }
                    static fn magic(): int {
                        return 100;
                    }
                }

                struct Point {
                    x: int,
                    y: int,
                    static fn new(x: int, y: int): Point {
                        return Point { x = x, y = y };
                    }
                }

                enum Outcome<T> {
                    Ok(T),
                    Pair { first: T, second: int },
                    Empty,
                }

                type IntPair = Pair<int>;
                type PlainPoint = Point;
                type IntOutcome = Outcome<int>;

                fn readOutcome(o: IntOutcome): int {
                    return match (o) {
                        Outcome.Ok(n) => n,
                        Outcome.Pair { first, second } => first + second,
                        Outcome.Empty => 0,
                    };
                }

                fn main(): void {
                    let a = IntPair.new(1, 2);
                    let b = IntPair(3, 4);
                    let c = IntPair { x = 5, y = 6 };
                    let p1 = PlainPoint(7, 8);
                    let p2 = PlainPoint { x = 9, y = 10 };
                    let o1 = IntOutcome.Ok(11);
                    let o2 = IntOutcome.Pair { first = 12, second = 13 };
                    let o3 = IntOutcome.Empty;
                    println(f"{a.x + b.y + c.x + IntPair.magic()} | {p1.x + p2.y} | {readOutcome(o1) + readOutcome(o2) + readOutcome(o3)}");
                }
                """));
        Assert.Equal("110 | 17 | 36\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }
}
