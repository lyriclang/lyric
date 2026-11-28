using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

[Collection("console")]
public class NumericLiteralRunTests
{
    [Fact]
    public void Pure_literal_expressions_branch_adaptation_and_generic_inference_run_cleanly()
    {
        var dir = Package(
            ("lyric.toml", AppManifest),
            ("src/main.lyr", """
                import std.core { Add };
                import std.io { println };

                fn pickMax<T :: [Ordered]>(a: T, b: T): T {
                    return if (a > b) a else b;
                }

                fn clampVal<T :: [Ordered]>(v: T, lo: T, hi: T): T {
                    if (v < lo) { return lo; }
                    if (v > hi) { return hi; }
                    return v;
                }

                fn addPair<T :: [Add<Out = T>]>(a: T, b: T): T {
                    return a + b;
                }

                fn main(): void {
                    let size: uint64 = 64 * 1024;
                    let mask: uint8 = 1 << 7;
                    let half: float32 = 1.0 / 2.0;
                    let diff: int8 = 200 - 100;
                    let c = mask > 0;
                    let u: uint32 = 42;
                    let a = if (c) u else 0;
                    let a0 = if (!c) u else 0;
                    let b = if (!c) 0 else u;
                    let b0 = if (c) 0 else u;
                    let m = match (2) {
                        1 => 0,
                        2 => 7,
                        _ => u,
                    };
                    let f: float32 = 3.5;
                    let mx = pickMax(0.0, f);
                    let u16: uint16 = 50;
                    let cl = clampVal(u16, 0, 100);
                    let sm = addPair(0, u16);
                    println(f"{size} {mask} {half} {diff} | {a} {a0} {b} {b0} {m} | {mx} {cl} {sm}");
                }
                """));
        Assert.Equal("65536 128 0.5 100 | 42 0 42 0 7 | 3.5 50 50\n",
            BuildAndRun(dir, "app", "build", "-C", dir));
    }
}
