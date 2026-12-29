using Lyric.Core;
using Lyric.Ir;
using Lyric.Ir.Lowering;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Ir;

/// <summary>
/// Where a value held as its place gets a copy (08 §5 rule 1), and where it does not: a copy is
/// made only where something on the way can write the place. What the programs compute,
/// <c>EvaluationOrderTests</c> of <c>Lyric5.Tests</c> runs.
/// </summary>
public class HeldValueTests
{
    private const string Types = """
        struct V {
            x: int,
            y: int,
            fn add(r: V): V { return V { x = this.x + r.x, y = this.y + r.y }; }
        }

        fn load(xs: V[], i: int): V { return xs[i]; }

        """;

    private static IrFunction Lowered(string source, string name)
    {
        var sm = new SourceManager();
        var id = sm.AddVirtual("test.lyr", Types + source);
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de)
        {
            ModuleLoader = StdlibLoader.ForRoot(Path.Combine(RepoRoot(), "stdlib5"), sm, de),
        };
        comp.AddModule(new Parser(sm, id, de).ParseModule());
        var binding = comp.Resolve();
        var types = Semantics.Analyze(comp, binding, de);
        if (de.HasErrors)
        {
            var writer = new StringWriter();
            de.RenderText(writer);
            Assert.Fail("source did not type-check:\n" + writer);
        }

        var ir = ModuleLowerer.Lower(comp, binding, types, de, verify: true, optimize: false);
        Assert.NotNull(ir);
        return ir!.Functions.Single(f => f.Name == "main." + name);
    }

    private static string RepoRoot(
        [System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    /// <summary>What made the receiver of the last call of <c>add</c> in the function.</summary>
    private static IrOp ReceiverOfTheLastAdd(IrFunction function)
    {
        var ops = function.Blocks.SelectMany(b => b.Insts).ToList();
        var call = ops.OfType<Call>().Last(c => c.Args.Length == 2 && function.Temps[c.Args[1].Value].Type is IrStructType);
        return ops.Single(op => IrShape.DestOf(op) == call.Args[0]);
    }

    [Fact]
    public void A_local_no_argument_writes_is_not_copied()
    {
        var function = Lowered("""
            fn hot(start: V, a: V[], b: V[]): V {
                var sum = start;
                var i = 0;
                while (i < 4) {
                    sum = sum.add(load(a, i).add(load(b, i)));
                    i += 1;
                }
                return sum;
            }
            fn main(): void { let none = [V { x = 1, y = 1 }]; hot(V { x = 0, y = 0 }, none, none); }
            """, "hot");
        Assert.IsType<LoadLocal>(ReceiverOfTheLastAdd(function));
    }

    [Fact]
    public void A_field_without_var_is_not_copied()
    {
        var function = Lowered("""
            class Box { v: V }
            fn fixedPlace(box: Box, a: V[]): V { return box.v.add(load(a, 0)); }
            fn main(): void { let v = V { x = 1, y = 1 }; fixedPlace(Box { v = v }, [v]); }
            """, "fixedPlace");
        Assert.IsType<LoadField>(ReceiverOfTheLastAdd(function));
    }

    [Fact]
    public void A_field_an_argument_can_write_is_copied_where_it_was_read()
    {
        var function = Lowered("""
            class Box { var v: V }
            fn written(box: Box, a: V[]): V { return box.v.add(load(a, 0)); }
            fn main(): void { let v = V { x = 1, y = 1 }; written(Box { v = v }, [v]); }
            """, "written");
        Assert.IsType<StructCopy>(ReceiverOfTheLastAdd(function));
    }

    [Fact]
    public void A_field_nothing_is_evaluated_after_is_not_copied()
    {
        var function = Lowered("""
            class Box { var v: V }
            fn quiet(box: Box, other: V): V { return box.v.add(other); }
            fn main(): void { let v = V { x = 1, y = 1 }; quiet(Box { v = v }, v); }
            """, "quiet");
        Assert.IsType<LoadField>(ReceiverOfTheLastAdd(function));
    }

    [Fact]
    public void A_local_held_across_a_branch_that_does_not_write_it_is_not_copied()
    {
        var function = Lowered("""
            fn held(sum: V, a: V[], first: bool): V { return sum.add(if (first) load(a, 0) else load(a, 1)); }
            fn main(): void { let v = V { x = 1, y = 1 }; held(v, [v, v], true); }
            """, "held");
        Assert.IsType<LoadLocal>(ReceiverOfTheLastAdd(function));
    }

    [Fact]
    public void A_local_that_one_branch_writes_is_copied()
    {
        var function = Lowered("""
            fn held(a: V[], first: bool): V {
                var sum = a[0];
                return sum.add(if (first) (sum = a[1]) else load(a, 0));
            }
            fn main(): void { let v = V { x = 1, y = 1 }; held([v, v], true); }
            """, "held");
        Assert.IsType<StructCopy>(ReceiverOfTheLastAdd(function));
    }
}
