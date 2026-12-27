using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;
using Xunit;

namespace Lyric.Tests.Sema;

/// <summary>
/// What another language writes, or a near miss of Lyric's own spelling: one message at the place,
/// which says how it is written, and nothing that follows from it.
/// </summary>
public class OtherSpellingTests
{
    private static DiagnosticEngine Check(string source)
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de) { ModuleLoader = Library.Loader(sm, de) };
        var id = sm.AddVirtual("test.lyr", source);
        comp.AddModule(new Parser(sm, id, de).ParseModule());
        var binding = comp.Resolve();
        Semantics.Analyze(comp, binding, de);
        return de;
    }

    /// <summary>The one error of a program, with everything that would follow from it held back.</summary>
    private static Diagnostic OnlyError(string source)
    {
        var de = Check(source);
        return Assert.Single(de.Diagnostics, d => d.Severity == Severity.Error);
    }

    private static string? Written(Diagnostic diagnostic) =>
        diagnostic.Notes?.Select(n => n.Fix?.Text).FirstOrDefault(t => t is not null);

    private const string Errors = """
        class EA :: [Error] { pub fn message(): string { return "a"; } }
        class EB :: [Error] { pub fn message(): string { return "b"; } }

        """;

    [Theory]
    [InlineData("fn f(n: int): int throws EA | EB { if (n == 0) { throw EA {}; } return n; }")]
    [InlineData("fn f() { try { throw EA {}; } catch (e: EA | EB) { } }")]
    public void Types_joined_by_a_bar_are_told_to_be_a_list(string program)
    {
        var error = OnlyError(Errors + program);
        Assert.Equal("LYR-PAR0049", error.Code);
        Assert.Contains("[EA, EB]", error.Message);
    }

    [Theory]
    [InlineData("let size = 4; let b: int[size] = [0] * size;")]
    [InlineData("let n = 2; let b: int[n * 2] = [0] * 4;")]
    public void A_name_as_an_array_length_is_one_message(string statement)
    {
        var error = OnlyError("fn f() { " + statement + " }");
        Assert.Equal("LYR-PAR0043", error.Code);
    }

    [Theory]
    [InlineData("[uint8; 47]", "uint8[47]")]
    [InlineData("[?int; 3]", "(?int)[3]")]
    [InlineData("[[uint8; 2]; 3]", null)]
    public void An_array_written_with_a_semicolon_is_told_its_type(string type, string? written)
    {
        var de = Check("struct Box { pub var a: " + type + ", }");
        var errors = de.Diagnostics.Where(d => d.Severity == Severity.Error).ToList();
        Assert.All(errors, e => Assert.Equal("LYR-PAR0011", e.Code));
        if (written is null) return;
        Assert.Equal(written, Written(Assert.Single(errors)));
    }

    [Theory]
    [InlineData("x as float < 0.01 && x > 0.5", "(x as float)")]
    [InlineData("x as float < y", "(x as float)")]
    [InlineData("n as Meter < 3", "(n as Meter)")]
    public void A_comparison_behind_a_cast_is_told_its_parentheses(string condition, string written)
    {
        var error = OnlyError("fn f(x: float32, y: float, n: int) { if (" + condition + ") { } }\n"
                              + "opaque type Meter = int;");
        Assert.Equal("LYR-PAR0011", error.Code);
        Assert.Equal(written, Written(error));
    }

    [Fact]
    public void A_cast_to_a_generic_type_keeps_its_arguments()
    {
        var de = Check("struct Cell<T> { var v: T }\nfn f(c: Cell<int>) { let _ = c as Cell<int>; }");
        Assert.DoesNotContain(de.Diagnostics, d => d.Code == "LYR-PAR0011");
    }

    [Theory]
    [InlineData("try! { g(); g(); }")]
    [InlineData("try? { g(); }")]
    [InlineData("let a = try! { g(); };")]
    public void A_block_behind_try_is_one_message(string statement)
    {
        var error = OnlyError(Errors + "fn g() throws EA { throw EA {}; }\nfn f() { " + statement + " }");
        Assert.Equal("LYR-PAR0002", error.Code);
        Assert.Contains("before each call", error.Message);
    }

    private const string Variant = "enum E { M { x: int, y: int }, N }\n";

    [Theory]
    [InlineData("1 => { let w = 2; E.M { x = w, y = 1 } }")]
    [InlineData("1 => { E.M { x = 1, y = 2 } }")]
    public void A_variant_with_fields_in_a_blocks_last_place_is_told_its_parentheses(string arm)
    {
        var error = OnlyError(Variant + "fn g(k: int): E { return match (k) { " + arm + ", _ => E.N, }; }");
        Assert.Equal("LYR-PAR0055", error.Code);
        Assert.StartsWith("(E.M {", Written(error));
    }

    [Fact]
    public void A_members_trailing_block_stays_one()
    {
        var de = Check("""
            class Box { pub var total: int = 0
                pub fn run(block: fn(int) -> void) { block(1); }
            }
            fn f(b: Box) { b.run { b.total = it; }; b.run { total, _ => b.total = total; }; }
            """);
        Assert.DoesNotContain(de.Diagnostics, d => d.Code == "LYR-PAR0055");
    }

    [Theory]
    [InlineData("@Foreign(\"lyrrt\") extern fn lyr_count(): int;")]
    [InlineData("extern fn lyr_count(): int;")]
    public void An_extern_function_without_an_abi_is_told_to_name_it(string declaration)
    {
        var error = OnlyError(declaration + "\nfn main(): void { }");
        Assert.Equal("LYR-PAR0025", error.Code);
        Assert.Contains("extern \"C\" fn", error.Message);
    }

    [Theory]
    [InlineData("f\"import m \\{ {a} \\};\"", "{{")]
    [InlineData("\"a \\{ b\"", "{")]
    public void A_brace_behind_a_backslash_is_told_how_a_brace_is_written(string literal, string written)
    {
        var de = Check("fn f(a: int) { let _ = " + literal + "; }");
        var first = de.Diagnostics.First(d => d.Code == "LYR-LEX0007");
        Assert.Equal(written, Written(first));
    }

    // ─── what a finding names beside the refusal ────────────────────────────

    [Fact]
    public void A_function_of_std_core_that_is_not_bound_is_told_its_import()
    {
        var error = OnlyError("class Tile { pub var n: int = 0 }\nfn f() { let _ = arrayOf(3, (i) => Tile { n = i }); }");
        Assert.Equal("LYR-SEM0002", error.Code);
        Assert.Contains("import std.core { arrayOf };", Written(error));
    }

    [Fact]
    public void Repeating_an_object_names_where_arrayOf_is()
    {
        var error = OnlyError("class Tile { pub var n: int = 0 }\nfn f() { let _ = [Tile { n = 0 }] * 3; }");
        Assert.Equal("LYR-SEM0136", error.Code);
        Assert.Contains("import std.core { arrayOf };", Written(error));
    }

    [Theory]
    [InlineData("say(\"x\", line = line);")]
    [InlineData("say(\"x\", line = 3);")]
    public void An_argument_that_assigns_to_no_variable_is_a_named_one(string call)
    {
        var error = OnlyError("fn say(s: string, line: int = 0) { }\nfn f(line: int) { " + call + " }");
        Assert.Equal("LYR-SEM0119", error.Code);
        Assert.Equal("line: ", Written(error));
    }

    [Fact]
    public void An_argument_that_assigns_to_a_variable_stays_one()
    {
        var de = Check("fn take(n: int) { }\nfn f() { var n = 0; take(n = 3); let _ = n; }");
        Assert.DoesNotContain(de.Diagnostics, d => d.Code == "LYR-SEM0119");
    }

    [Fact]
    public void A_value_with_Debug_in_a_hole_is_told_its_form()
    {
        var error = OnlyError("enum K :: Equatable & Debug { A, B }\nfn f(k: K) { let _ = f\"{k}\"; }");
        Assert.Equal("LYR-SEM0006", error.Code);
        Assert.Equal(":?", Written(error));
    }

    [Fact]
    public void A_difference_where_an_order_belongs_is_told_totalCompare()
    {
        var error = OnlyError("fn f() { let _ = [3, 1, 2].iter().sortedBy((a: int, b: int) => b - a); }");
        Assert.Equal("LYR-SEM0001", error.Code);
        Assert.Equal("b.totalCompare(a)", Written(error));
    }

    [Fact]
    public void A_view_joined_to_an_array_is_told_its_copy()
    {
        var error = OnlyError("fn f(b: uint8[]) { let _ = b + b[0..1]; }");
        Assert.Equal("LYR-SEM0003", error.Code);
        Assert.Equal(".toArray()", Written(error));
    }

    [Fact]
    public void Comparing_two_objects_of_a_class_names_Identity()
    {
        var error = OnlyError("class Part { pub var n: int = 0 }\nfn f(a: Part, b: Part) { let _ = a == b; }");
        Assert.Contains(error.Notes ?? [], n => n.Message.Contains("Identity"));
    }

    [Theory]
    [InlineData("import std.io { println };", "std.io")]
    public void A_method_that_hides_an_import_says_so(string import, string module)
    {
        var error = OnlyError(import + "\nclass Log { pub fn println(n: int) { println(f\"{n}\"); } }");
        Assert.Equal("LYR-SEM0055", error.Code);
        Assert.Contains($"imported from '{module}'", error.Message);
    }

    [Theory]
    [InlineData("import std.fs;\nfn f() throws { fs.removeDirAll(\"x\"); }", "removeAll")]
    [InlineData("import std.time { Duration };\nfn f() { let _ = Duration.ofSeconds(1); }", "ofSecs")]
    public void A_name_of_the_same_words_is_suggested(string program, string meant)
    {
        var error = OnlyError(program);
        Assert.Contains(error.Notes ?? [], n => n.Message == $"did you mean '{meant}'?");
    }

    [Fact]
    public void A_short_name_of_another_first_letter_is_no_typo()
    {
        var de = Check("import std.math { nan };");
        Assert.DoesNotContain(de.Diagnostics, d => (d.Notes ?? []).Any(n => n.Message.Contains("'tan'")));
    }

    [Fact]
    public void A_lambda_for_an_unknown_function_is_not_asked_for_types()
    {
        var error = OnlyError("fn f() { let _ = nowhere(3, (i) => i * 2); }");
        Assert.Equal("LYR-SEM0002", error.Code);
    }
}
