using Lyric.Compiler;
using Lyric.Core;
using Lyric.Ir;
using Lyric.Ir.Interp;

namespace Lyric.Tests.Ir;

/// <summary>The hoisting pass lowers what the <c>comptime</c> sites reach and leaves the rest
/// stubs: the values are the same, and a stub never runs.</summary>
public sealed class ComptimeSitesTests
{
    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    private static CompileResult Lowered(string source)
    {
        var result = SourceCompiler.Lower(ScriptSource.FromBuffer(Path.Combine(RepoRoot(), "app.lyr"), source, "app"),
            new CompilerOptions { StdlibRoot = Path.Combine(RepoRoot(), "stdlib5"), RootPackage = "app" });
        Assert.True(result.Ir is not null, string.Join('\n', result.Diagnostics.Diagnostics.Select(d => d.Code + " " + d.Message)));
        return result;
    }

    /// <summary>The initializer of a module reads no global before it has stored it.</summary>
    private static void InitializerReadsOnlyWhatItFilled(IrModule module)
    {
        var init = module.Functions[module.GlobalInit!.Value.Value];
        var filled = new HashSet<int>();
        foreach (var op in init.Blocks.SelectMany(b => b.Insts))
        {
            if (op is StoreGlobal stored) filled.Add(stored.Global.Value);
            if (op is LoadGlobal read)
                Assert.True(filled.Contains(read.Global.Value), $"'{module.Globals[read.Global.Value].Name}' is read and was never filled");
        }
    }

    /// <summary>A binding with a site that only an initializer reads — one that does more than give
    /// its value, so that it runs whether or not its own binding is read — has its value. Both ways
    /// through the hoisting pass: the site alone, narrow, and the site inside an operator, whole.</summary>
    [Theory]
    [InlineData("comptime (6 * 7)")]
    [InlineData("comptime 6 * 7")]
    [InlineData("comptime 41 == 41")]
    [InlineData("twice(comptime 21)")]
    public void A_running_initializer_reads_a_filled_binding(string answer)
    {
        var result = Lowered($$"""
            fn twice(value: int): int { return value * 2; }

            fn announced<T>(value: T): T { return value; }

            let answer = {{answer}};
            let read = announced(answer);

            fn main(): void {}
            """);
        InitializerReadsOnlyWhatItFilled(result.Ir!);
    }

    /// <summary>A type the sites use and never make into an interface value has no table among
    /// them: its methods are stubs there, without the receiver a table's methods take.</summary>
    [Fact]
    public void A_table_of_a_type_the_sites_do_not_reach_names_no_stub()
    {
        Lowered("""
            interface Show {
                fn show(): int;
                fn twice(): int { return this.show() * 2; }
            }

            struct Outside :: [Show] { x: int, fn show(): int { return this.x; } }

            struct Never :: [Show] { x: int, fn show(): int { return this.x; } }

            fn counted(): int {
                let held: Show = Outside { x = 3 };
                return held.twice() + Never { x = 1 }.x;
            }

            let answer = comptime counted();

            fn main(): void { let _ = answer + Never { x = 1 }.show(); }
            """);
    }

    /// <summary>What a site runs is found through everything that can name a function: a value of
    /// an interface type, a lambda, a generic type, an extension, a binding's initializer, a
    /// default method and a function passed as a value. A function missed would stop the evaluation with an
    /// internal error.</summary>
    [Fact]
    public void A_site_reaches_what_it_runs()
    {
        var result = Lowered("""
            interface Shape {
                fn area(): int;
                fn twiceTheArea(): int { return this.area() * 2; }
            }

            struct Square :: [Shape] {
                side: int,
                pub fn area(): int { return this.side * this.side; }
            }

            struct Holder<T> {
                held: T,
                pub fn get(): T { return this.held; }
            }

            extend int {
                pub fn doubled(): int { return this * 2; }
            }

            let base: int = seven();

            fn seven(): int { return 7; }

            fn seven2(x: int): int { return 7 * x + x; }

            fn through(shape: Shape): int { return shape.twiceTheArea(); }

            fn apply(f: fn(int) -> int, x: int): int { return f(x); }

            fn all(): int {
                var total = through(Square { side = 3 });
                total += apply((x: int) => x + base, 1);
                total += Holder<int> { held = 5 }.get();
                total += 4.doubled();
                total += apply(seven2, 1);
                if (Square { side = 1 }.area() == 1) {
                    total += 100;
                }
                return total;
            }

            fn main(): void { let _ = comptime all(); }
            """);

        var value = Assert.Single(result.ComptimeValues!.Values.OfType<IntConst>(), c => c.Value > 100);
        Assert.Equal(18UL + 8 + 5 + 8 + 8 + 100, value.Value);
    }

    /// <summary>A lowering refusal in a function no site runs is said by a check that lowers the
    /// program, as <c>lyric check</c> and a build do. One that lowers for the sites alone, as an
    /// editor's, says it no more than it does of a program without a site.</summary>
    [Theory]
    [InlineData("let answer = comptime (6 * 7);")]
    [InlineData("")]
    public void A_refusal_in_a_function_no_site_runs_is_the_programs_lowering_to_say(string site)
    {
        var source = $$"""
            struct Wrap<T> { held: T, }

            fn deeper<T>(x: T, n: int): void {
                if (n > 0) {
                    deeper(Wrap<T> { held = x }, n - 1);
                }
            }

            fn unused(): void { deeper(1, 3); }

            {{site}}

            fn main(): void {}
            """;
        IReadOnlyList<Diagnostic> Checked(bool lower) => SourceCompiler.Check(
            ScriptSource.FromBuffer(Path.Combine(RepoRoot(), "app.lyr"), source, "app"),
            new CompilerOptions { StdlibRoot = Path.Combine(RepoRoot(), "stdlib5"), RootPackage = "app", Lower = lower })
            .Diagnostics.Diagnostics;

        Assert.Contains(Checked(lower: true), d => d.Code == "LYR-SEM0197");
        Assert.DoesNotContain(Checked(lower: false), d => d.Severity == Severity.Error);
    }

    /// <summary>A check cancelled while its sites are evaluated stops inside the evaluation, at the
    /// next function, not behind it: an editor's next keystroke does not wait for the pass. Both
    /// ways an editor checks.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_cancelled_check_stops_inside_the_sites(bool project)
    {
        using var stop = new CancellationTokenSource();
        var progress = new CancelAtTheSites(stop);
        var source = ScriptSource.FromBuffer(Path.Combine(RepoRoot(), "app.lyr"),
            "let answer = comptime (6 * 7);\n\nfn main(): void {}\n", "app");
        var options = new CompilerOptions
        {
            StdlibRoot = Path.Combine(RepoRoot(), "stdlib5"), RootPackage = "app",
            Lower = false, Progress = progress, Cancellation = stop.Token,
        };

        Assert.ThrowsAny<OperationCanceledException>(() =>
            project ? SourceCompiler.CheckProject([source], options) : SourceCompiler.Check(source, options));

        Assert.True(progress.Began);
        Assert.False(progress.Ended, "the evaluation ran to its end before the cancellation was seen");
    }

    /// <summary>Cancels as the evaluation of the sites begins.</summary>
    private sealed class CancelAtTheSites(CancellationTokenSource stop) : ICompilerProgress
    {
        public bool Began { get; private set; }
        public bool Ended { get; private set; }

        public void BeginPhase(Phase phase, string detail = "")
        {
            if (detail != SourceCompiler.SitesDetail) return;
            Began = true;
            stop.Cancel();
        }

        public void EndPhase(TimeSpan? elapsedOverride = null)
        {
            if (Began) Ended = true;
        }

        public void UpdateDetail(string detail) { }

        public void ReportPhase(Phase phase, string detail, TimeSpan elapsed) { }
    }

    /// <summary>A stub has no body: run, it would answer with whatever an empty one gives, so the
    /// interpreter stops and names it.</summary>
    [Fact]
    public void A_stub_never_runs()
    {
        var stub = new IrFunction("app.unlowered", new IrScalarType(IrScalar.Void), 0, [], [], []) { Elided = true };
        var interpreter = new Interpreter(new IrModule([stub]), budget: 100, overflowChecks: true);

        var stopped = Assert.Throws<InternalCompilationException>(() => interpreter.Run(new FunctionId(0)));

        Assert.Contains("app.unlowered", stopped.Message);
    }
}
