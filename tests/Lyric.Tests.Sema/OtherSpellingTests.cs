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
    [InlineData("fn f(a: int) -> int { return a; }", "LYR-PAR0016", ":")]
    [InlineData("fn g(f: (int) -> int): int { return f(1); }", "LYR-PAR0011", "fn")]
    [InlineData("fn f(a: bool) { let _ = a and a; }", "LYR-PAR0016", "&&")]
    [InlineData("fn f(a: bool) { if (a or a) { } }", "LYR-PAR0016", "||")]
    [InlineData("fn f(a: bool) { if (not a) { } }", "LYR-PAR0002", "!")]
    [InlineData("struct C { pub static fn r(): int { return 1; } }\nfn f() { let _ = C::r(); }", "LYR-PAR0002", ".")]
    public void Another_languages_spelling_is_one_message_with_Lyrics(string program, string code, string written)
    {
        var error = OnlyError(program);
        Assert.Equal(code, error.Code);
        Assert.Equal(written, Written(error));
    }

    /// <summary>'!a == b' negates 'a', 'not a == b' elsewhere the comparison: the change is the
    /// reader's to make.</summary>
    [Fact]
    public void A_not_before_a_comparison_waits_for_a_reader()
    {
        var error = OnlyError("fn f(a: bool, b: bool) { let _ = not a == b; }");
        Assert.Equal(Applicability.NeedsReview, error.Notes!.Select(n => n.Fix).OfType<Replacement>().Single().Applicability);
    }

    /// <summary>The words stay names: a variable, a call, a value copied or unwrapped.</summary>
    [Theory]
    [InlineData("fn not(b: bool): bool { return !b; }\nfn f(and: bool, or: bool) { let _ = not(and) && or; }")]
    [InlineData("struct P { x: int, }\nfn f() { let not = P { x = 0 }; let b = not with { x = 1 }; let _ = b; }")]
    [InlineData("fn f(not: ?int) { let v = not!; let _ = v + not!; }")]
    [InlineData("fn and(x: bool): bool { return x; }\nfn or(x: bool): bool { return x; }\nfn f(a: bool) { and(a); let _ = or(a) && and(a); }")]
    [InlineData("fn f(and: bool, or: bool) { let _ = and && or; let _ = or || and; let _ = !and == or; }")]
    [InlineData("fn f(not: int, or: int) { let _ = not + or; let _ = or - not; }")]
    public void And_or_and_not_are_names_where_a_name_stands(string program)
    {
        var de = Check(program);
        Assert.DoesNotContain(de.Diagnostics, d => d.Severity == Severity.Error);
    }

    /// <summary>A body without braces stays one message: the 'or' behind ')' calls a function.</summary>
    [Fact]
    public void A_call_of_or_behind_a_condition_is_no_word_operator()
    {
        var error = OnlyError("fn or(x: bool) { }\nfn f(a: bool) { if (a) or(a); }");
        Assert.Equal("LYR-PAR0017", error.Code);
    }

    /// <summary>A short body of C# or Kotlin, in a method and a free function: the one message,
    /// the block offered, and nothing of the type that holds it.</summary>
    [Theory]
    [InlineData("struct V { var x: float, fn twice(): V => V { x = this.x * 2.0 }; }\nfn f() { let v = V { x = 1.0 }; let _ = v.twice(); }",
        "{ return V { x = this.x * 2.0 }; }")]
    [InlineData("fn twice(x: int): int => x * 2;\nfn f() { let _ = twice(1); }", "{ return x * 2; }")]
    [InlineData("class C { var n: int, pub mut fn bump(): void => this.n += 1; }\nfn f(c: C) { c.bump(); }", "{ this.n += 1; }")]
    [InlineData("fn g() {}\nfn f() => g();", "{ g(); }")]
    [InlineData("fn f(): int => { return 1; }", "")]
    public void A_body_behind_an_arrow_is_one_message_with_the_block(string program, string written)
    {
        var error = OnlyError(program);
        Assert.Equal("LYR-PAR0017", error.Code);
        Assert.Equal(written, error.Notes!.Select(n => n.Fix).OfType<Replacement>().Single().Text);
    }

    /// <summary>A line the parser refused names no field somebody would have to give.</summary>
    [Theory]
    [InlineData("struct V { x: int, ) ( , }\nfn f() { let _ = V { x = 1 }; }")]
    [InlineData("struct V { x: int, y int, }\nfn f() { let _ = V { x = 1 }; }")]
    [InlineData("enum E { A { x: int, y int }, }\nfn f() { let _ = E.A { x = 1 }; }")]
    public void A_field_of_a_recovery_is_never_missing(string program)
    {
        var de = Check(program);
        Assert.DoesNotContain(de.Diagnostics, d => d.Code == "LYR-SEM0106");
    }

    /// <summary>A length may name a 'const'; a 'let' is none, and a computation in the brackets is
    /// none.</summary>
    [Theory]
    [InlineData("let size = 4; let b: int[size] = [0] * size;", "LYR-SEM0244")]
    [InlineData("let n = 2; let b: int[n * 2] = [0] * 4;", "LYR-PAR0043")]
    public void A_length_that_is_none_is_one_message(string statement, string code)
    {
        var error = OnlyError("fn f() { " + statement + " }");
        Assert.Equal(code, error.Code);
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
    [InlineData("n as int8 < 3", "(n as int8)")]
    public void A_comparison_behind_a_cast_is_told_its_parentheses(string condition, string written)
    {
        var error = OnlyError("fn f(x: float32, y: float, n: int) { if (" + condition + ") { } }");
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

    /// <summary>'p.' with the name still to come — what completion asks about — has an empty name, and the
    /// search for one meant read its first letter.</summary>
    [Fact]
    public void A_member_whose_name_is_still_to_come_is_looked_up_for_no_suggestion()
    {
        var de = Check("struct P { x: int } fn f(p: P): int { return p.; }");
        Assert.Contains(de.Diagnostics, d => d.Severity == Severity.Error);
    }
}

