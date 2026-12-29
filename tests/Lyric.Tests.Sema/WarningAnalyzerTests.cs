using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;
using Xunit;

namespace Lyric.Tests.Sema;

/// <summary>
/// The warnings pass: unused locals, unused imports, unreachable statements. Everything here
/// COMPILES — the assertions are about what deserves fixing, never about validity, and every
/// positive case has the negative beside it that keeps the warning from firing at rest.
/// </summary>
public class WarningAnalyzerTests
{
    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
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

    private static void AssertWarns(DiagnosticEngine de, string code)
    {
        Assert.False(de.HasErrors, "expected a warning on a VALID program, but it has errors:\n"
            + string.Join("\n", de.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.Contains(de.Diagnostics, d => d.Code == code && d.Severity == Severity.Warning);
    }

    private static void AssertSilent(DiagnosticEngine de)
    {
        Assert.True(de.Count == 0, "expected no diagnostics at all, but got:\n"
            + string.Join("\n", de.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Theory]
    [InlineData("fn f<const M: int>(a: int[M]): void { let _ = a; }")]
    [InlineData("struct Row<const N: int> { cells: int[N] }\nfn f<const M: int>(r: Row<M>): void { let _ = r; }")]
    [InlineData("fn f<const M: int>(): void { let a: ?int[M] = null; let _ = a; }")]
    [InlineData("fn f<const M: int>(): ?int[M] { return null; }")]
    public void A_value_parameter_that_is_a_length_is_used(string source)
        => Assert.DoesNotContain(Check(source).Diagnostics, d => d.Code == "LYR-SEM0200" || d.Severity == Severity.Error);

    [Fact]
    public void A_value_parameter_beside_one_that_is_a_length_still_warns()
    {
        var de = Check("fn f<const M: int, const K: int>(a: int[M]): void { let _ = a; }");
        Assert.Contains("'K'", Assert.Single(de.Diagnostics, d => d.Code == "LYR-SEM0200").Message);
    }

    [Fact]
    public void An_import_used_only_in_a_pattern_path_is_used()
    {
        // 'Color.Red' in a match arm is a VariantPattern whose path is strings — the qualifier
        // has no node, exactly like the 'look' of 'look.Eye' (fixed for type paths in 3.3.0).
        // The fixture isolates the use: the TYPE arrives as the alias 'Hue' and the VALUE from
        // 'red()', so 'Color' is mentioned in the patterns alone. Found by M35: every
        // 'match (e.kind)' over an imported error enum warned SEM0072, which under
        // --deny-warnings breaks the build the new convention recommends.
        var sm = new SourceManager();
        var libId = sm.AddVirtual("hues.lyr", """
            pub enum Color {
                Red,
                Blue,
            }

            pub type Hue = Color;

            pub fn red(): Color {
                return Color.Red;
            }
            """);
        var mainId = sm.AddVirtual("test.lyr", """
            import hues { Color, Hue, red };

            fn pick(c: Hue): int {
                return match (c) {
                    Color.Red => 1,
                    Color.Blue => 2,
                };
            }

            fn main(): int {
                return pick(red());
            }
            """);
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de);
        comp.AddModule(new Parser(sm, libId, de).ParseModule(), "hues");
        comp.AddModule(new Parser(sm, mainId, de).ParseModule());
        Semantics.Analyze(comp, comp.Resolve(), de);

        Assert.False(de.HasErrors,
            string.Join("\n", de.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.DoesNotContain(de.Diagnostics, d => d.Code == "LYR-SEM0072");
    }

    // ─── unused locals (LYR-SEM0071) ───────────────────────────────────────

    [Fact]
    public void An_unused_let_warns()
    {
        var de = Check("fn main(): int {\n    let x = 1;\n    return 0;\n}\n");
        AssertWarns(de, "LYR-SEM0071");
        Assert.Contains(de.Diagnostics, d => d.Message.Contains("'x' is never used"));
    }

    [Fact]
    public void A_used_local_is_silent()
    {
        AssertSilent(Check("fn main(): int {\n    let x = 1;\n    return x;\n}\n"));
    }

    [Fact]
    public void An_underscore_binder_is_exempt()
    {
        AssertSilent(Check("fn f(): int { return 1; }\nfn main(): int {\n    let _ = f();\n    return 0;\n}\n"));
    }

    [Fact]
    public void A_write_is_no_read()
    {
        // Lyric 5 has that analysis: assigned and never read.
        AssertWarns(Check("fn main(): int {\n    var x = 1;\n    x = 2;\n    return 0;\n}\n"), "LYR-SEM0199");
    }

    [Fact]
    public void A_capture_counts_as_a_use()
    {
        AssertSilent(Check(
            "fn main(): int {\n    let x = 1;\n    let f = (): int => x;\n    return f();\n}\n"));
    }

    [Fact]
    public void An_unused_loop_variable_warns()
    {
        var de = Check("fn main(): int {\n    var n = 0;\n    for (i in [1, 2]) {\n        n = n + 1;\n    }\n    return n;\n}\n",
            withStdlib: true);
        AssertWarns(de, "LYR-SEM0071");
        Assert.Contains(de.Diagnostics, d => d.Message.Contains("loop variable 'i'"));
    }

    [Fact]
    public void An_unused_catch_binding_warns()
    {
        var de = Check(
            "fn risky(): int throws { return 1; }\n"
            + "fn main(): int {\n    try {\n        return risky();\n    } catch (e) {\n        return 0;\n    }\n}\n",
            withStdlib: true);
        AssertWarns(de, "LYR-SEM0071");
        Assert.Contains(de.Diagnostics, d => d.Message.Contains("catch binding 'e'"));
    }

    [Fact]
    public void A_destructuring_warns_per_name()
    {
        var de = Check("fn main(): int {\n    let (a, b) = (1, 2);\n    return a;\n}\n");
        AssertWarns(de, "LYR-SEM0071");
        Assert.Contains(de.Diagnostics, d => d.Message.Contains("'b' is never used"));
        Assert.DoesNotContain(de.Diagnostics, d => d.Message.Contains("'a' is never used"));
    }

    [Fact]
    public void A_shorthand_field_pattern_is_exempt()
    {
        // 'Rect { w, h }' binds the FIELD'S names, not ones the author chose, and the grammar
        // has no ellipsis to leave a field out — warning here would demand 'w = _' boilerplate
        // for the most idiomatic way to match a variant.
        AssertSilent(Check(
            "enum Shape {\n    Rect { w: int, h: int },\n    Empty;\n"
            + "    fn name(): string {\n        return match (this) {\n"
            + "            Rect { w, h } => \"rect\",\n            .Empty => \"empty\",\n        };\n    }\n}\n"
            + "fn main(): int {\n    let s = Shape.Empty;\n    return if (s.name() == \"empty\") 1 else 0;\n}\n",
            withStdlib: true));
    }

    [Fact]
    public void An_explicitly_renamed_field_pattern_still_warns()
    {
        var de = Check(
            "enum Shape {\n    Rect { w: int, h: int },\n    Empty;\n"
            + "    fn wide(): bool {\n        return match (this) {\n"
            + "            Rect { w = width, h = _ } => true,\n            .Empty => false,\n        };\n    }\n}\n"
            + "fn main(): int {\n    let s = Shape.Empty;\n    return if (s.wide()) 1 else 0;\n}\n",
            withStdlib: true);
        AssertWarns(de, "LYR-SEM0071");
        Assert.Contains(de.Diagnostics, d => d.Message.Contains("'width' is never used"));
    }

    [Fact]
    public void An_unused_parameter_warns()
    {
        // Lyric 5 warns; a name that starts with '_' says it is meant.
        AssertWarns(Check("fn f(unused: int): int { return 1; }\nfn main(): int { return f(2); }\n"), "LYR-SEM0198");
    }

    [Fact]
    public void A_broken_program_gets_no_warnings()
    {
        // Over a program with errors the tables are partial, and a warning computed from half a
        // table is a guess. Errors only.
        var de = Check("fn main(): int {\n    let x = 1;\n    return \"no\";\n}\n");
        Assert.True(de.HasErrors);
        Assert.DoesNotContain(de.Diagnostics, d => d.Code == "LYR-SEM0071");
    }

    // ─── unused imports (LYR-SEM0072) ──────────────────────────────────────

    [Fact]
    public void An_unused_import_warns()
    {
        var de = Check("import std.math { pi };\n\nfn main(): int {\n    return 0;\n}\n",
            withStdlib: true);
        AssertWarns(de, "LYR-SEM0072");
        Assert.Contains(de.Diagnostics, d => d.Message.Contains("import 'pi'"));
    }

    [Fact]
    public void A_used_import_is_silent()
    {
        AssertSilent(Check(
            "import std.path { stem, parent };\n\nfn main(): int {\n    return stem(parent(\"a/b.c\")).length();\n}\n",
            withStdlib: true));
    }

    [Fact]
    public void Only_the_unused_name_of_a_clause_warns()
    {
        var de = Check(
            "import std.path { stem, parent };\n\nfn main(): int {\n    return stem(\"a.b\").length();\n}\n",
            withStdlib: true);
        AssertWarns(de, "LYR-SEM0072");
        Assert.Contains(de.Diagnostics, d => d.Message.Contains("import 'parent'"));
        Assert.DoesNotContain(de.Diagnostics, d => d.Message.Contains("import 'stem'"));
    }

    [Fact]
    public void A_type_used_only_in_an_annotation_counts_as_used()
    {
        // The use stands in a type position, not in an expression: the resolver's table carries
        // it, and the analysis reads both tables for exactly this case.
        AssertSilent(Check(
            "import std.core { Exception };\n\n"
            + "fn describe(e: Exception): string {\n    return e.message();\n}\n"
            + "fn main(): int {\n    return describe(Exception { text = \"x\" }).length();\n}\n",
            withStdlib: true));
    }

    [Fact]
    public void An_alias_used_only_as_a_type_qualifier_counts_as_used()
    {
        // The qualifier of a type path has no node of its own, so neither reference table
        // carries it; the resolver records the step-through instead. Without that, this alias
        // warns while the same alias in an expression does not.
        AssertSilent(Check(
            "import std.core as base;\n\n"
            + "fn describe(e: base.Exception): string {\n    return e.message();\n}\n"
            + "fn main(): int {\n    return describe(base.Exception { text = \"x\" }).length();\n}\n",
            withStdlib: true));
    }

    [Fact]
    public void An_alias_mentioned_nowhere_still_warns()
    {
        // The negative beside the case above: marking qualifiers used must not blunt the warning.
        var de = Check("import std.path as base;\n\nfn main(): int {\n    return 0;\n}\n",
            withStdlib: true);
        AssertWarns(de, "LYR-SEM0072");
        Assert.Contains(de.Diagnostics, d => d.Message.Contains("import 'base'"));
    }

    // ─── builtin-shadowing imports (LYR-SEM0077) ───────────────────────────

    [Fact]
    public void A_bare_import_binding_a_builtin_type_name_warns()
    {
        var de = Check("import std.string;\n\nfn main(): int {\n    return 0;\n}\n",
            withStdlib: true);
        AssertWarns(de, "LYR-SEM0077");
        Assert.Contains(de.Diagnostics, d => d.Message.Contains("shadowing the builtin type"));
    }

    [Fact]
    public void A_selective_import_of_the_same_module_is_silent()
    {
        AssertSilent(Check(
            "import std.path { stem };\n\nfn main(): int {\n    return stem(\"a.b\").length();\n}\n",
            withStdlib: true));
    }

    [Fact]
    public void Using_the_shadowed_type_as_an_annotation_is_the_module_error()
    {
        // The crash this replaced: the local-annotation path produced an ErrorType WITHOUT
        // reporting, and the lowering threw on it. Now it is LYR-SEM0011 naming the trap.
        var de = Check(
            "import std.string;\n\nfn main(): int {\n    let s: string = \"x\";\n    return 0;\n}\n",
            withStdlib: true);
        Assert.True(de.HasErrors);
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0011"
            && d.Message.Contains("is a module, not a type"));
    }

    // ─── unreachable statements (LYR-SEM0073) ──────────────────────────────

    [Fact]
    public void A_statement_after_return_warns()
    {
        var de = Check("fn main(): int {\n    return 1;\n    return 2;\n}\n");
        AssertWarns(de, "LYR-SEM0073");
    }

    [Fact]
    public void The_note_points_at_the_exit()
    {
        var de = Check("fn main(): int {\n    return 1;\n    return 2;\n}\n");
        var warning = Assert.Single(de.Diagnostics, d => d.Code == "LYR-SEM0073");
        var note = Assert.Single(warning.Notes!);
        Assert.Contains("leaves the block", note.Message);
        Assert.True(note.Location.File.IsValid);
    }

    [Fact]
    public void One_report_per_block_not_one_per_statement()
    {
        var de = Check(
            "fn main(): int {\n    return 1;\n    return 2;\n    return 3;\n    return 4;\n}\n");
        Assert.Single(de.Diagnostics, d => d.Code == "LYR-SEM0073");
    }

    [Fact]
    public void A_statement_after_break_warns()
    {
        var de = Check(
            "fn main(): int {\n    while (true) {\n        break;\n        return 1;\n    }\n    return 0;\n}\n");
        AssertWarns(de, "LYR-SEM0073");
    }

    [Fact]
    public void Code_after_an_if_whose_branches_both_return_warns()
    {
        var de = Check(
            "fn main(): int {\n    if (true) {\n        return 1;\n    } else {\n        return 2;\n    }\n    return 3;\n}\n");
        AssertWarns(de, "LYR-SEM0073");
    }

    [Fact]
    public void An_if_without_else_is_silent_afterwards()
    {
        AssertSilent(Check(
            "fn main(): int {\n    if (true) {\n        return 1;\n    }\n    return 0;\n}\n"));
    }

    [Fact]
    public void A_lambda_body_is_walked_too()
    {
        var de = Check(
            "fn main(): int {\n    let f = (): int => {\n        return 1;\n        return 2;\n    };\n    return f();\n}\n");
        AssertWarns(de, "LYR-SEM0073");
    }

    // ─── duplicate modules (LYR-RES0007) ───────────────────────────────────

    [Fact]
    public void Two_files_claiming_one_module_name_is_an_error_with_a_note()
    {
        var sm = new SourceManager();
        var first = sm.AddVirtual("a.lyr", "module dup;\n\npub fn one(): int { return 1; }\n");
        var second = sm.AddVirtual("b.lyr", "module dup;\n\npub fn two(): int { return 2; }\n");
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de);

        comp.AddModule(new Parser(sm, first, de).ParseModule());
        comp.AddModule(new Parser(sm, second, de).ParseModule());

        var error = Assert.Single(de.Diagnostics, d => d.Code == "LYR-RES0007");
        Assert.Equal(Severity.Error, error.Severity);
        Assert.Equal(second, error.Span.File);

        var note = Assert.Single(error.Notes!);
        Assert.Equal(first, note.Location.File);
    }

    [Fact]
    public void Duplicate_discard_parameters_do_not_crash()
    {
        var de = Check("""
            fn take(f: fn(int, int) -> int): int { return f(1, 2); }
            fn pair(_: int, _: int): int { return 42; }
            fn main(): int { return take((_, _) => 1) + pair(1, 2); }
            """);
        Assert.False(de.HasErrors, string.Join("\n", de.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Huge_inline_array_parameter_size_does_not_overflow_to_negative()
    {
        var de = Check("""
            struct Huge { data: int64[500000000] }
            fn sink(h: Huge): int { return 0; }
            """);
        Assert.False(de.HasErrors, string.Join("\n", de.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.DoesNotContain(de.Diagnostics, d => d.Message.Contains("-"));
    }

    [Fact]
    public void Comptime_for_field_access_suppresses_false_unused_warnings()
    {
        var de = Check("""
            import std.meta { fields };
            struct Box { x: int, y: int }
            fn sum(b: Box): int {
                var total = 0;
                comptime for (f in fields<Box>()) {
                    total += b.[f];
                }
                return total;
            }
            """, withStdlib: true);
        Assert.False(de.HasErrors, string.Join("\n", de.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.DoesNotContain(de.Diagnostics, d => d.Code == "LYR-SEM0071");
    }

    [Fact]
    public void Grouped_import_reports_per_leaf_unused_and_safe_subtree_fixes()
    {
        const string source = """
            import std { io { println, eprintln }, math { abs, sqrt } };

            fn main(): void {
                println("ok");
            }
            """;
        var de = Check(source, withStdlib: true);
        var unused = de.Diagnostics.Where(d => d.Code == "LYR-SEM0072").ToList();
        Assert.Equal(3, unused.Count);
        Assert.Contains(unused, d => d.Message.Contains("import 'eprintln'"));
        Assert.Contains(unused, d => d.Message.Contains("import 'abs'"));
        Assert.Contains(unused, d => d.Message.Contains("import 'sqrt'"));
        Assert.DoesNotContain(unused, d => d.Message.Contains("import 'println'"));

        var fixes = unused.SelectMany(d => d.Notes ?? []).Select(n => n.Fix).Where(f => f is not null)
            .Select(f => f!.Value).DistinctBy(f => (f.Span.Start, f.Span.End, f.Text)).ToList();
        var applied = SourceEdits.Apply(source, fixes);
        Assert.Contains("import std { io { println } };", applied);
        Assert.DoesNotContain("math", applied);
    }

    [Fact]
    public void Grouped_import_with_self_leaf_tracks_usage()
    {
        var deUnused = Check("import std { io { self as ioMod, println } };\n\nfn main(): void {\n    println(\"hi\");\n}\n",
            withStdlib: true);
        var warn = Assert.Single(deUnused.Diagnostics, d => d.Code == "LYR-SEM0072");
        Assert.Contains("import 'ioMod'", warn.Message);

        var deUsed = Check("import std { io { self as ioMod, println } };\n\nfn main(): void {\n    ioMod.eprintln(\"x\");\n    println(\"hi\");\n}\n",
            withStdlib: true);
        Assert.DoesNotContain(deUsed.Diagnostics, d => d.Code == "LYR-SEM0072");
    }
}
