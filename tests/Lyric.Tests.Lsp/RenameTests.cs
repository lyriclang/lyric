using Lyric.AST;
using Lyric.Compiler;
using Lyric.Core;
using Lyric.Lsp.Analysis;
using Lyric.Lsp.Documents;

namespace Lyric.Tests.Lsp;

/// <summary>
/// Renaming: every place the name stands, and only places the name stands.
///
/// <para>The edits are asserted as TEXTS — every edit's span must slice to exactly the old name.
/// An edit that covers more than the name corrupts the program when the new name replaces it, so
/// this property IS the feature.</para>
/// </summary>
public sealed class RenameTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(),
        "lyric-lsp-rename-" + Guid.NewGuid().ToString("N")[..8]);

    public RenameTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "src"));
        File.WriteAllText(Path.Combine(_dir, "lyric.toml"), "[package]\nname = \"app\"\nversion = \"0.1.0\"\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        GC.SuppressFinalize(this);
    }

    private string Write(string name, string text)
    {
        var path = Path.Combine(_dir, "src", name);
        File.WriteAllText(path, text);
        return path;
    }

    private static CompileResult Check(params string[] paths)
    {
        var unit = PackageUnit.Find(paths[0], out var refused) ?? throw new InvalidOperationException(refused?.Text);
        return SourceCompiler.CheckProject(
            paths.Select(p => ScriptSource.FromDisk(p, unit.ModuleOf(p)!)).ToArray(), unit.Options);
    }

    private static Module RootOf(SemanticModel model, FileId file)
    {
        foreach (var module in model.Compilation.Modules)
        {
            var ast = model.Compilation.AstOf(module);
            if (ast.Span.File == file) return ast;
        }

        throw new InvalidOperationException("no module was parsed from this file");
    }

    private static (IReadOnlyList<ReferenceSite>? Edits, string? Refusal) RenameAt(
        CompileResult result, string path, int offset, string newName, bool projectWide = true)
    {
        Assert.NotNull(result.Model);
        var file = DiagnosticMapper.FindFile(result.Sources, path);
        Assert.True(file.IsValid);

        return RenameProvider.Rename(
            result.Model, RootOf(result.Model, file), file, offset, newName, projectWide);
    }

    /// <summary>Every edit as the text its span covers today — each must be the old name.</summary>
    private static string[] Texts(CompileResult result, IEnumerable<ReferenceSite> edits) =>
        edits
            .Select(e => result.Sources.GetText(e.File).Substring(e.Span.Start, e.Span.Length))
            .ToArray();

    /// <summary>The files as they read after the edits: each site's own text, the new name where
    /// it has none. Keyed by file name.</summary>
    private static Dictionary<string, string> Applied(CompileResult result, IEnumerable<ReferenceSite> edits, string newName)
    {
        var texts = new Dictionary<string, string>();
        foreach (var group in edits.GroupBy(e => e.File))
        {
            var text = result.Sources.GetText(group.Key);
            foreach (var e in group.OrderByDescending(e => e.Span.Start))
                text = text[..e.Span.Start] + (e.Text ?? newName) + text[e.Span.End..];
            texts[Path.GetFileName(result.Sources.GetPath(group.Key))] = text;
        }

        return texts;
    }

    /// <summary>Writes the renamed files and compiles the package again: a rename that leaves a
    /// program that does not compile is not a rename.</summary>
    private void AssertStillCompiles(Dictionary<string, string> applied, params string[] paths)
    {
        foreach (var (name, text) in applied)
            File.WriteAllText(Path.Combine(_dir, "src", name), text);

        var after = Check(paths);
        Assert.True(after.Ok, string.Join("\n",
            after.Diagnostics.SortedSnapshot().Select(d => $"{d.Code}: {d.Message}")));
    }

    // ------------------------------------------------------------------ across files

    [Fact]
    public void A_function_rename_reaches_the_importing_file_and_its_import_clause()
    {
        // The headline: the declaration, the call in ANOTHER file, and the name inside
        // 'import app.util { value }' — the clause declares a binding rather than using the target, so
        // no reference table carries it, and forgetting it breaks every importer.
        var utilText = "pub fn value(): int { return 1; }\n";
        var appText = "import app.util { value };\n\nfn main(): int { return value(); }\n";
        var util = Write("util.lyr", utilText);
        var app = Write("app.lyr", appText);

        var result = Check(app, util);
        var (edits, refusal) = RenameAt(result, util,
            utilText.IndexOf("value", StringComparison.Ordinal) + 1, "amount");

        Assert.Null(refusal);
        Assert.NotNull(edits);
        Assert.Equal(3, edits.Count);
        Assert.All(Texts(result, edits), text => Assert.Equal("value", text));

        // Two files are touched: the rename is exactly as project-wide as the compilation.
        Assert.Equal(2, edits.Select(e => e.File).Distinct().Count());
    }

    [Fact]
    public void A_constant_rename_reaches_the_lengths_and_the_patterns_that_name_it()
    {
        var sizesText = "pub const side = 2;\npub struct Box { pub const wide = side; }\n";
        var appText = "import app.sizes { side, Box };\n\n"
            + "fn main(): int {\n    let x: int[side] = [1, 2];\n    let y: int[Box.wide] = [1, 2];\n"
            + "    return match (x.length()) { Box.wide => y.length(), _ => side };\n}\n";
        var sizes = Write("sizes.lyr", sizesText);
        var app = Write("app.lyr", appText);

        var result = Check(app, sizes);
        var (edits, refusal) = RenameAt(result, sizes, sizesText.IndexOf("side", StringComparison.Ordinal) + 1, "edge");
        Assert.Null(refusal);
        AssertStillCompiles(Applied(result, edits!, "edge"), app, sizes);

        result = Check(app, sizes);
        var renamed = File.ReadAllText(sizes);
        (edits, refusal) = RenameAt(result, sizes, renamed.IndexOf("wide", StringComparison.Ordinal) + 1, "across");
        Assert.Null(refusal);
        Assert.Equal(3, edits!.Count);
        AssertStillCompiles(Applied(result, edits, "across"), app, sizes);

        // the type stands before the constant in a length and in a pattern
        result = Check(app, sizes);
        (edits, refusal) = RenameAt(result, sizes, File.ReadAllText(sizes).IndexOf("Box", StringComparison.Ordinal) + 1, "Crate");
        Assert.Null(refusal);
        AssertStillCompiles(Applied(result, edits!, "Crate"), app, sizes);
    }

    [Fact]
    public void A_constant_rename_reaches_the_conditions_of_comptime_asserts()
    {
        var sizesText = "pub const side = 2;\n";
        var appText = "import app.sizes { side };\n\ncomptime assert(side > 0, \"at module level\");\n\n"
            + "struct Box {\n    x: int,\n    comptime assert(side > 0, \"in a type\");\n}\n\n"
            + "fn main(): int {\n    comptime assert(side > 0, \"in a body\");\n    return Box { x = 0 }.x;\n}\n";
        var sizes = Write("sizes.lyr", sizesText);
        var app = Write("app.lyr", appText);

        var result = Check(app, sizes);
        var (edits, refusal) = RenameAt(result, sizes, sizesText.IndexOf("side", StringComparison.Ordinal) + 1, "edge");

        Assert.Null(refusal);
        // the declaration, the name in the import and the three conditions
        Assert.Equal(5, edits!.Count);
        AssertStillCompiles(Applied(result, edits, "edge"), app, sizes);
    }

    [Fact]
    public void A_struct_rename_covers_annotation_initializer_and_import()
    {
        var shapesText = "pub struct Point { x: int, }\n";
        var appText = "import app.shapes { Point };\n\n"
            + "fn main(): int {\n    let p: Point = Point { x = 1 };\n    return p.x;\n}\n";
        var shapes = Write("shapes.lyr", shapesText);
        var app = Write("app.lyr", appText);

        var result = Check(app, shapes);
        var (edits, refusal) = RenameAt(result, shapes,
            shapesText.IndexOf("Point", StringComparison.Ordinal) + 1, "Vec");

        Assert.Null(refusal);
        Assert.NotNull(edits);

        // Declaration, import clause, annotation, initializer head — and each is the NAME, not
        // the initializer or the generic form around it.
        Assert.Equal(4, edits.Count);
        Assert.All(Texts(result, edits), text => Assert.Equal("Point", text));
    }

    [Fact]
    public void A_field_rename_covers_access_and_initializer_field()
    {
        var text = "struct Point { x: int, }\n"
            + "fn main(): int {\n    let p = Point { x = 1 };\n    return p.x;\n}\n";
        var app = Write("app.lyr", text);

        var result = Check(app);
        var (edits, refusal) = RenameAt(result, app,
            text.IndexOf("x: int", StringComparison.Ordinal), "width");

        Assert.Null(refusal);
        Assert.NotNull(edits);
        Assert.Equal(3, edits.Count);
        Assert.All(Texts(result, edits), edit => Assert.Equal("x", edit));
    }

    // ------------------------------------------------------------------ the operator seam

    [Fact]
    public void A_method_behind_an_operator_is_refused_since_the_operator_would_break()
    {
        // 'a + b' calls 'add' through the conformance, and the sema records that call on a node it
        // synthesized, whose text contains no 'add' to replace.
        var text = "import std.core { Add };\n\n"
            + "struct Vec :: [Add] {\n"
            + "    x: int,\n"
            + "    fn add(other: Vec): Vec {\n"
            + "        return Vec { x = this.x + other.x };\n"
            + "    }\n"
            + "}\n\n"
            + "fn main(): int {\n"
            + "    let a = Vec { x = 1 };\n"
            + "    let b = Vec { x = 2 };\n"
            + "    let c = a + b;\n"
            + "    let d = a.add(b);\n"
            + "    return c.x + d.x;\n"
            + "}\n";
        var app = Write("app.lyr", text);

        var result = Check(app);
        Assert.True(result.Ok, string.Join("\n",
            result.Diagnostics.SortedSnapshot().Select(d => $"{d.Code}: {d.Message}")));

        var (edits, refusal) = RenameAt(result, app,
            text.IndexOf("fn add", StringComparison.Ordinal) + 4, "plus");

        // The method is what makes 'a + b' mean something: renamed alone it would end the conformance
        // and break the operator, so the rename is refused rather than half done.
        Assert.Null(edits);
        Assert.Contains("belongs to the conformance of an interface", refusal);
    }

    // ------------------------------------------------------------------ refusals

    [Fact]
    public void The_standard_library_is_not_renamed_from_here()
    {
        var text = "import std.io { println };\n\n"
            + "fn main(): int {\n    println(\"hi\");\n    return 0;\n}\n";
        var app = Write("app.lyr", text);

        var result = Check(app);
        var (edits, refusal) = RenameAt(result, app,
            text.IndexOf("println(\"hi\")", StringComparison.Ordinal) + 1, "shout");

        Assert.Null(edits);
        Assert.Contains("outside this package", refusal);
    }

    [Fact]
    public void A_keyword_is_not_a_new_name()
    {
        var text = "fn value(): int { return 1; }\nfn main(): int { return value(); }\n";
        var app = Write("app.lyr", text);

        var result = Check(app);

        foreach (var illegal in new[] { "fn", "my name", "3rd", "@tag", "" })
        {
            var (edits, refusal) = RenameAt(result, app, text.IndexOf("fn value",
                StringComparison.Ordinal) + 4, illegal);

            Assert.Null(edits);
            Assert.Contains("identifier", refusal);
        }
    }

    [Fact]
    public void A_module_is_refused_with_its_reason()
    {
        var utilText = "pub fn value(): int { return 1; }\n";
        var appText = "import app.util;\n\nfn main(): int { return util.value(); }\n";
        var util = Write("util.lyr", utilText);
        var app = Write("app.lyr", appText);

        var result = Check(app, util);
        var (edits, refusal) = RenameAt(result, app,
            appText.IndexOf("return util", StringComparison.Ordinal) + 8, "tools");

        Assert.Null(edits);
        Assert.Contains("module", refusal);
    }

    [Fact]
    public void Outside_a_package_a_rename_stays_in_the_file()
    {
        // A lone file reaches std and nothing else of the user's: a rename inside it is the whole
        // rename, and allowed; std's names are refused as everywhere.
        var loose = Path.Combine(_dir, "loose.lyr");
        var text = "import std.io { println };\n\nfn main(): int {\n"
            + "    let total = 1;\n    println(total);\n    return total;\n}\n";
        File.WriteAllText(loose, text);

        var result = Single.Check(loose, text);
        Assert.NotNull(result.Model);
        var file = DiagnosticMapper.FindFile(result.Sources, loose);

        var (localEdits, localRefusal) = RenameProvider.Rename(result.Model, result.Model.Entry, file,
            text.IndexOf("total", StringComparison.Ordinal) + 1, "sum", projectWide: false);
        Assert.Null(localRefusal);
        Assert.NotNull(localEdits);
        Assert.Equal(3, localEdits.Count);

        var (stdEdits, stdRefusal) = RenameProvider.Rename(result.Model, result.Model.Entry, file,
            text.IndexOf("println(total)", StringComparison.Ordinal) + 1, "show", projectWide: false);
        Assert.Null(stdEdits);
        Assert.Contains("outside this package", stdRefusal);
    }

    // ------------------------------------------------------------------ prepare

    [Fact]
    public void Prepare_answers_the_name_range_and_placeholder()
    {
        var text = "fn value(): int { return 1; }\nfn main(): int { return value(); }\n";
        var app = Write("app.lyr", text);

        var result = Check(app);
        Assert.NotNull(result.Model);
        var file = DiagnosticMapper.FindFile(result.Sources, app);

        var (range, refusal) = RenameProvider.Prepare(result.Model,
            RootOf(result.Model, file), file,
            text.IndexOf("return value", StringComparison.Ordinal) + 8, projectWide: true);

        Assert.Null(refusal);
        Assert.NotNull(range);
        Assert.Equal("value", range.Placeholder);
        Assert.Equal("value",
            result.Sources.GetText(range.Span.File)
                .Substring(range.Span.Start, range.Span.Length));
    }

    [Fact]
    public void Rename_reaches_leaf_inside_nested_self_grouped_import()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "src", "util"));
        var mathText = "pub fn value(): int { return 1; }\n";
        var appText = "import self { util { math { value } } };\n\nfn main(): int { return value(); }\n";
        var math = Write(Path.Combine("util", "math.lyr"), mathText);
        var app = Write("app.lyr", appText);

        var result = Check(app, math);
        var (edits, refusal) = RenameAt(result, math,
            mathText.IndexOf("value", StringComparison.Ordinal) + 1, "amount");

        Assert.Null(refusal);
        Assert.NotNull(edits);
        Assert.Equal(3, edits.Count);
        Assert.All(Texts(result, edits), text => Assert.Equal("value", text));
    }

    // ------------------------------------------------------------------ shorthand and alias

    private const string ShorthandProgram =
        "struct Point { x: int, }\n"
        + "fn main(): int {\n    let x = 1;\n    let p = Point { x };\n    return p.x + x;\n}\n";

    [Fact]
    public void Renaming_a_field_writes_the_shorthand_out_and_keeps_the_local()
    {
        var app = Write("app.lyr", ShorthandProgram);

        var result = Check(app);
        Assert.True(result.Ok);
        var (edits, refusal) = RenameAt(result, app,
            ShorthandProgram.IndexOf("x: int", StringComparison.Ordinal), "width");

        Assert.Null(refusal);
        Assert.NotNull(edits);
        var applied = Applied(result, edits, "width");
        Assert.Equal(
            "struct Point { width: int, }\n"
            + "fn main(): int {\n    let x = 1;\n    let p = Point { width = x };\n    return p.width + x;\n}\n",
            applied["app.lyr"]);
        AssertStillCompiles(applied, app);
    }

    [Fact]
    public void Renaming_the_local_writes_the_shorthand_out_and_keeps_the_field()
    {
        var app = Write("app.lyr", ShorthandProgram);

        var result = Check(app);
        var (edits, refusal) = RenameAt(result, app,
            ShorthandProgram.IndexOf("let x", StringComparison.Ordinal) + 4, "val");

        Assert.Null(refusal);
        Assert.NotNull(edits);
        var applied = Applied(result, edits, "val");
        Assert.Equal(
            "struct Point { x: int, }\n"
            + "fn main(): int {\n    let val = 1;\n    let p = Point { x = val };\n    return p.x + val;\n}\n",
            applied["app.lyr"]);
        AssertStillCompiles(applied, app);
    }

    [Fact]
    public void Renaming_a_parameter_writes_its_shorthand_out()
    {
        var text = "struct Point { x: int, }\n"
            + "fn make(x: int): Point {\n    return Point { x };\n}\n"
            + "fn main(): int {\n    return make(1).x;\n}\n";
        var app = Write("app.lyr", text);

        var result = Check(app);
        var (edits, refusal) = RenameAt(result, app,
            text.IndexOf("make(x", StringComparison.Ordinal) + 5, "val");

        Assert.Null(refusal);
        Assert.NotNull(edits);
        var applied = Applied(result, edits, "val");
        Assert.Contains("fn make(val: int): Point {\n    return Point { x = val };", applied["app.lyr"]);
        AssertStillCompiles(applied, app);
    }

    private const string AliasUtil = "pub fn f(): int { return 1; }\n";

    [Fact]
    public void Renaming_a_function_leaves_the_calls_through_an_alias_alone()
    {
        var appText = "import app.util { f as g };\n\nfn main(): int { return g(); }\n";
        var util = Write("util.lyr", AliasUtil);
        var app = Write("app.lyr", appText);

        var result = Check(app, util);
        Assert.True(result.Ok);
        var (edits, refusal) = RenameAt(result, util, AliasUtil.IndexOf("f()", StringComparison.Ordinal), "h");

        Assert.Null(refusal);
        Assert.NotNull(edits);
        var applied = Applied(result, edits, "h");

        // The leaf is renamed; the alias and the call through it are not.
        Assert.Equal("pub fn h(): int { return 1; }\n", applied["util.lyr"]);
        Assert.Equal("import app.util { h as g };\n\nfn main(): int { return g(); }\n", applied["app.lyr"]);
        AssertStillCompiles(applied, app, util);
    }

    [Fact]
    public void Renaming_from_a_plain_call_leaves_the_aliased_importer_alone()
    {
        var util = Write("util.lyr", AliasUtil);
        var plainText = "import app.util { f };\n\nfn plain(): int { return f(); }\n";
        var aliasText = "import app.util { f as g };\n\nfn aliased(): int { return g(); }\n";
        var plain = Write("plain.lyr", plainText);
        var aliased = Write("aliased.lyr", aliasText);
        var app = Write("app.lyr", "fn main(): int { return 0; }\n");

        var result = Check(app, util, plain, aliased);
        Assert.True(result.Ok);
        var (edits, refusal) = RenameAt(result, plain, plainText.IndexOf("f()", StringComparison.Ordinal), "h");

        Assert.Null(refusal);
        Assert.NotNull(edits);
        var applied = Applied(result, edits, "h");

        Assert.Equal("pub fn h(): int { return 1; }\n", applied["util.lyr"]);
        Assert.Equal("import app.util { h };\n\nfn plain(): int { return h(); }\n", applied["plain.lyr"]);
        Assert.Equal("import app.util { h as g };\n\nfn aliased(): int { return g(); }\n", applied["aliased.lyr"]);
        AssertStillCompiles(applied, app, util, plain, aliased);
    }

    private const string AliasApp = "import app.util { f as g };\n\nfn main(): int { return g() + g(); }\n";

    private static (RenameRange? Range, string? Refusal) PrepareAt(CompileResult result, string path, int offset)
    {
        Assert.NotNull(result.Model);
        var file = DiagnosticMapper.FindFile(result.Sources, path);
        Assert.True(file.IsValid);
        return RenameProvider.Prepare(result.Model, RootOf(result.Model, file), file, offset, projectWide: true);
    }

    [Fact]
    public void Renaming_from_a_use_of_an_alias_renames_the_alias_and_its_uses_only()
    {
        var util = Write("util.lyr", AliasUtil);
        var app = Write("app.lyr", AliasApp);

        var result = Check(app, util);
        Assert.True(result.Ok);
        var (edits, refusal) = RenameAt(result, app, AliasApp.IndexOf("g()", StringComparison.Ordinal), "k");

        Assert.Null(refusal);
        Assert.NotNull(edits);
        var applied = Applied(result, edits, "k");

        // The declaration's file is not touched, and the leaf stays what it imports.
        Assert.Equal(["app.lyr"], applied.Keys);
        Assert.Equal("import app.util { f as k };\n\nfn main(): int { return k() + k(); }\n", applied["app.lyr"]);
        AssertStillCompiles(applied, app, util);
    }

    [Fact]
    public void Renaming_from_the_alias_in_the_import_clause_renames_the_alias_and_its_uses()
    {
        var util = Write("util.lyr", AliasUtil);
        var app = Write("app.lyr", AliasApp);

        var result = Check(app, util);
        Assert.True(result.Ok);
        var (edits, refusal) = RenameAt(result, app, AliasApp.IndexOf("as g", StringComparison.Ordinal) + 3, "k");

        Assert.Null(refusal);
        Assert.NotNull(edits);
        var applied = Applied(result, edits, "k");

        Assert.Equal(["app.lyr"], applied.Keys);
        Assert.Equal("import app.util { f as k };\n\nfn main(): int { return k() + k(); }\n", applied["app.lyr"]);
        AssertStillCompiles(applied, app, util);
    }

    [Fact]
    public void Prepare_on_an_alias_answers_the_alias_token_from_a_use_and_from_the_clause()
    {
        var util = Write("util.lyr", AliasUtil);
        var app = Write("app.lyr", AliasApp);

        var result = Check(app, util);
        Assert.True(result.Ok);
        var clauseAlias = AliasApp.IndexOf("as g", StringComparison.Ordinal) + 3;

        foreach (var offset in new[] { AliasApp.IndexOf("g()", StringComparison.Ordinal), clauseAlias })
        {
            var (range, refusal) = PrepareAt(result, app, offset);
            Assert.Null(refusal);
            Assert.NotNull(range);
            Assert.Equal("g", range.Placeholder);
            Assert.Equal("g", result.Sources.GetText(range.Span.File)[range.Span.Start..range.Span.End]);
        }

        // From the clause the token under the cursor is the one in the clause, not a use.
        Assert.Equal(clauseAlias, PrepareAt(result, app, clauseAlias).Range!.Span.Start);
    }

    [Fact]
    public void Renaming_an_alias_in_one_file_leaves_the_other_importer_of_the_same_declaration_alone()
    {
        var util = Write("util.lyr", AliasUtil);
        var app = Write("app.lyr", AliasApp);
        var otherText = "import app.util { f as g };\n\nfn other(): int { return g(); }\n";
        var other = Write("other.lyr", otherText);

        var result = Check(app, util, other);
        Assert.True(result.Ok);
        var (edits, refusal) = RenameAt(result, app, AliasApp.IndexOf("g()", StringComparison.Ordinal), "k");

        Assert.Null(refusal);
        Assert.NotNull(edits);
        var applied = Applied(result, edits, "k");

        Assert.Equal(["app.lyr"], applied.Keys);
        Assert.Equal("import app.util { f as k };\n\nfn main(): int { return k() + k(); }\n", applied["app.lyr"]);
        AssertStillCompiles(applied, app, util, other);
    }

    [Fact]
    public void Renaming_from_the_leaf_in_the_import_clause_renames_the_function_not_the_alias()
    {
        // The clause's leaf is the declaration's name, not the alias: renaming from there renames
        // the function, in its module and in the clause, and leaves the alias and its uses alone.
        var util = Write("util.lyr", AliasUtil);
        var app = Write("app.lyr", AliasApp);

        var result = Check(app, util);
        Assert.True(result.Ok);
        var (edits, refusal) = RenameAt(result, app, AliasApp.IndexOf("f as", StringComparison.Ordinal), "h");

        Assert.Null(refusal);
        Assert.NotNull(edits);
        var applied = Applied(result, edits, "h");
        Assert.Contains("import app.util { h as g }", applied["app.lyr"]);
        Assert.Contains("fn h()", applied["util.lyr"]);
    }

    [Fact]
    public void Renaming_an_alias_to_the_imported_name_writes_the_plain_import()
    {
        var util = Write("util.lyr", AliasUtil);
        var app = Write("app.lyr", AliasApp);

        var result = Check(app, util);
        Assert.True(result.Ok);
        var (edits, refusal) = RenameAt(result, app, AliasApp.IndexOf("g()", StringComparison.Ordinal), "f");

        Assert.Null(refusal);
        Assert.NotNull(edits);
        var applied = Applied(result, edits, "f");

        Assert.Equal(["app.lyr"], applied.Keys);
        Assert.Equal("import app.util { f };\n\nfn main(): int { return f() + f(); }\n", applied["app.lyr"]);
        AssertStillCompiles(applied, app, util);
    }

    [Fact]
    public void Renaming_an_alias_onto_a_name_the_file_already_binds_is_left_to_the_compiler()
    {
        // No collision check stands in the rename, by design: the compile that follows names the
        // clash. The edits are produced and the program they make does not compile.
        var util = Write("util.lyr", AliasUtil);
        var appText = "import app.util { f as g };\n\nfn h(): int { return 2; }\n\nfn main(): int { return g() + h(); }\n";
        var app = Write("app.lyr", appText);

        var result = Check(app, util);
        Assert.True(result.Ok);
        var (edits, refusal) = RenameAt(result, app, appText.IndexOf("g()", StringComparison.Ordinal), "h");

        Assert.Null(refusal);
        Assert.NotNull(edits);
        var applied = Applied(result, edits, "h");
        Assert.Equal(
            "import app.util { f as h };\n\nfn h(): int { return 2; }\n\nfn main(): int { return h() + h(); }\n",
            applied["app.lyr"]);

        File.WriteAllText(app, applied["app.lyr"]);
        Assert.False(Check(app, util).Ok);
    }

    [Fact]
    public void Renaming_a_type_alias_renames_its_uses_in_type_and_expression_position()
    {
        var utilText = "pub struct P { x: int, }\n";
        var appText = "import app.util { P as Q };\n\nfn make(): Q { return Q { x = 1 }; }\n\nfn main(): int { return make().x; }\n";
        var util = Write("util.lyr", utilText);
        var app = Write("app.lyr", appText);

        var result = Check(app, util);
        Assert.True(result.Ok, string.Join("\n", result.Diagnostics.SortedSnapshot().Select(d => $"{d.Code}: {d.Message}")));
        var (edits, refusal) = RenameAt(result, app, appText.IndexOf("Q {", StringComparison.Ordinal), "R");

        Assert.Null(refusal);
        Assert.NotNull(edits);
        var applied = Applied(result, edits, "R");

        Assert.Equal(["app.lyr"], applied.Keys);
        Assert.Equal(
            "import app.util { P as R };\n\nfn make(): R { return R { x = 1 }; }\n\nfn main(): int { return make().x; }\n",
            applied["app.lyr"]);
        AssertStillCompiles(applied, app, util);
    }
}
