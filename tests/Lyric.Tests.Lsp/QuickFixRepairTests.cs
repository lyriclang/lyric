using System.Text.Json;
using Lyric.Lsp.Analysis;

namespace Lyric.Tests.Lsp;

/// <summary>
/// The repairs the compiler names in words and now writes as edits: each is applied to the program it
/// is offered for and the result checked again — the finding is gone and no code appears that was not
/// there before — and each has its nearest case where nothing is offered.
/// </summary>
public sealed partial class CodeActionTests
{
    private static string[] CodesOf(JsonElement diagnostics) =>
        [.. diagnostics.EnumerateArray().Select(d => d.GetProperty("code").GetString()!)];

    private static string TitleOf(JsonElement action) => action.GetProperty("title").GetString()!;

    private static bool IsFor(JsonElement action, string code) =>
        action.TryGetProperty("diagnostics", out var shown)
        && shown.EnumerateArray().Any(d => d.GetProperty("code").GetString() == code);

    /// <summary>Applies the one action for <paramref name="code"/> whose title <paramref name="wanted"/>
    /// accepts, and checks the result: <paramref name="code"/> is gone from it and nothing is in it that
    /// the program did not have already.</summary>
    private static async Task<(string After, JsonElement Action)> Repaired(
        string program, string code, Func<string, bool> wanted,
        [System.Runtime.CompilerServices.CallerMemberName] string name = "")
    {
        var (before, actions) = await ActionsFor(program, name: name);
        Assert.Contains(code, CodesOf(before));
        var action = Assert.Single(actions, a => IsFor(a, code) && wanted(TitleOf(a)));
        var after = ApplyEdits(program, action);
        var (checkedAgain, _) = await ActionsFor(after, name: name + "after");
        var codes = CodesOf(checkedAgain);
        Assert.DoesNotContain(code, codes);
        Assert.Empty(codes.Except(CodesOf(before)));
        return (after, action);
    }

    private static async Task NotOffered(string program, string code, Func<string, bool> wanted,
        [System.Runtime.CompilerServices.CallerMemberName] string name = "")
    {
        var (before, actions) = await ActionsFor(program, name: name);
        Assert.Contains(code, CodesOf(before));
        Assert.DoesNotContain(actions, a => IsFor(a, code) && wanted(TitleOf(a)));
    }

    // ---- assignment to what may not be written (LYR-SEM0019)

    [Fact]
    public async Task A_let_that_is_assigned_is_offered_as_a_var_that_needs_a_reader()
    {
        var (after, action) = await Repaired("fn main(): void { let n = 1; n = 2; let _ = n; }\n", "LYR-SEM0019",
            t => t == "declare 'n' with 'var'");
        Assert.Equal("fn main(): void { var n = 1; n = 2; let _ = n; }\n", after);
        Assert.False(action.GetProperty("isPreferred").GetBoolean());
    }

    [Fact]
    public async Task A_parameter_that_is_assigned_has_no_var_to_offer()
    {
        await NotOffered("fn f(n: int): void { n = 2; }\nfn main(): void { f(1); }\n", "LYR-SEM0019", t => t.StartsWith("declare", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_field_that_is_not_var_is_offered_one_when_its_root_may_be_written()
    {
        var (after, _) = await Repaired(
            "struct C { r: int, }\nfn main(): void { var c = C { r = 1 }; c.r = 2; let _ = c; }\n", "LYR-SEM0019",
            t => t == "declare field 'r' with 'var'");
        Assert.StartsWith("struct C { var r: int, }", after);
    }

    [Fact]
    public async Task A_field_is_not_offered_a_var_where_the_root_may_not_be_written_either()
    {
        await NotOffered("struct C { r: int, }\nfn main(): void { let c = C { r = 1 }; c.r = 2; let _ = c; }\n", "LYR-SEM0019",
            t => t.StartsWith("declare field", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_method_that_writes_this_is_offered_mut()
    {
        var (after, _) = await Repaired("struct C { var r: int, fn bump(): void { this.r += 1; } }\n", "LYR-SEM0019",
            t => t == "declare 'bump' with 'mut fn'");
        Assert.Contains("mut fn bump(): void", after);
    }

    [Fact]
    public async Task A_method_an_interface_fixes_is_not_offered_mut()
    {
        await NotOffered(
            "interface Bump { fn bump(): void; }\nstruct C :: Bump { var r: int, fn bump(): void { this.r += 1; } }\n", "LYR-SEM0019",
            t => t.Contains("'mut fn'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_free_function_that_writes_a_parameter_field_is_not_offered_mut()
    {
        await NotOffered("struct C { var r: int, }\nfn bump(c: C): void { c.r = 1; }\nfn main(): void { bump(C { r = 0 }); }\n",
            "LYR-SEM0019", t => t.Contains("'mut fn'", StringComparison.Ordinal));
    }

    // ---- unused names (LYR-SEM0071, LYR-SEM0198)

    [Fact]
    public async Task An_unused_local_is_offered_the_name_that_silences_the_lint()
    {
        var (after, action) = await Repaired("fn main(): void { let spare = 1; }\n", "LYR-SEM0071",
            t => t == "name it '_' when the value is deliberately unused");
        Assert.Equal("fn main(): void { let _ = 1; }\n", after);
        Assert.False(action.GetProperty("isPreferred").GetBoolean());
    }

    [Fact]
    public async Task An_unused_loop_variable_is_offered_the_name_too()
    {
        var (after, _) = await Repaired("fn main(): void { for (i in [1, 2]) { } }\n", "LYR-SEM0071",
            t => t.StartsWith("name it '_'", StringComparison.Ordinal));
        Assert.Equal("fn main(): void { for (_ in [1, 2]) { } }\n", after);
    }

    [Fact]
    public async Task A_local_that_is_used_has_no_finding_and_no_fix()
    {
        var (before, actions) = await ActionsFor("fn main(): int { let n = 1; return n; }\n");
        Assert.DoesNotContain("LYR-SEM0071", CodesOf(before));
        Assert.DoesNotContain(actions, a => TitleOf(a).StartsWith("name it", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_unused_parameter_is_offered_the_underscore_prefix()
    {
        var (after, _) = await Repaired("fn f(spare: int): void { }\nfn main(): void { f(1); }\n", "LYR-SEM0198",
            t => t == "name it '_spare' when it is deliberately unused");
        Assert.StartsWith("fn f(_spare: int)", after);
    }

    [Fact]
    public async Task A_parameter_of_a_method_an_interface_fixes_has_no_finding_and_no_fix()
    {
        var (before, actions) = await ActionsFor(
            "interface Run { fn run(spare: int): void; }\nstruct C :: Run { fn run(spare: int): void { } }\nfn main(): void { }\n");
        Assert.DoesNotContain("LYR-SEM0198", CodesOf(before));
        Assert.DoesNotContain(actions, a => TitleOf(a).StartsWith("name it", StringComparison.Ordinal));
    }

    // ---- an unmarked call that throws (LYR-SEM0138)

    [Fact]
    public async Task An_unmarked_call_is_offered_try_where_the_function_throws_what_the_call_throws()
    {
        var (after, action) = await Repaired("import std.fs;\npub fn f(): string throws { return fs.readText(\"a\"); }\nfn main(): void { }\n",
            "LYR-SEM0138", t => t == "mark the call 'try'");
        Assert.Contains("return try fs.readText(\"a\");", after);
        Assert.False(action.GetProperty("isPreferred").GetBoolean());
    }

    [Fact]
    public async Task An_unmarked_call_is_offered_try_question_where_it_is_the_whole_expression()
    {
        var (after, _) = await Repaired("import std.fs;\nfn main(): void { let _ = fs.readText(\"a\"); }\n",
            "LYR-SEM0138", t => t == "mark the call 'try?': an error gives null");
        Assert.Contains("let _ = try? fs.readText(\"a\");", after);
    }

    [Fact]
    public async Task Try_is_not_offered_where_the_function_cannot_throw_what_the_call_throws()
    {
        await NotOffered("import std.fs;\nfn main(): void { let _ = fs.readText(\"a\"); }\n", "LYR-SEM0138", t => t == "mark the call 'try'");
    }

    [Fact]
    public async Task Try_question_is_not_offered_where_the_call_is_part_of_a_longer_expression()
    {
        await NotOffered("import std.fs;\nfn main(): void { let _ = fs.readText(\"a\").length(); }\n", "LYR-SEM0138",
            t => t.StartsWith("mark the call 'try?'", StringComparison.Ordinal));
    }

    // ---- an initializer that leaves a field out (LYR-SEM0106)

    [Fact]
    public async Task A_missing_field_is_written_with_a_placeholder()
    {
        var (after, action) = await Repaired("struct C { r: int, s: int, }\nfn main(): void { let _ = C { r = 1 }; }\n", "LYR-SEM0106",
            t => t == "write the omitted field with a placeholder value");
        Assert.Contains("C { r = 1, s = panic(\"not written yet\") }", after);
        Assert.False(action.GetProperty("isPreferred").GetBoolean());
    }

    [Fact]
    public async Task Several_missing_fields_are_written_in_the_order_they_are_declared()
    {
        var (after, _) = await Repaired("struct C { r: int, s: int, t: int, }\nfn main(): void { let _ = C { s = 1 }; }\n", "LYR-SEM0106",
            t => t == "write the omitted fields with a placeholder value");
        Assert.Contains("C { s = 1, r = panic(\"not written yet\"), t = panic(\"not written yet\") }", after);
    }

    [Fact]
    public async Task An_empty_initializer_is_filled_inside_its_braces()
    {
        var (after, _) = await Repaired("struct C { r: int, }\nfn main(): void { let _ = C { }; }\n", "LYR-SEM0106",
            t => t.StartsWith("write the omitted field", StringComparison.Ordinal));
        Assert.Contains("C { r = panic(\"not written yet\") }", after);
    }

    [Fact]
    public async Task A_field_with_a_default_is_not_written()
    {
        var (before, actions) = await ActionsFor("struct C { r: int, s: int = 3, }\nfn main(): void { let _ = C { r = 1 }; }\n");
        Assert.DoesNotContain("LYR-SEM0106", CodesOf(before));
        Assert.DoesNotContain(actions, a => TitleOf(a).StartsWith("write the omitted", StringComparison.Ordinal));
    }

    // ---- comments in the text a separator is looked for in

    [Fact]
    public async Task A_comma_in_a_trailing_comment_is_not_the_separator_of_the_last_field()
    {
        const string program = "interface Show { fn show(): string; }\nstruct C :: Show {\n    r: int // a comment, with; punctuation\n}\nfn main(): void { }\n";
        var (_, actions) = await ActionsFor(program, only: ["quickfix"]);
        var implement = Assert.Single(actions, a => TitleOf(a) == "Implement missing method");
        var edited = ApplyEdits(program, implement);
        Assert.Contains("r: int, // a comment, with; punctuation", edited);
        var (after, _) = await ActionsFor(edited, name: nameof(A_comma_in_a_trailing_comment_is_not_the_separator_of_the_last_field) + "after");
        Assert.DoesNotContain("LYR-SEM0020", CodesOf(after));
        Assert.DoesNotContain(CodesOf(after), c => c.StartsWith("LYR-PAR", StringComparison.Ordinal));
    }

    // ---- the stubs of "implement missing methods"

    [Fact]
    public async Task A_stub_is_the_interfaces_own_signature_with_the_conformances_type_arguments()
    {
        const string program =
            "interface Mapper<A, B> {\n    fn map(f: fn(A) -> B, items: A[]): B[];\n    fn label<T :: Show & Eq>(v: T): string throws [ParseError, Error];\n}\n" +
            "struct M :: Mapper<int, string> { n: int, }\nfn main(): void { }\n";
        var (before, actions) = await ActionsFor(program, only: ["quickfix"]);
        Assert.Contains("LYR-SEM0020", CodesOf(before));
        var implement = Assert.Single(actions, a => TitleOf(a) == "Implement missing methods");
        var edited = ApplyEdits(program, implement);
        Assert.Contains("fn map(f: fn(int) -> string, items: int[]): string[] { panic(\"not written yet\"); }", edited);
        Assert.Contains("fn label<T :: Show & Eq>(v: T): string throws [ParseError, Error] { panic(\"not written yet\"); }", edited);
    }

    [Fact]
    public async Task A_method_of_the_same_name_and_another_arity_does_not_stand_for_the_required_one()
    {
        const string program =
            "interface Put { fn put(a: int): void; }\n" +
            "struct P :: Put { n: int, fn put(a: int, b: int): void { } }\nfn main(): void { }\n";
        var (before, actions) = await ActionsFor(program, only: ["quickfix"]);
        Assert.Contains("LYR-SEM0042", CodesOf(before));
        var implement = Assert.Single(actions, a => TitleOf(a) == "Implement missing method");
        var edited = ApplyEdits(program, implement);
        Assert.Contains("fn put(a: int): void { panic(\"not written yet\"); }", edited);
        Assert.Contains("fn put(a: int, b: int): void { }", edited);
        var (after, _) = await ActionsFor(edited, name: nameof(A_method_of_the_same_name_and_another_arity_does_not_stand_for_the_required_one) + "after");
        Assert.DoesNotContain("LYR-SEM0042", CodesOf(after));
        Assert.DoesNotContain("LYR-SEM0020", CodesOf(after));
    }

    [Fact]
    public async Task A_method_of_the_same_name_and_arity_is_left_to_the_signature_finding()
    {
        var (before, actions) = await ActionsFor(
            "interface Put { fn put(a: int): void; }\nstruct P :: Put { n: int, fn put(a: string): void { } }\nfn main(): void { }\n", only: ["quickfix"]);
        Assert.Contains("LYR-SEM0042", CodesOf(before));
        Assert.DoesNotContain(actions, a => TitleOf(a).StartsWith("Implement missing", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_stub_that_names_the_implementing_type_through_self_checks()
    {
        const string program = "interface Twice { fn twice(other: Self): Self; }\nstruct P :: Twice { n: int, }\nfn main(): void { }\n";
        var (_, actions) = await ActionsFor(program, only: ["quickfix"]);
        var implement = Assert.Single(actions, a => TitleOf(a) == "Implement missing method");
        var edited = ApplyEdits(program, implement);
        var (after, _) = await ActionsFor(edited, name: nameof(A_stub_that_names_the_implementing_type_through_self_checks) + "after");
        Assert.Empty(CodesOf(after));
    }

    // ---- the editor's reading of what a finding is

    [Theory]
    [InlineData("fn main(): void {\n    outer: for (x in [1]) { let _ = x; }\n}\n", "LYR-SEM0103")]
    [InlineData("fn f(spare: int): void { }\nfn main(): void { f(1); }\n", "LYR-SEM0198")]
    public async Task A_finding_of_code_that_does_nothing_is_tagged_unnecessary(string program, string code)
    {
        var (diagnostics, _) = await ActionsFor(program);
        var found = Assert.Single(diagnostics.EnumerateArray(), d => d.GetProperty("code").GetString() == code);
        Assert.Contains(1, found.GetProperty("tags").EnumerateArray().Select(t => t.GetInt32()));
    }

    // ---- organize imports and a file's header comment

    private static async Task<string> Organized(string program,
        [System.Runtime.CompilerServices.CallerMemberName] string name = "")
    {
        var (_, actions) = await ActionsFor(program, only: ["source.organizeImports"], name: name);
        return ApplyEdits(program, Assert.Single(actions));
    }

    [Fact]
    public async Task A_comment_at_the_top_of_the_file_stays_above_the_imports_whatever_their_order()
    {
        var organized = await Organized(
            "// A header that says what the file is.\n// Second line.\nimport app.b { two };\nimport app.a { one };\n\nfn main(): int {\n    return one() + two();\n}\n");
        Assert.StartsWith(
            "// A header that says what the file is.\n// Second line.\nimport app.a { one };\nimport app.b { two };\n", organized);
    }

    [Fact]
    public async Task A_header_comment_does_not_keep_the_first_import_from_merging_with_another_of_its_module()
    {
        var organized = await Organized(
            "// header\nimport app.a { one };\nimport app.b { two };\nimport app.a { three };\n\nfn main(): void { }\n");
        Assert.StartsWith("// header\nimport app.a { one, three };\nimport app.b { two };\n", organized);
    }

    [Fact]
    public async Task A_comment_above_an_import_that_is_not_at_the_top_of_the_file_still_moves_with_it()
    {
        var organized = await Organized(
            "module app.main;\n// about b\nimport app.b { two };\nimport app.a { one };\n\nfn main(): int {\n    return one() + two();\n}\n");
        Assert.Contains("import app.a { one };\n// about b\nimport app.b { two };\n", organized);
    }

    // ---- an import for a name of the standard library

    [Fact]
    public async Task A_name_of_a_library_module_the_program_does_not_import_is_offered_as_an_import()
    {
        var (after, _) = await Repaired("fn main(): void { let _ = fileName(\"a/b\"); }\n", "LYR-SEM0002",
            t => t == "Import 'fileName' from std.path");
        Assert.StartsWith("import std.path { fileName };\n", after);
    }

    [Fact]
    public async Task A_name_the_library_does_not_export_is_offered_no_import()
    {
        var (before, actions) = await ActionsFor("fn main(): void { let _ = noSuchThingAnywhere(\"a\"); }\n");
        Assert.NotEmpty(CodesOf(before));
        Assert.DoesNotContain(actions, a => TitleOf(a).StartsWith("Import '", StringComparison.Ordinal));
    }
}

public sealed partial class CodeActionTests
{
    // ---- the constants an interface requires (lyric#786)

    [Fact]
    public async Task A_required_static_let_is_written_with_the_interfaces_type_and_a_value_that_stops()
    {
        var (after, action) = await Repaired(
            "interface Named { static let label: string; }\nstruct S :: [Named] { x: int, }\nfn main(): void { }\n",
            "LYR-SEM0020", t => t == "Implement missing members");
        Assert.Contains("static let label: string = panic(\"not written yet\");", after);
        Assert.False(action.GetProperty("isPreferred").GetBoolean());
    }

    [Fact]
    public async Task A_required_static_let_of_self_is_written_with_self()
    {
        var (after, _) = await Repaired(
            "interface Zero { static let zero: Self; }\nstruct S :: [Zero] { x: int, }\nfn main(): void { }\n",
            "LYR-SEM0020", t => t == "Implement missing members");
        Assert.Contains("static let zero: Self = panic(\"not written yet\");", after);
    }

    [Fact]
    public async Task A_static_let_the_type_already_has_is_not_written_again()
    {
        var (_, actions) = await ActionsFor(
            "interface Named { static let label: string; }\nstruct S :: [Named] { x: int, static let label: string = \"s\"; }\nfn main(): void { }\n");
        Assert.DoesNotContain(actions, a => TitleOf(a).StartsWith("Implement missing", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_associated_type_is_left_to_the_author_whatever_else_is_written()
    {
        var program = "interface Bag { type Item; fn size(): int; }\nstruct S :: [Bag] { x: int, }\nfn main(): void { }\n";
        var (_, actions) = await ActionsFor(program);
        var implement = Assert.Single(actions, a => TitleOf(a).StartsWith("Implement missing", StringComparison.Ordinal));
        // the one `type Item;` is the interface's own: nothing is written for it
        Assert.Equal(1, ApplyEdits(program, implement).Split("type Item").Length - 1);
    }

    // a 'const' is folded in translation: no placeholder stands for its value
    [Fact]
    public async Task A_required_const_is_left_to_the_author_beside_a_method_that_is_written()
    {
        var program = "interface Sized { const size: int; fn show(): int; }\nstruct S :: [Sized] { x: int, }\nfn main(): void { }\n";
        // the finding stays for the constant, so the edit is applied and not asked to clear it
        var (_, actions) = await ActionsFor(program);
        var after = ApplyEdits(program, Assert.Single(actions, a => TitleOf(a) == "Implement missing method"));
        Assert.Contains("fn show(): int", after.Split("struct S")[1]);
        Assert.DoesNotContain("static let", after);
        Assert.Equal(1, after.Split("size").Length - 1);
    }

    [Fact]
    public async Task A_generic_type_gets_no_static_let_that_could_not_be_translated()
    {
        var (_, actions) = await ActionsFor(
            "interface Named { static let label: string; }\nstruct G<T> :: [Named] { v: T, }\nfn main(): void { }\n");
        Assert.DoesNotContain(actions, a => TitleOf(a).StartsWith("Implement missing", StringComparison.Ordinal));
    }

    // 'T[]' with 'T' an optional or a function type is an array OF it, not an optional or a function of an array
    [Theory]
    [InlineData("?int", "(?int)[]", "?(?int)", "(?int)", "*(?int)")]
    [InlineData("fn() -> int", "(fn() -> int)[]", "?(fn() -> int)", "(fn() -> int)", "*(fn() -> int)")]
    [InlineData("*int", "(*int)[]", "?(*int)", "(*int)", "*(*int)")]
    [InlineData("int[]", "int[][]", "?int[]", "int[]", "*int[]")]
    [InlineData("int", "int[]", "?int", "int", "*int")]
    public async Task A_type_argument_keeps_its_own_type_beside_what_stands_around_it(
        string argument, string array, string optional, string thrower, string pointer)
    {
        var program = "interface All<T> { static let all: T[]; fn first(): ?T; fn each(xs: T[]): void; fn must(): T throws Error; fn at(p: *T): void; }\n"
            + $"struct S :: [All<{argument}>] {{ x: int, }}\nfn main(): void {{ }}\n";
        var (after, _) = await Repaired(program, "LYR-SEM0020", t => t == "Implement missing members");
        Assert.Contains($"static let all: {array} = panic", after);
        Assert.Contains($"fn first(): {optional} {{", after);
        Assert.Contains($"fn each(xs: {array}): void {{", after);
        Assert.Contains($"fn must(): {thrower} throws Error {{", after);
        Assert.Contains($"fn at(p: {pointer}): void {{", after);
    }
}
