using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;
using Xunit;

namespace Lyric.Tests.Sema;

/// <summary>
/// Where the compiler knows what was meant, the message names it: the import, the spelling, the
/// function of the same words.
/// </summary>
public class NamedMeaningTests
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
        Assert.Equal(".iter().toArray()", Written(error));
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
    [InlineData("import std.time { Duration };\nfn f() { let _ = Duration.ofMicroseconds(1); }", "ofMicros")]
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

    [Fact]
    public void A_misspelled_name_before_an_equals_sign_is_one_message()
    {
        var error = OnlyError("fn say(s: string, line: int = 0) { }\nfn f() { say(\"y\", lin = 3); }");
        Assert.Equal("LYR-SEM0119", error.Code);
        Assert.Contains("has no parameter 'lin'", error.Message);
        Assert.Contains("'name: …'", error.Message);
    }

    [Theory]
    [InlineData("1 => { let w = 2; E.M { x = w } }")]
    [InlineData("1 => { E.M { x = 1 } }")]
    public void A_variant_of_one_field_in_a_blocks_last_place_is_one_message(string arm)
    {
        var error = OnlyError("enum E { M { x: int }, N }\nfn g(k: int): E { return match (k) { " + arm + ", _ => E.N, }; }");
        Assert.Equal("LYR-SEM0031", error.Code);
        Assert.StartsWith("(E.M {", Written(error));
    }
}
