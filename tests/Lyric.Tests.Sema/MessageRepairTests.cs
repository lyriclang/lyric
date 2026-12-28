using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;
using Xunit;

namespace Lyric.Tests.Sema;

/// <summary>What a finding says and offers where the obvious reading was wrong.</summary>
public class MessageRepairTests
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

    private static IEnumerable<Diagnostic> Errors(DiagnosticEngine de) =>
        de.Diagnostics.Where(d => d.Severity == Severity.Error);

    private static DiagnosticNote Fix(DiagnosticEngine de, string code) =>
        Assert.Single(Assert.Single(de.Diagnostics, d => d.Code == code).Notes!, n => n.Fix is not null);

    // ─── an unused binding of 'if let' ──────────────────────────────────────

    private const string Finds = "fn find(): ?int { return null; }\n";

    [Theory]
    [InlineData("if (let v = find()) { }", "find() != null")]
    [InlineData("while (let v = find()) { break; }", "find() != null")]
    [InlineData("let a: ?int = null;\n    if (let v = a ?? find()) { }", "(a ?? find()) != null")]
    public void An_unused_if_let_over_an_optional_is_told_to_compare_with_null(string statement, string condition)
    {
        // '_' would match 'null' too: the block would run where it did not.
        var de = Check(Finds + "fn f() {\n    " + statement + "\n}\n");
        var note = Fix(de, "LYR-SEM0071");
        Assert.Equal(condition, note.Fix!.Value.Text);
        Assert.Contains("!= null", note.Message);
    }

    [Fact]
    public void An_unused_let_else_is_still_told_to_write_an_underscore()
    {
        var de = Check(Finds + "fn f() {\n    let v = find() else { return; };\n}\n");
        Assert.Equal("_", Fix(de, "LYR-SEM0071").Fix!.Value.Text);
    }

    // ─── a match arm that throws ────────────────────────────────────────────

    private const string Shapes = """
        class Bad :: [Error] { fn message(): string { return "b"; } }
        enum Value { Number(int), Other }

        """;

    [Theory]
    [InlineData("_ => throw Bad {},")]
    [InlineData("_ => panic(\"no\"),")]
    public void An_arm_that_throws_without_braces_ends_its_path(string arm)
    {
        var de = Check(Shapes + "fn f(v: Value): int throws Bad { match (v) { .Number(n) => { return n; } " + arm + " } }");
        Assert.Empty(Errors(de));
    }

    [Fact]
    public void An_arm_that_gives_a_value_is_still_a_path_without_a_return()
    {
        var de = Check(Shapes + "fn f(v: Value): int { match (v) { .Number(n) => { return n; } _ => 1, } }");
        Assert.Contains(Errors(de), d => d.Code == "LYR-SEM0017");
    }

    // ─── a conformance a bounded block cannot give every instance ───────────

    [Theory]
    [InlineData("")]
    [InlineData("extend<T :: [Default]> Cell<T> :: [Default] { static fn default(): Cell<T> { return Cell<T> { }; } }")]
    public void A_listed_interface_that_needs_a_bounded_block_is_told_the_missing_bound(string block)
    {
        var de = Check("interface Part :: [Default] { static fn make(): Self { return Self.default(); } }\n"
                       + "struct Cell<T> :: [Part] { var value: int32 = 0 }\n" + block);
        var error = Assert.Single(Errors(de));
        Assert.Equal("LYR-SEM0042", error.Code);
        Assert.Contains("'T :: [Default]'", error.Message);
        Assert.DoesNotContain("returns 'Cell<T>', expected", error.Message);
        var fix = Assert.Single(error.Notes!, n => n.Fix is not null).Fix!.Value;
        Assert.Equal(" :: [Default]", fix.Text);
    }

    [Fact]
    public void The_bound_written_on_the_type_is_enough()
    {
        var de = Check("interface Part :: [Default] { static fn make(): Self { return Self.default(); } }\n"
                       + "struct Cell<T :: [Default]> :: [Part] { var value: int32 = 0 }\n");
        Assert.Empty(Errors(de));
    }

    // ─── 'Debug' listed in an 'extend' block ─────────────────────────────────

    [Theory]
    [InlineData("extend E :: [Debug] { }")]
    [InlineData("extend E :: Equatable & Debug { }")]
    public void An_extend_block_listing_Debug_is_told_where_it_is_derived(string block)
    {
        var de = Check("enum E { A, B }\n" + block);
        var error = Assert.Single(Errors(de), d => d.Code == "LYR-SEM0020");
        Assert.Contains(error.Notes!, n => n.Message.Contains("leave 'Debug' out of this list"));
    }

    [Fact]
    public void A_type_has_Debug_without_listing_it()
    {
        var de = Check("enum E { A, B }\nextend E :: Equatable { }\nfn f() { let _ = E.A.debug(); }");
        Assert.Empty(Errors(de));
    }

    // ─── comptime over a type parameter ─────────────────────────────────────

    private const string Keys = """
        interface Key { static fn key(): int { return 7; } }
        struct A :: [Key] { var value: int = 0 }
        fn keyOf<T :: [Key]>(): int { return T.key(); }

        """;

    [Theory]
    [InlineData("fn fast<T :: [Key]>(): int { return comptime T.key(); }")]
    [InlineData("fn fast<T :: [Key]>(): int { return comptime keyOf<T>(); }")]
    [InlineData("fn fast<T :: [Key]>(): int { return comptime (T.key() + 1); }")]
    [InlineData("interface Twice :: [Key] { static fn twice(): int { return comptime Self.key() * 2; } }")]
    public void Comptime_over_a_type_parameter_is_refused_by_the_checker(string declaration)
    {
        var de = Check(Keys + declaration);
        var error = Assert.Single(Errors(de));
        Assert.Equal("LYR-SEM0100", error.Code);
        Assert.Contains("per instance", error.Message);
    }

    [Fact]
    public void Comptime_over_a_named_type_is_a_site()
    {
        var de = Check(Keys + "fn main() { let _ = comptime A.key(); }");
        Assert.Empty(Errors(de));
    }

    // ─── a name the naming lint offers ──────────────────────────────────────

    [Fact]
    public void The_offered_name_is_never_a_keyword()
    {
        var de = Check("fn main() { var as_ = 3; as_ += 1; }");
        var lint = Assert.Single(de.Diagnostics, d => d.Code == "LYR-SEM0215");
        Assert.True((lint.Notes?.Count ?? 0) == 0, "a keyword was offered");
    }

    [Fact]
    public void An_allowed_name_is_still_offered()
    {
        var de = Check("fn main() { var my_count = 3; my_count += 1; }");
        var lint = Assert.Single(de.Diagnostics, d => d.Code == "LYR-SEM0215");
        Assert.Contains("'myCount'", Assert.Single(lint.Notes!).Message);
    }
}
