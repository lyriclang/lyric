using Lyric5.Compiler;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// A module <c>let</c> whose value the compiler knows — a literal, or integer arithmetic on literals
/// and on other such bindings that cannot fail — is that value where it is read: no slot in the C,
/// no line in the init function. What can fail at the start, and every <c>var</c>, keeps its slot.
/// </summary>
[Collection("console")]
public class FoldedBindingTests
{
    private static string Emit(string source)
    {
        var result = TestCompiler.Lower("fold.lyr", source);
        var rendered = new StringWriter();
        result.Diagnostics.RenderText(rendered);
        Assert.True(result.Ok && result.Ir is not null, rendered.ToString());
        return CEmitter.Join(CEmitter.Emit(result.Ir!, result.Sources, TestCompiler.Stdlib));
    }

    [Fact]
    public void A_literal_or_a_sum_of_literals_has_no_slot()
    {
        var c = Emit("""
            import std.io { println };

            let limit = 10;
            let twice = limit * 2 + 1;
            let name = "lyric";
            let ratio: float = 0.5;
            let small: int8 = -128;
            let rest = -7 % 3;

            fn main(): void {
                println(f"{limit} {twice} {name} {ratio} {small} {rest}");
            }
            """);
        Assert.DoesNotContain("lyr_g_", c);
        // the value is at the read
        Assert.Contains("INT64_C(21)", c);
    }

    [Fact]
    public void What_can_fail_at_the_start_keeps_its_slot_and_its_line()
    {
        var c = Emit("""
            let tight: int8 = 100;
            let over: int8 = tight * 2;
            let zero = 0;
            let divided = 10 / zero;
            let least: int8 = -128;
            let remainder: int8 = least % -1;
            var counter = 1;
            let called = counter + 1;

            fn main(): void {
                counter = counter + 1;
            }
            """);
        foreach (var name in new[] { "over", "divided", "remainder", "counter", "called" })
            Assert.Matches($@"\blyr_g_\w*_{name}\b", c);
    }

    [Fact]
    public void A_folded_binding_reads_as_its_value_at_run_time()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };

            let limit = 10;
            let twice = limit * 2 + 1;
            let big: uint8 = 200;
            let shrunk: uint8 = big - 150;
            let negative = -limit / 3;
            let rest = -7 % 3;
            let word = "folded";
            let flag = true;

            fn main(): void {
                var t = 0;
                for (i in 0..limit) {
                    t = t + i + twice;
                }
                println(f"{t} {twice} {shrunk} {negative} {rest} {word} {flag}");
            }
            """));
        Assert.Equal("255 21 50 -3 -1 folded true\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }
}
