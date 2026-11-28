using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// End-to-end tests for <c>if (let pat = expr) thenExpr else elseExpr</c> in expression position:
/// optional unwrapping, enum variant matching, tuple patterns, chained branches, value blocks,
/// diverging branches, null widening, and comptime evaluation.
/// </summary>
[Collection("console")]
public class IfLetExprTests
{
    [Fact]
    public void If_let_expressions_run_all_forms_and_produce_expected_values()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };

            enum Res {
                Ok(int),
                Fallback(int),
                Fail,
            }

            class Boom :: [Error] {
                fn message(): string { return "boom"; }
            }

            fn maybe(flag: bool): ?int {
                return if (flag) 21 else null;
            }

            fn risky(ok: bool): int throws Boom {
                let r = if (ok) Res.Ok(9) else Res.Fail;
                return if (let .Ok(x) = r) x else throw Boom { };
            }

            fn main(): void {
                let optSome: ?int = 10;
                let optNone: ?int = null;

                let a = if (let v = optSome) v * 2 else 0;
                let b = if (let v = optNone) v * 2 else 99;
                let c = if (let v = optSome) {
                    let doubled = v + v;
                    doubled + 1
                } else {
                    0
                };

                let r1 = Res.Fail;
                let r2 = Res.Fallback(7);
                let d = if (let .Ok(x) = r1) x else if (let .Fallback(z) = r2) z + 3 else 0;

                let pair: ?(int, int) = (4, 5);
                let e = if (let (x, y) = pair) x * y else 0;

                let flag = false;
                let f = if (flag) 100 else if (let v = optSome) v + 5 else 0;

                let g = (if (let v = optSome) v else null) ?? -1;
                let h = (if (let v = optNone) v else null) ?? -1;

                let threw = try risky(false) catch (_) -7;
                let kept = try risky(true) catch (_) -7;

                let ct = comptime {
                    let x = if (let v = maybe(true)) v * 2 else 0;
                    x
                };

                let tailFn = (o: ?int) => {
                    if (let v = o) { v + 1 } else { -1 }
                };

                println(f"{a} {b} {c} {d} {e} {f} {g} {h} {threw} {kept} {ct} {tailFn(optSome)} {tailFn(optNone)}");
            }
            """));
        Assert.Equal("20 99 21 10 20 15 10 -1 -7 9 42 11 -1\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }
}
