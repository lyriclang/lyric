using System.Runtime.CompilerServices;
using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Sema;

/// <summary>
/// Four findings of the diagnostics round, each about a message rather than a rule.
///
/// <para>They share a shape worth naming: none of them changed what compiles, and all four cost a
/// reader time. A suggestion that cannot be followed, an error whose consequences are reported as
/// three more errors, an ambiguity between a function and itself, and a declaration that was
/// accepted and then ignored.</para>
/// </summary>
public class DiagnosticQualityTests
{
    private static string RepoRoot([CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    private static DiagnosticEngine Check(string source, bool withStdlib = false)
    {
        var sm = new SourceManager();
        var id = sm.AddVirtual("test.lyr", source);
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de);
        if (withStdlib)
            comp.ModuleLoader = StdlibLoader.ForRoot(Path.Combine(RepoRoot(), "stdlib5"), sm, de);
        comp.AddModule(new Parser(sm, id, de).ParseModule());
        Semantics.Analyze(comp, comp.Resolve(), de);
        return de;
    }

    private static string MessageOf(DiagnosticEngine de, string code) =>
        de.Diagnostics.Where(d => d.Code == code).Select(d => d.Message).FirstOrDefault() ?? "";

    // ---------------------------------------------------------- a type where a value belongs

    /// <summary>
    /// <c>LYR-SEM0052</c> suggested <c>'X { … }'</c> for every type symbol there is.
    ///
    /// <para>Only a struct or a class can take that advice. An enum is built through a variant, an
    /// interface is not built at all, and <c>let i = int;</c> was answered with "did you mean
    /// 'int { … }'?" — a form the language does not have. A suggestion costs the reader the time
    /// it takes to try it, which is why a wrong one is worse than none.</para>
    /// </summary>
    [Fact]
    public void A_class_still_gets_the_brace_form()
    {
        var de = Check("""
            class C { n: int }
            fn main(): int { let c = C; return 0; }
            """);

        Assert.Contains("C { … }", MessageOf(de, "LYR-SEM0052"), StringComparison.Ordinal);
    }

    /// <summary>An enum is reached through a variant, and the message names one that exists.</summary>
    [Fact]
    public void An_enum_is_pointed_at_a_variant()
    {
        var de = Check("""
            enum Shape { Round, Square, }
            fn main(): int { let s = Shape; return 0; }
            """);

        var message = MessageOf(de, "LYR-SEM0052");
        Assert.Contains("Shape.Round", message, StringComparison.Ordinal);
        Assert.DoesNotContain("Shape { … }", message, StringComparison.Ordinal);
    }

    /// <summary>
    /// An interface, an alias and a builtin get NO suggestion. Each of them used to get one that
    /// cannot be written.
    /// </summary>
    [Theory]
    [InlineData("interface Named { fn name(): string; }", "Named")]
    [InlineData("type Alias = int;", "Alias")]
    [InlineData("", "int")]
    public void What_cannot_be_built_is_not_suggested(string declaration, string name)
    {
        var de = Check($$"""
            {{declaration}}
            fn main(): int { let x = {{name}}; return 0; }
            """);

        var message = MessageOf(de, "LYR-SEM0052");
        Assert.Contains("not a value", message, StringComparison.Ordinal);
        Assert.DoesNotContain("did you mean", message, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------- a destructuring that failed

    /// <summary>
    /// A failed destructuring binds its names anyway, at the error type.
    ///
    /// <para>Without it the names do not exist, and every use of them is a second diagnostic about
    /// the first one's consequence: <c>let (a, b) = 5;</c> answered <c>LYR-SEM0058</c> and then
    /// "unknown identifier 'a'" and "unknown identifier 'b'". Of the three, one was the
    /// mistake.</para>
    /// </summary>
    [Fact]
    public void A_failed_destructuring_does_not_make_its_names_unknown()
    {
        var de = Check("""
            fn main(): int {
                let (a, b) = 5;
                return a + b;
            }
            """);

        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0058");
        Assert.DoesNotContain(de.Diagnostics, d => d.Code == "LYR-SEM0002");
    }

    /// <summary>The arity mismatch is the same story and had the same ending.</summary>
    [Fact]
    public void A_destructuring_of_the_wrong_arity_does_not_either()
    {
        var de = Check("""
            fn pair(): (int, int) { return (1, 2); }
            fn main(): int {
                let (a, b, c) = pair();
                return a + b + c;
            }
            """);

        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0058");
        Assert.DoesNotContain(de.Diagnostics, d => d.Code == "LYR-SEM0002");
    }

    /// <summary>The control: a destructuring that WORKS still binds what it says it binds.</summary>
    [Fact]
    public void A_good_destructuring_is_unaffected()
    {
        var de = Check("""
            fn pair(): (int, int) { return (1, 2); }
            fn main(): int {
                let (a, b) = pair();
                return a + b;
            }
            """);

        Assert.False(de.HasErrors);
    }

    // ---------------------------------------------------------- a function against itself

    /// <summary>
    /// Importing one name twice made a call AMBIGUOUS between a function and itself.
    ///
    /// <para>Two copies of one symbol fit each other exactly by construction, so the overload set
    /// could not separate them — and the two notes under the message pointed at the same file,
    /// line and column. The set is deduplicated now; where a name arrives by two routes, none of
    /// them is the wrong one, and counting the function twice is what was wrong.</para>
    /// </summary>
    [Fact]
    public void A_name_imported_twice_is_one_function()
    {
        var de = Check("""
            import std.io { println };
            import std.io { println };

            fn main(): int { println("x"); return 0; }
            """, withStdlib: true);

        Assert.DoesNotContain(de.Diagnostics, d => d.Code == "LYR-SEM0086");
    }

    /// <summary>
    /// The control: two DIFFERENT functions of one count are still refused — at the declaration
    /// (04 D4), where the overlap is. The deduplication must not make them look like one.
    /// </summary>
    [Fact]
    public void Two_different_functions_of_one_count_are_refused()
    {
        var de = Check("""
            fn take(x: int, y: int64): int { return 1; }
            fn take(x: int64, y: int): int { return 2; }
            fn main(): int { return take(1, 1); }
            """);

        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0085");
    }

    // ---------------------------------------------------------- a parameter declared twice

    /// <summary>
    /// <c>fn f(x: int, x: int)</c> compiled, and the argument written for the second parameter
    /// went nowhere: the first won every lookup, so <c>f(1, 2)</c> returning <c>x</c> answered 1.
    ///
    /// <para>A parameter list is a scope like a module or a type body — the one scope nobody had
    /// asked about. A second binding of a name can only replace the first or be unreachable, and
    /// both readings silently discard an argument the caller wrote out.</para>
    /// </summary>
    [Fact]
    public void A_parameter_name_binds_once()
    {
        var de = Check("fn f(x: int, x: int): int { return x; }\nfn main(): int { return f(1, 2); }");

        var diagnostic = Assert.Single(de.Diagnostics, d => d.Code == "LYR-RES0001");
        Assert.Contains("parameter list", diagnostic.Message, StringComparison.Ordinal);
        Assert.NotNull(diagnostic.Labels);
    }

    /// <summary>A lambda's parameter list is one too.</summary>
    [Fact]
    public void A_lambdas_parameters_are_a_list_as_well()
    {
        var de = Check("""
            fn apply(f: fn(int, int) -> int): int { return f(1, 2); }
            fn main(): int { return apply((x: int, x: int): int => x); }
            """);

        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-RES0001");
    }

    /// <summary>
    /// The control: two parameters of DIFFERENT names are what every function has, and <c>_</c> is
    /// the deliberate non-name — it may repeat, as it does in a pattern.
    /// </summary>
    [Fact]
    public void Distinct_names_and_repeated_underscores_are_fine()
    {
        var de = Check("""
            fn f(x: int, y: int): int { return x + y; }
            fn g(_: int, _: int): int { return 0; }
            fn main(): int { return f(1, 2) + g(3, 4); }
            """);

        Assert.DoesNotContain(de.Diagnostics, d => d.Code == "LYR-RES0001");
    }

    [Fact]
    public void Call_argument_mismatch_labels_parameter_and_gives_conversion_help()
    {
        var de = Check("""
            fn takeText(msg: string): void {}
            fn takeInt(n: int): void {}
            fn takeArr(xs: int[]): void {}
            fn main(): void {
                takeText(42);
                takeInt(3.5);
                let opt: ?int = 1;
                takeInt(opt);
                let arr: int[2] = [1, 2];
                takeArr(arr);
            }
            """);
        var sem0001 = de.Diagnostics.Where(d => d.Code == "LYR-SEM0001").ToArray();
        Assert.Equal(4, sem0001.Length);
        Assert.Contains("parameter 'msg'", sem0001[0].PrimaryLabel);
        Assert.Contains(sem0001[0].Labels ?? [], l => l.Label.Contains("parameter 'msg'"));
        Assert.Contains(sem0001[0].Notes ?? [], n => n.Kind == NoteKind.Help && n.Message.Contains(".show()"));
        Assert.Contains(sem0001[1].Notes ?? [], n => n.Kind is NoteKind.Help or NoteKind.Suggestion && n.Message.Contains("as int"));
        Assert.Contains(sem0001[2].Notes ?? [], n => n.Kind == NoteKind.Help && n.Message.Contains("?? <default>"));
        Assert.Contains(sem0001[3].Notes ?? [], n => n.Kind is NoteKind.Help or NoteKind.Suggestion && n.Message.Contains(".toArray()"));
    }

    [Fact]
    public void Mutating_immutable_bindings_attaches_declaration_label()
    {
        var de = Check("""
            struct Box {
                fn bump(): void {
                    this.val = 1;
                }
                var val: int,
            }
            fn main(p: int): void {
                let x = 1;
                x = 2;
                p = 3;
            }
            """);
        var errs = de.Diagnostics.Where(d => d.Code == "LYR-SEM0019").ToArray();
        Assert.Equal(3, errs.Length);
        Assert.All(errs, e => Assert.NotEmpty(e.Labels ?? []));
    }

    [Fact]
    public void Generic_constraint_arity_exhaustiveness_and_branch_labels_are_tight()
    {
        var de = Check("""
            interface ShowIt { fn showIt(): string; }
            fn need<T :: [ShowIt]>(x: T): string { return x.showIt(); }
            struct Pair<A, B> { a: A, b: B, }
            enum Color { Red, Green, Blue, }
            fn pick(c: Color, flag: bool): int {
                let x = if (flag) { 1 } else { "no" };
                return match (c) {
                    .Red => 1,
                };
            }
            fn main(): void {
                let _ = need<int>(1);
                let _ = Pair<int> { a = 1, b = 2 };
            }
            """);

        var cErr = Assert.Single(de.Diagnostics, d => d.Code == "LYR-SEM0028");
        Assert.Single(cErr.Labels ?? []);

        var aErr = Assert.Single(de.Diagnostics, d => d.Code == "LYR-SEM0026");
        Assert.Single(aErr.Labels ?? []);

        var eErr = Assert.Single(de.Diagnostics, d => d.Code == "LYR-SEM0050");
        Assert.Equal(1, eErr.Span.Length);

        var bErr = Assert.Single(de.Diagnostics, d => d.Code == "LYR-SEM0016");
        Assert.Single(bErr.Labels ?? []);
    }

    [Fact]
    public void Exception_interface_and_duplicate_local_labels_are_emitted()
    {
        var de = Check("""
            class Boom :: [Error] {}
            interface Greeter { fn greet(x: int): string; }
            struct S :: [Greeter] {
                fn greet(x: string): int { return 0; }
            }
            fn risky(): void throws Boom { throw Boom {}; }
            fn caller(): void {
                let a = 1;
                let a = 2;
                risky();
                try risky();
            }
            fn main(): void {}
            """);

        var sem0042 = Assert.Single(de.Diagnostics, d => d.Code == "LYR-SEM0042");
        Assert.Contains(sem0042.Labels ?? [], l => l.Label == "interface method declared here");

        var sem0176 = Assert.Single(de.Diagnostics, d => d.Code == "LYR-SEM0176");
        Assert.Contains(sem0176.Labels ?? [], l => l.Label == "first bound here");

        var sem0138 = Assert.Single(de.Diagnostics, d => d.Code == "LYR-SEM0138");
        Assert.Contains(sem0138.Labels ?? [], l => l.Label == "callee throws here");

        var sem0034 = Assert.Single(de.Diagnostics, d => d.Code == "LYR-SEM0034");
        Assert.Contains(sem0034.Labels ?? [], l => l.Label.Contains("enclosing"));
    }

    [Fact]
    public void Member_lookup_and_module_member_suggestions()
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de);
        comp.AddModule(new Parser(sm, sm.AddVirtual("util.lyr", "pub fn helper(): int { return 1; }\n"), de).ParseModule(), "util");
        const string mainSrc = """
            import util;
            fn main(): void {
                let _ = util.helpr();
            }
            """;
        comp.AddModule(new Parser(sm, sm.AddVirtual("main.lyr", mainSrc), de).ParseModule());
        var binding = comp.Resolve();
        _ = Semantics.Analyze(comp, binding, de);

        var sem0012 = Assert.Single(de.Diagnostics, d => d.Code == "LYR-SEM0012");
        Assert.Equal("helpr", mainSrc[sem0012.Span.Start..sem0012.Span.End]);
        Assert.Contains(sem0012.Notes ?? [], n => n.Message.Contains("did you mean 'helper'?"));
    }
}
