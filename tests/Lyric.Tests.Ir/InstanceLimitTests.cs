using System.Text;
using Lyric.Compiler;
using Lyric.Core;
using Lyric.Ir;
using Lyric.Ir.Lowering;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Ir;

/// <summary>
/// How many instances of generic functions a program may ask for: a finite program is not refused
/// for its size, a lowering that gives up says so once, and it says nothing a whole build would not.
/// </summary>
public class InstanceLimitTests
{
    /// <summary>A program that asks for <paramref name="types"/> squared instances of one generic
    /// function, a chain two deep.</summary>
    private static string Wide(int types)
    {
        var source = new StringBuilder();
        for (var i = 0; i < types; i++) source.Append($"struct T{i} {{ x: int, }}\n");
        source.Append("fn two<A, B>(): int { return 1; }\n");
        source.Append("fn row<A>(): int {\n    var n = 0;\n");
        for (var i = 0; i < types; i++) source.Append($"    n += two<A, T{i}>();\n");
        source.Append("    return n;\n}\nfn main(): void {\n    var n = 0;\n");
        for (var i = 0; i < types; i++) source.Append($"    n += row<T{i}>();\n");
        source.Append("    let _ = n;\n}\n");
        return source.ToString();
    }

    private static (IrModule? Ir, DiagnosticEngine Diagnostics) Lower(string source, int? maxInstances = null)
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
        Assert.False(de.HasErrors, "the source did not type-check");

        var ir = maxInstances is { } max
            ? ModuleLowerer.Lower(comp, binding, types, de, optimize: false, maxInstances: max)
            : ModuleLowerer.Lower(comp, binding, types, de, optimize: false);
        return (ir, de);
    }

    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    [Fact]
    public void A_finite_program_of_more_than_twenty_thousand_instances_is_lowered()
    {
        var (ir, de) = Lower(Wide(142));
        Assert.DoesNotContain(de.Diagnostics, d => d.Severity == Severity.Error);
        Assert.NotNull(ir);
        Assert.True(ir!.Functions.Count > 142 * 142, $"{ir.Functions.Count} functions");
    }

    [Fact]
    public void A_lowering_that_runs_out_of_instances_says_it_once_and_names_both_reasons()
    {
        // Ten functions ask for instances: every one after the last that fitted would say so again.
        var source = new StringBuilder("fn one<T>(): int { return 1; }\n");
        for (var i = 0; i < 12; i++) source.Append($"struct S{i} {{ x: int, }}\n");
        for (var i = 0; i < 10; i++) source.Append($"fn f{i}(): int {{ return one<S{i}>(); }}\n");
        source.Append("fn main(): void {\n    var n = 0;\n");
        for (var i = 0; i < 10; i++) source.Append($"    n += f{i}();\n");
        source.Append("    let _ = n;\n}\n");

        var (ir, de) = Lower(source.ToString(), maxInstances: 3);

        Assert.Null(ir);
        var refusal = Assert.Single(de.Diagnostics, d => d.Severity == Severity.Error);
        Assert.Equal("LYR-SEM0197", refusal.Code);
        Assert.Contains("more than 3 instances", refusal.Message);
        Assert.Contains("does not end", refusal.Message);
        Assert.Contains("too large", refusal.Message);
    }

    [Fact]
    public void A_refused_lowering_of_several_roots_says_no_warning_a_whole_build_leaves_out()
    {
        // 'grow' asks for itself without end; the module is checked and lowered as a package's are.
        const string source = """
            pub struct W<T> { v: T, }

            pub fn grow<T>(x: T, n: int): int {
                if (n == 0) { return 0; }
                return grow(W<T> { v = x }, n - 1);
            }

            @Allow("unused-variable")
            pub fn quiet(): int {
                let spare = 1;
                return 2;
            }

            fn main(): void { let _ = grow(1, 3) + quiet(); }
            """;

        var result = SourceCompiler.CheckProject(
            [ScriptSource.FromBuffer(Path.Combine(RepoRoot(), "app.lyr"), source, "app")],
            new CompilerOptions { StdlibRoot = Path.Combine(RepoRoot(), "stdlib5") });

        Assert.Null(result.Ir);
        var diagnostics = result.Diagnostics.Diagnostics;
        Assert.Contains(diagnostics, d => d.Code == "LYR-SEM0197");
        Assert.DoesNotContain(diagnostics, d => d.Severity == Severity.Warning);
    }
}
