using Lyric.Compiler;
using Lyric5.Compiler;

namespace Lyric5.Tests;

/// <summary>
/// A function no other translation unit names is <c>static</c> in the C: the C compiler may drop
/// the copy it inlined, and the linker has no symbol for it. What the entry, the initializer,
/// an interface table, an export or another unit reaches by name keeps its external linkage.
/// </summary>
public class StaticFunctionTests
{
    private const string Program = """
        import std.io { println };

        interface Named { fn name(): string; }
        struct Thing :: [Named] { fn name(): string { return label(); } }

        let table: int = compute();

        fn compute(): int { return 3; }
        fn label(): string { return "thing"; }
        fn helper(n: int): int { return n * 2; }
        fn twice<T>(x: T): T { return x; }
        fn show(n: Named): string { return n.name(); }

        fn main(): int {
            let f = (n: int) => helper(n) + 1;
            println(show(Thing { }));
            println(f"{f(table)} {twice<int>(4)}");
            return 0;
        }
        """;

    private static CompileResult Lowered()
    {
        var result = TestCompiler.Lower("static.lyr", Program);
        var rendered = new StringWriter();
        result.Diagnostics.RenderText(rendered);
        Assert.True(result.Ok && result.Ir is not null, rendered.ToString());
        return result;
    }

    [Fact]
    public void A_function_only_its_own_unit_calls_is_static_and_the_rest_is_not()
    {
        var result = Lowered();
        var c = CEmitter.Join(CEmitter.Emit(result.Ir!, result.Sources, TestCompiler.Stdlib));

        // called from the module's own unit alone: by a closure, by the initializer, by a method
        Assert.Contains("static int64_t lyr__app_main_helper(", c);
        Assert.Contains("static int64_t lyr__app_main_compute(", c);
        Assert.Matches(@"static \w+ ?\* ?lyr__app_main_label\(", c);
        // the entry and the interface table's method are named by code the unit does not hold
        Assert.DoesNotContain("static LYR_NOINLINE", c);
        Assert.DoesNotMatch(@"static [^\n(]*lyr__app_main_Thing_name\(", c);
        // a generic instance is a unit of its own, and the module calls it
        Assert.DoesNotMatch(@"static [^\n(]*lyr__app_main_twice\w*\(", c);
    }

    [Fact]
    public void The_header_names_no_function_and_each_unit_declares_what_its_own_text_names()
    {
        var result = Lowered();
        var units = CEmitter.EmitUnits(result.Ir!, result.Sources, TestCompiler.Stdlib);

        // a signature that changes must not change the header every unit reads
        Assert.DoesNotContain("lyr__app_main_", units.HeaderText);
        Assert.DoesNotContain("/* prototypes", units.HeaderText);

        var module = Assert.Single(units.Modules, m => m.Text.Contains("lyr__app_main_helper(")).Text;
        Assert.Contains("static int64_t lyr__app_main_helper(", module);
        Assert.DoesNotMatch(@"static [^\n(]*lyr__app_main_compute\(", module);

        // the initializer lives in the entry unit and calls compute, which another unit defines: the entry unit declares it
        Assert.Matches(@"(?m)^[^\n{]*lyr__app_main_compute\([^\n{]*\);$", units.EntryText);
        // a generic instance lives in a unit of its own and the module's unit names it
        Assert.Matches(@"(?m)^[^\n{]*lyr__app_main_twice\w*\([^\n{]*\);$", module);
    }
}
