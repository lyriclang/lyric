using System.Text.Json;
using Lyric.Lsp;
using Lyric.Lsp.Analysis;
using Lyric.Lsp.Documents;
using Lyric.Lsp.Protocol;

namespace Lyric.Tests.Lsp;

/// <summary>
/// The quick fixes: the changes a finding's notes suggest, word for word, the one <c>lyric fix</c>
/// would apply preferred; a lint's <c>@Allow</c> above its declaration; and the catalog's page of
/// each code beside the finding.
/// </summary>
public sealed partial class CodeActionTests
{
    private static string BufferPath([System.Runtime.CompilerServices.CallerMemberName] string name = "") =>
        Path.Combine(AppContext.BaseDirectory, $"actions_{name.ToLowerInvariant()}.lyr");

    private static string DidOpen(string uri, string text) =>
        JsonSerializer.Serialize(new { textDocument = new { uri, languageId = "lyric", version = 1, text } });

    /// <summary>The program opened and analysed, its diagnostics and the actions over all of it.</summary>
    private static async Task<(JsonElement Diagnostics, JsonElement[] Actions)> ActionsFor(string program,
        string[]? only = null,
        [System.Runtime.CompilerServices.CallerMemberName] string name = "")
    {
        var uri = DocumentUri.FromFilePath(BufferPath(name));
        await using var harness = new ServerHarness(new LspServerOptions { Debounce = TimeSpan.Zero, Version = "5.0.0" });
        await harness.InitializeAsync();
        await harness.NotifyAsync(LspMethods.DidOpen, DidOpen(uri, program));
        var published = await harness.ReceiveNotificationAsync(LspMethods.PublishDiagnostics);

        var id = await harness.RequestAsync(LspMethods.CodeAction, JsonSerializer.Serialize(new
        {
            textDocument = new { uri },
            range = new { start = new { line = 0, character = 0 }, end = new { line = 99, character = 0 } },
            context = only is null
                ? (object)new { diagnostics = Array.Empty<object>() }
                : new { diagnostics = Array.Empty<object>(), only },
        }));
        var actions = (await harness.ReceiveResponseAsync(id)).GetProperty("result").EnumerateArray().ToArray();
        return (published.GetProperty("params").GetProperty("diagnostics"), actions);
    }

    /// <summary>The actions in the whole file when the client names the diagnostics it asks about:
    /// those of the published ones the chooser picks.</summary>
    private static async Task<(JsonElement[] Published, JsonElement[] Actions)> ActionsAsking(string program,
        Func<JsonElement[], JsonElement[]> choose, string[]? only = null,
        [System.Runtime.CompilerServices.CallerMemberName] string name = "")
    {
        var uri = DocumentUri.FromFilePath(BufferPath(name));
        await using var harness = new ServerHarness(new LspServerOptions { Debounce = TimeSpan.Zero, Version = "5.0.0" });
        await harness.InitializeAsync();
        await harness.NotifyAsync(LspMethods.DidOpen, DidOpen(uri, program));
        var published = (await harness.ReceiveNotificationAsync(LspMethods.PublishDiagnostics))
            .GetProperty("params").GetProperty("diagnostics").EnumerateArray().ToArray();

        var id = await harness.RequestAsync(LspMethods.CodeAction, JsonSerializer.Serialize(new
        {
            textDocument = new { uri },
            range = new { start = new { line = 0, character = 0 }, end = new { line = 99, character = 0 } },
            context = new { diagnostics = choose(published), only },
        }));
        var actions = (await harness.ReceiveResponseAsync(id)).GetProperty("result").EnumerateArray().ToArray();
        return (published, actions);
    }

    private static string ApplyEdits(string text, JsonElement action)
    {
        var edits = action.GetProperty("edit").GetProperty("changes").EnumerateObject().Single().Value
            .EnumerateArray()
            .Select(e =>
            {
                var r = e.GetProperty("range");
                return (
                    StartLine: r.GetProperty("start").GetProperty("line").GetInt32(),
                    StartChar: r.GetProperty("start").GetProperty("character").GetInt32(),
                    EndLine: r.GetProperty("end").GetProperty("line").GetInt32(),
                    EndChar: r.GetProperty("end").GetProperty("character").GetInt32(),
                    NewText: e.GetProperty("newText").GetString()!);
            })
            .OrderByDescending(e => e.StartLine)
            .ThenByDescending(e => e.StartChar)
            .ToList();

        var lines = text.Split('\n');
        var lineStarts = new int[lines.Length];
        for (var i = 1; i < lines.Length; i++)
            lineStarts[i] = lineStarts[i - 1] + lines[i - 1].Length + 1;

        int Offset(int line, int ch) => line >= lines.Length ? text.Length : lineStarts[line] + ch;

        var result = text;
        foreach (var e in edits)
        {
            var s = Offset(e.StartLine, e.StartChar);
            var end = Offset(e.EndLine, e.EndChar);
            result = result[..s] + e.NewText + result[end..];
        }
        return result;
    }

    private static (int Line, int Character, int EndLine, int EndCharacter, string Text) OnlyEdit(JsonElement action)
    {
        var edits = action.GetProperty("edit").GetProperty("changes").EnumerateObject().Single().Value;
        var edit = Assert.Single(edits.EnumerateArray());
        var range = edit.GetProperty("range");
        return (range.GetProperty("start").GetProperty("line").GetInt32(), range.GetProperty("start").GetProperty("character").GetInt32(),
            range.GetProperty("end").GetProperty("line").GetInt32(), range.GetProperty("end").GetProperty("character").GetInt32(),
            edit.GetProperty("newText").GetString()!);
    }

    [Fact]
    public async Task A_safe_change_the_compiler_suggests_is_the_preferred_fix()
    {
        // 'var' never assigned again: the warning suggests 'let', and 'lyric fix' would write it.
        var (_, actions) = await ActionsFor("fn main(): int {\n    var x = 1;\n    return x;\n}\n");
        var fix = Assert.Single(actions, a => a.GetProperty("title").GetString() == "write 'let'");
        Assert.Equal("quickfix", fix.GetProperty("kind").GetString());
        Assert.True(fix.GetProperty("isPreferred").GetBoolean());
        Assert.Equal((1, 4, 1, 7, "let"), OnlyEdit(fix));
    }

    [Fact]
    public async Task A_change_that_needs_a_reader_is_offered_and_not_preferred()
    {
        var (_, actions) = await ActionsFor("fn main(): int {\n    let count = 1;\n    return coun;\n}\n");
        var fix = Assert.Single(actions, a => a.GetProperty("title").GetString() == "did you mean 'count'?");
        Assert.False(fix.GetProperty("isPreferred").GetBoolean());
        Assert.Equal((2, 11, 2, 15, "count"), OnlyEdit(fix));
    }

    [Fact]
    public async Task A_lint_can_be_allowed_above_its_declaration()
    {
        var (_, actions) = await ActionsFor("fn main(): int {\n    let unused = 1;\n    return 0;\n}\n");
        var allow = Assert.Single(actions, a => a.GetProperty("title").GetString()!.StartsWith("allow 'unused-variable'", StringComparison.Ordinal));
        Assert.Equal((0, 0, 0, 0, "@Allow(\"unused-variable\")\n"), OnlyEdit(allow));
    }

    [Fact]
    public async Task A_lint_can_be_allowed_above_module_header_using_canonical_lint_name()
    {
        var (_, actions) = await ActionsFor("module;\nimport std.io { println };\nfn main(): int { return 0; }\n");
        var allow = Assert.Single(actions, a => a.GetProperty("title").GetString() == "allow 'unused-import' in this module (@Allow(\"unused-import\"))");
        Assert.Equal((0, 0, 0, 0, "@Allow(\"unused-import\")\n"), OnlyEdit(allow));
    }

    [Fact]
    public async Task Unresolved_generic_type_offers_auto_import_for_stripped_type_name()
    {
        var index = new WorkspaceSymbolIndex();
        var depPath = Path.Combine(AppContext.BaseDirectory, "dep_bucket.lyr");
        var depText = "pub struct Bucket<K, V> { len: int }\n";
        var depRes = Lyric.Compiler.SourceCompiler.Check(Lyric.Compiler.ScriptSource.FromBuffer(depPath, depText, "app.collections"), Single.Options(depPath));
        Assert.NotNull(depRes.Model);
        index.UpdateCompilation(depRes.Model!, depRes.Sources);
        Assert.NotEmpty(index.FindExportsByName("Bucket"));

        var path = BufferPath();
        var uri = DocumentUri.FromFilePath(path);
        var text = "fn main(): void {\n    let m: ?Bucket<string, int> = null;\n}\n";
        var res = Lyric.Compiler.SourceCompiler.Check(Lyric.Compiler.ScriptSource.FromBuffer(path, text), Single.Options(path));
        Assert.NotNull(res.Model);
        var file = DiagnosticMapper.FindFile(res.Sources, path);
        var snap = new AnalysisSnapshot(res.Model!, res.Sources, file, res.Model!.Entry, text, 1, false);
        var diags = res.Diagnostics.SortedSnapshot();
        Assert.Contains(diags, d => d.Code == "LYR-SEM0011");
        var actions = CodeActionProvider.At(path, uri,
            new Lyric.Lsp.Protocol.Range { Start = new Position { Line = 0, Character = 0 }, End = new Position { Line = 3, Character = 0 } },
            res.Sources, diags, snap, "5.0.0", index);
        var importAction = Assert.Single(actions, a => a.Title == "Import 'Bucket' from app.collections");
        Assert.Equal("import app.collections { Bucket };\n", importAction.Edit!.Changes![uri][0].NewText);
    }

    [Fact]
    public async Task A_naming_finding_offers_the_rename_of_the_declaration_and_its_uses()
    {
        const string program =
            "fn my_val(): int { return 1; }\n" +
            "fn main(): int {\n    return my_val() + my_val();\n}\n";

        var (diagnostics, actions) = await ActionsFor(program);
        Assert.Contains(diagnostics.EnumerateArray(), d => d.GetProperty("code").GetString() == "LYR-SEM0215");

        // One edit at the declaration alone would break both calls: the action is the rename.
        var rename = Assert.Single(actions, a => a.GetProperty("title").GetString() == "Rename 'my_val' to 'myVal' everywhere");
        Assert.Equal(
            "fn myVal(): int { return 1; }\n" +
            "fn main(): int {\n    return myVal() + myVal();\n}\n",
            ApplyEdits(program, rename));
        Assert.DoesNotContain(actions, a => a.GetProperty("title").GetString() == "'myVal'");
    }

    [Fact]
    public async Task An_error_without_a_suggestion_offers_nothing()
    {
        // The counter-check: no action the compiler did not suggest.
        var (_, actions) = await ActionsFor("fn main(): int {\n    let x: int = \"no\";\n    return x;\n}\n");
        Assert.Empty(actions);
    }

    [Fact]
    public async Task A_finding_links_its_page_in_the_catalog()
    {
        var (diagnostics, _) = await ActionsFor("fn main(): int {\n    let x: int = \"no\";\n    return x;\n}\n");
        var finding = Assert.Single(diagnostics.EnumerateArray());
        Assert.Equal("https://lyriclang.de/5.0/diagnostics/LYR-SEM0001/",
            finding.GetProperty("codeDescription").GetProperty("href").GetString());
    }

    [Fact]
    public async Task Missing_match_arms_quickfix_adds_non_preferred_panic_arms_for_enum_optional_and_bool()
    {
        const string enumProgram =
            "enum Shape {\n" +
            "    Empty,\n" +
            "    Circle(float),\n" +
            "    Rect { w: int, h: int }\n" +
            "}\n" +
            "fn area(s: Shape): int {\n" +
            "    return match (s) {\n" +
            "        .Empty => 0,\n" +
            "    };\n" +
            "}\n" +
            "fn main(): int { return area(.Empty); }\n";

        var (_, enumActions) = await ActionsFor(enumProgram, only: ["quickfix"]);
        var enumFix = Assert.Single(enumActions, a => a.GetProperty("title").GetString() == "Add missing match arms");
        Assert.False(enumFix.GetProperty("isPreferred").GetBoolean());
        var updatedEnum = ApplyEdits(enumProgram, enumFix);
        Assert.Contains(".Circle(_) => panic(\"not written yet\"),", updatedEnum);
        Assert.Contains(".Rect { w = _, h = _ } => panic(\"not written yet\"),", updatedEnum);

        const string optAndBoolProgram =
            "fn check(x: ?bool): int {\n" +
            "    return match (x) {\n" +
            "        true => 1\n" +
            "    };\n" +
            "}\n" +
            "fn main(): int { return check(null); }\n";

        var (_, optActions) = await ActionsFor(optAndBoolProgram, only: ["quickfix"]);
        var optFix = Assert.Single(optActions, a => a.GetProperty("title").GetString() == "Add missing match arms");
        Assert.False(optFix.GetProperty("isPreferred").GetBoolean());
        var updatedOpt = ApplyEdits(optAndBoolProgram, optFix);
        Assert.Contains("true => 1,", updatedOpt);
        Assert.Contains("null => panic(\"not written yet\"),", updatedOpt);
        Assert.Contains("false => panic(\"not written yet\"),", updatedOpt);
    }

    [Fact]
    public async Task Missing_interface_methods_quickfix_inserts_typed_stubs_for_struct_class_enum_and_extend()
    {
        const string program =
            "interface Worker {\n" +
            "    mut fn step(delta: int): bool throws;\n" +
            "    static fn label(): string;\n" +
            "}\n" +
            "struct Bot :: [Worker] {\n" +
            "    id: int\n" +
            "}\n" +
            "enum Mode :: [Worker] {\n" +
            "    Fast\n" +
            "}\n" +
            "class Runner :: [Worker] {\n" +
            "    name: string,\n" +
            "}\n" +
            "struct Tag { v: int }\n" +
            "extend Tag :: [Worker] {\n" +
            "}\n" +
            "fn main(): int { return 0; }\n";

        var (_, actions) = await ActionsFor(program, only: ["quickfix"]);
        var implFixes = actions.Where(a => a.GetProperty("title").GetString() == "Implement missing methods").ToArray();
        Assert.Equal(4, implFixes.Length);
        Assert.All(implFixes, a => Assert.False(a.GetProperty("isPreferred").GetBoolean()));

        var botEdited = ApplyEdits(program, implFixes[0]);
        Assert.Contains("id: int,", botEdited);
        Assert.Contains("mut fn step(delta: int): bool throws { panic(\"not written yet\"); }", botEdited);
        Assert.Contains("static fn label(): string { panic(\"not written yet\"); }", botEdited);

        var modeEdited = ApplyEdits(program, implFixes[1]);
        Assert.Contains("Fast;", modeEdited);

        var runnerEdited = ApplyEdits(program, implFixes[2]);
        Assert.Contains("name: string,", runnerEdited);

        var extendEdited = ApplyEdits(program, implFixes[3]);
        Assert.Contains("mut fn step(delta: int): bool throws { panic(\"not written yet\"); }", extendEdited);
    }

    [Fact]
    public async Task Source_organizeImports_and_removeUnused_produce_expected_edits()
    {
        const string organizeProgram =
            "import app.helper;\n" +
            "import std.collections { Set };\n" +
            "import std.io { println };\n" +
            "import std.collections { Map };\n" +
            "fn main(): int {\n" +
            "    println(\"ok\");\n" +
            "    return 0;\n" +
            "}\n";

        var (_, orgActions) = await ActionsFor(organizeProgram, only: ["source.organizeImports"]);
        var organize = Assert.Single(orgActions);
        Assert.Equal("source.organizeImports", organize.GetProperty("kind").GetString());
        var organized = ApplyEdits(organizeProgram, organize);
        Assert.StartsWith(
            "import std.collections { Map, Set };\n" +
            "import std.io { println };\n\n" +
            "import app.helper;",
            organized);

        const string removeProgram =
            "import std.fs { readText };\n" +
            "import std.collections { Map, Set };\n" +
            "import std.io { println };\n" +
            "fn effect(): int { return 1; }\n" +
            "fn main(): int {\n" +
            "    let unused = 42;\n" +
            "    let kept = effect();\n" +
            "    println(\"ok\");\n" +
            "    return 0;\n" +
            "}\n";

        var (_, remActions) = await ActionsFor(removeProgram, only: ["source.removeUnused"]);
        var remove = Assert.Single(remActions);
        Assert.Equal("source.removeUnused", remove.GetProperty("kind").GetString());
        var cleaned = ApplyEdits(removeProgram, remove);
        Assert.DoesNotContain("std.fs", cleaned);
        Assert.DoesNotContain("std.collections", cleaned);
        Assert.DoesNotContain("let unused", cleaned);
        Assert.Contains("let kept = effect();", cleaned);
        Assert.Contains("println(\"ok\")", cleaned);
    }

    [Fact]
    public async Task Grouped_imports_work_with_organizeImports_and_removeUnused()
    {
        const string organizeProgram =
            "import self.util { z, self as u };\n" +
            "import std { io { println, eprintln }, fs };\n" +
            "import std { io { readLine }, path };\n" +
            "fn main(): int { return 0; }\n";

        var (_, orgActions) = await ActionsFor(organizeProgram, only: ["source.organizeImports"]);
        var organize = Assert.Single(orgActions);
        var organized = ApplyEdits(organizeProgram, organize);
        Assert.StartsWith(
            "import std { fs, path, io { eprintln, println, readLine } };\n\n" +
            "import self.util { self as u, z };",
            organized);

        const string removeProgram =
            "import std { io { println, eprintln }, math { abs, sqrt } };\n" +
            "fn main(): void {\n" +
            "    println(\"ok\");\n" +
            "}\n";

        var (_, remActions) = await ActionsFor(removeProgram, only: ["source.removeUnused"]);
        var remove = Assert.Single(remActions);
        var cleaned = ApplyEdits(removeProgram, remove);
        Assert.Contains("import std { io { println } };", cleaned);
        Assert.DoesNotContain("eprintln", cleaned);
        Assert.DoesNotContain("math", cleaned);
    }

    private const string TwoOnOneLine = "fn main(): int {\n    var x = 1; var y = 2;\n    return x + y;\n}\n";

    [Fact]
    public async Task The_diagnostics_a_client_names_narrow_the_actions_to_theirs()
    {
        // Two findings stand on line 1, each with a 'let' to write at its own place. Both are in
        // the range asked about; only one is the diagnostic asked about.
        var (published, all) = await ActionsFor(TwoOnOneLine);
        var letsBefore = all.Where(a => a.GetProperty("title").GetString() == "write 'let'").ToArray();
        Assert.Equal(2, letsBefore.Length);

        var (_, asked) = await ActionsAsking(TwoOnOneLine, found => [found.First(IsUnusedMutable)]);
        var only = Assert.Single(asked, a => a.GetProperty("kind").GetString() == "quickfix"
            && a.GetProperty("title").GetString() == "write 'let'");
        Assert.Equal((1, 4, 1, 7, "let"), OnlyEdit(only));

        var (_, other) = await ActionsAsking(TwoOnOneLine, found => [found.Last(IsUnusedMutable)]);
        var second = Assert.Single(other, a => a.GetProperty("kind").GetString() == "quickfix"
            && a.GetProperty("title").GetString() == "write 'let'");
        Assert.NotEqual(OnlyEdit(only), OnlyEdit(second));
    }

    private static bool IsUnusedMutable(JsonElement diagnostic) =>
        diagnostic.GetProperty("message").GetString()!.Contains("never reassigned", StringComparison.Ordinal);

    [Fact]
    public async Task A_diagnostic_that_matches_nothing_gets_no_quick_fix_and_the_source_actions_stay()
    {
        var elsewhere = new { range = new { start = new { line = 9, character = 0 }, end = new { line = 9, character = 3 } }, code = "LYR-SEM9999", message = "x", severity = 2 };
        var uri = DocumentUri.FromFilePath(BufferPath());
        await using var harness = new ServerHarness(new LspServerOptions { Debounce = TimeSpan.Zero, Version = "5.0.0" });
        await harness.InitializeAsync();
        await harness.NotifyAsync(LspMethods.DidOpen, DidOpen(uri, TwoOnOneLine));
        await harness.ReceiveNotificationAsync(LspMethods.PublishDiagnostics);

        var id = await harness.RequestAsync(LspMethods.CodeAction, JsonSerializer.Serialize(new
        {
            textDocument = new { uri },
            range = new { start = new { line = 0, character = 0 }, end = new { line = 99, character = 0 } },
            context = new { diagnostics = new[] { elsewhere } },
        }));
        var actions = (await harness.ReceiveResponseAsync(id)).GetProperty("result").EnumerateArray().ToArray();

        Assert.DoesNotContain(actions, a => a.GetProperty("kind").GetString() == "quickfix");
        Assert.Contains(actions, a => a.GetProperty("kind").GetString() == "source.fixAll");
    }

    [Fact]
    public async Task Fix_all_is_offered_for_a_single_safe_fix()
    {
        const string program = "fn main(): int {\n    var x = 1;\n    return x;\n}\n";
        var (_, actions) = await ActionsFor(program, only: ["source.fixAll"]);
        var all = Assert.Single(actions);
        Assert.Equal("source.fixAll", all.GetProperty("kind").GetString());
        Assert.Equal("fn main(): int {\n    let x = 1;\n    return x;\n}\n", ApplyEdits(program, all));
    }

    /// <summary>Two findings ask for one change: the import a name needs, written once.</summary>
    [Fact]
    public async Task Fix_all_makes_one_change_two_findings_ask_for_once()
    {
        const string program = "fn main(): void {\n    println(\"a\");\n    println(\"b\");\n}\n";
        var (_, actions) = await ActionsFor(program, only: ["source.fixAll"]);
        var written = ApplyEdits(program, Assert.Single(actions));
        Assert.Equal("import std.io { println };\n" + program, written);
    }

    [Fact]
    public async Task Fix_all_is_not_offered_where_there_is_no_safe_fix()
    {
        var (_, actions) = await ActionsFor("fn main(): int {\n    return 0;\n}\n", only: ["source.fixAll"]);
        Assert.Empty(actions);
    }

    [Theory]
    [InlineData("a / b")]
    [InlineData("a + b")]
    [InlineData("-a")]
    public async Task An_unused_binding_whose_value_can_panic_or_call_an_operator_is_not_deleted(string value)
    {
        // Division by zero and overflow panic; an operator can be a conformance with any body.
        var program = $"fn f(a: int, b: int): int {{\n    let unused = {value};\n    return 0;\n}}\nfn main(): int {{ return f(1, 2); }}\n";
        var (_, actions) = await ActionsFor(program, only: ["source.removeUnused"]);
        Assert.Empty(actions);
    }

    [Fact]
    public async Task An_unused_binding_of_a_literal_is_still_deleted()
    {
        var program = "fn main(): int {\n    let unused = 3;\n    return 0;\n}\n";
        var (_, actions) = await ActionsFor(program, only: ["source.removeUnused"]);
        var remove = Assert.Single(actions);
        Assert.DoesNotContain("unused", ApplyEdits(program, remove));
    }
}
