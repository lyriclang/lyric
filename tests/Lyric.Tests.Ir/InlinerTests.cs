using Lyric.Core;
using Lyric.Ir;
using Lyric.Ir.Lowering;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Ir;

/// <summary>
/// The inliner, observed on real lowered code: the call disappears, the verifier stays silent,
/// and the boundaries — an error path of the callee's own, recursion, size — hold. What inlined code COMPUTES is covered
/// by the VM tests, which run the whole pipeline with the pass on.
/// </summary>
public class InlinerTests
{
    /// <summary>Source to optimized IR, verifier on: a malformed splice throws here rather than
    /// surfacing as a wrong value later.</summary>
    private static IrModule Optimized(string source)
    {
        var sm = new SourceManager();
        var id = sm.AddVirtual("test.lyr", source);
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

        var ir = ModuleLowerer.Lower(comp, binding, types, de, verify: true, optimize: true);
        Assert.NotNull(ir);
        return ir!;
    }

    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    private static IrFunction Main(IrModule module) =>
        module.Functions.Single(f => f.Name == "main.main");

    private static IEnumerable<IrOp> Ops(IrFunction function) =>
        function.Blocks.SelectMany(b => b.Insts);

    // ------------------------------------------------------------------ the pass fires

    [Fact]
    public void A_small_callee_is_inlined_and_pruned()
    {
        var module = Optimized("""
            fn double(n: int): int { return n * 2; }
            fn main(): int { return double(21); }
            """);

        // The call is gone from main, and the callee — nobody calls it now — is gone from the
        // module: inlining and the reachability pruning cooperate in one run.
        Assert.DoesNotContain(Ops(Main(module)), op => op is Call);
        Assert.DoesNotContain(module.Functions, f => f.Name == "main.double");
    }

    [Fact]
    public void A_chain_of_small_calls_collapses_in_one_pass()
    {
        var module = Optimized("""
            fn a(n: int): int { return n + 1; }
            fn b(n: int): int { return a(n) + 1; }
            fn main(): int { return b(40); }
            """);

        Assert.DoesNotContain(Ops(Main(module)), op => op is Call);
        Assert.Equal(["main.main", "<globals>"], module.Functions.Select(f => f.Name)); // 'a' and 'b' are gone
    }

    [Fact]
    public void A_void_callee_is_inlined()
    {
        var module = Optimized("""
            class Counter { var value: int }

            let state = Counter { value = 0 };

            fn bump(): void { state.value = state.value + 1; }
            fn main(): int { bump(); bump(); return state.value; }
            """);

        Assert.DoesNotContain(Ops(Main(module)), op => op is Call);
    }

    [Fact]
    public void A_callee_returning_from_two_blocks_routes_through_one_local()
    {
        var module = Optimized("""
            fn pick(n: int): int { if (n > 0) { return 1; } return 2; }
            fn main(): int { return pick(5); }
            """);

        var main = Main(module);
        Assert.DoesNotContain(Ops(main), op => op is Call);

        // Both returns feed the same synthetic local; the continuation reads it exactly once.
        var result = main.Locals.Single(l => l.Name == "__inl_ret");
        Assert.Equal(2, Ops(main).OfType<StoreLocal>().Count(s => s.Local == result.Id));
        Assert.Equal(1, Ops(main).OfType<LoadLocal>().Count(l => l.Local == result.Id));
    }

    // A value method takes the caller's local as its receiver, loaded before the arguments. An
    // argument that is itself inlined cuts the block between that load and the call.
    [Fact]
    public void A_value_method_is_inlined_when_its_argument_was_inlined_first()
    {
        var module = Optimized("""
            struct Pair {
                n: int,
                fn plus(m: int): int { return this.n + m; }
            }
            fn twice(n: int): int { return n * 2; }
            fn main(): int { let p = Pair { n = 40 }; return p.plus(twice(1)); }
            """);

        Assert.DoesNotContain(Ops(Main(module)), op => op is Call);
    }

    // ------------------------------------------------------------------ the boundaries hold

    [Fact]
    public void A_recursive_callee_stays_a_call()
    {
        var module = Optimized("""
            fn fac(n: int): int { return if (n <= 1) 1 else n * fac(n - 1); }
            fn main(): int { return fac(5); }
            """);

        // The body was spliced into main once — but inside the copy the self call remains, and
        // the function itself therefore survives the pruning.
        Assert.Contains(module.Functions, f => f.Name == "main.fac");
        Assert.Contains(Ops(Main(module)), op => op is Call);
    }

    // 'A_caller_with_handlers_is_left_alone' and 'A_callee_with_handlers_is_not_spliced' retired
    // with the handler tables (M5 S1b): the error path is explicit edges now (design/v5/spec/01
    // L5), and a splice keeps them. What stays a call is a callee with an error path of its own.

    [Fact]
    public void A_caller_with_an_error_path_still_takes_a_splice()
    {
        var module = Optimized("""
            class Boom :: [Error] { fn message(): string { return "boom"; } }

            fn risky(): int throws Boom { return 1; }
            fn small(): int { return 2; }

            fn main(): int {
                try { return risky() + small(); }
                catch (_: Boom) { return 0; }
            }
            """);

        // 'small' is spliced; 'risky' throws and stays a call, its error edge after it.
        Assert.Single(Ops(Main(module)).OfType<Call>());
        Assert.Contains(Main(module).Blocks, b => b.Terminator is ErrorBranch);
    }

    [Fact]
    public void A_throwing_callee_is_not_spliced()
    {
        var module = Optimized("""
            class Boom :: [Error] { fn message(): string { return "boom"; } }

            fn risky(): int throws Boom { return 1; }

            fn main(): int throws Boom { return try risky(); }
            """);

        // Its bottom propagates into ITS caller's slot; spliced, it would mean another function's.
        Assert.Contains(Ops(Main(module)), op => op is Call);
    }

    [Fact]
    public void A_callee_with_its_own_error_path_is_not_spliced()
    {
        var module = Optimized("""
            class Boom :: [Error] { fn message(): string { return "boom"; } }

            fn risky(): int throws Boom { return 1; }

            fn guarded(): int {
                try { return risky(); }
                catch (_: Boom) { return 0; }
            }

            fn main(): int { return guarded(); }
            """);

        Assert.Contains(Ops(Main(module)), op => op is Call);
    }

    [Fact]
    public void A_large_callee_stays_a_call()
    {
        // Twenty-five additions put the body over the 24-op budget.
        var terms = string.Join(" + ", Enumerable.Repeat("n", 26));
        var module = Optimized(
            "fn wide(n: int): int { return " + terms + "; }\n" +
            "fn main(): int { return wide(1); }");

        Assert.Contains(Ops(Main(module)), op => op is Call);
    }

    // ------------------------------------------------------------------ what travels along

    [Fact]
    public void Spliced_instructions_keep_the_callee_spans()
    {
        const string source = """
            fn double(n: int): int { return n * 2; }
            fn main(): int { return double(21); }
            """;
        var module = Optimized(source);

        // The copied BinOp still points at 'n * 2' in the CALLEE, which is what makes a panic
        // name the right line after inlining.
        var multiply = Ops(Main(module)).OfType<BinOp>().Single(b => b.Kind == IrBinKind.Mul);
        Assert.Equal(source.IndexOf("n * 2", StringComparison.Ordinal), multiply.Span.Start);
    }

    [Fact]
    public void A_spliced_function_of_the_standard_library_takes_the_calls_place()
    {
        const string source = """
            import std.test { assertEq };
            fn main(): int { assertEq(1, 2); return 0; }
            """;
        var module = Optimized(source);
        var main = Main(module);

        // A trace names main: it has to name a line of main's file with it.
        Assert.DoesNotContain(Ops(main).OfType<Call>(),
            c => module.Functions[c.Target.Value].Name.StartsWith("std.test.assertEq", StringComparison.Ordinal));
        var file = Ops(main).First().Span.File;
        // a default argument is a constant written where the parameter is; a constant is in no trace
        Assert.All(Ops(main).Where(op => op is not Const), op => Assert.Equal(file, op.Span.File));
        Assert.All(main.Blocks, block => Assert.Equal(file, block.Terminator!.Span.File));
    }
}
