using Lyric.AST;
using Lyric.Compiler;
using Lyric.Core;
using Lyric.Lsp.Analysis;
using Lyric.Lsp.Documents;

namespace Lyric.Tests.Lsp;

/// <summary>
/// The forms a rename used to refuse or get wrong: the fields of struct variants and of patterns,
/// the variant and field names written without their type, the locals a pattern binds, and a
/// struct written through an import alias.
///
/// <para>Every case applies the edits and compiles the whole package again. A rename either
/// rewrites every place correctly or says why it will not; a program that stops compiling after
/// one is the failure this file exists to catch.</para>
/// </summary>
public sealed class RenameGapTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(),
        "lyric-lsp-renamegap-" + Guid.NewGuid().ToString("N")[..8]);

    private readonly Dictionary<string, string> _texts = new();

    public RenameGapTests()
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
        _texts[name] = text;
        return path;
    }

    private string PathOf(string name) => Path.Combine(_dir, "src", name);

    private CompileResult Check()
    {
        var paths = _texts.Keys.OrderBy(n => n, StringComparer.Ordinal).Select(PathOf).ToArray();
        var unit = PackageUnit.Find(paths[0], out var refused) ?? throw new InvalidOperationException(refused?.Text);
        return SourceCompiler.CheckProject(
            paths.Select(p => ScriptSource.FromDisk(p, unit.ModuleOf(p)!)).ToArray(), unit.Options);
    }

    private static string Messages(CompileResult result) =>
        string.Join("\n", result.Diagnostics.SortedSnapshot().Select(d => $"{d.Code}: {d.Message}"));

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
        CompileResult result, string path, int offset, string newName)
    {
        Assert.NotNull(result.Model);
        var file = DiagnosticMapper.FindFile(result.Sources, path);
        Assert.True(file.IsValid);
        return RenameProvider.Rename(result.Model, RootOf(result.Model, file), file, offset, newName, projectWide: true);
    }

    private static Dictionary<string, string> Applied(CompileResult result, IEnumerable<ReferenceSite> edits, string newName)
    {
        var texts = new Dictionary<string, string>();
        foreach (var group in edits.GroupBy(e => e.File))
        {
            var text = result.Sources.GetText(group.Key);
            foreach (var e in group.OrderByDescending(e => e.Span.Start))
            {
                // Every edit stands on the old name, or on a form that is written out around it.
                text = text[..e.Span.Start] + (e.Text ?? newName) + text[e.Span.End..];
            }

            texts[Path.GetFileName(result.Sources.GetPath(group.Key))] = text;
        }

        return texts;
    }

    /// <summary>
    /// Renames at the first place <paramref name="needle"/> stands in <paramref name="file"/>,
    /// <paramref name="delta"/> characters in, checks that the package compiled before and compiles
    /// after, and answers the files as they read after the edits.
    /// </summary>
    private Dictionary<string, string> Go(string file, string needle, int delta, string newName)
    {
        var before = Check();
        Assert.True(before.Ok, "the program under test must compile first:\n" + Messages(before));

        var text = _texts[file];
        var at = text.IndexOf(needle, StringComparison.Ordinal);
        Assert.True(at >= 0, $"'{needle}' is not in {file}");

        var (edits, refusal) = RenameAt(before, PathOf(file), at + delta, newName);
        Assert.True(refusal is null, "refused: " + refusal);
        Assert.NotNull(edits);

        var applied = Applied(before, edits, newName);
        foreach (var (name, changed) in applied)
        {
            File.WriteAllText(PathOf(name), changed);
            _texts[name] = changed;
        }

        var after = Check();
        Assert.True(after.Ok, "the renamed package no longer compiles:\n" + Messages(after)
            + "\n--- " + string.Join("\n--- ", _texts.Select(t => t.Key + "\n" + t.Value)));
        return _texts.ToDictionary(t => t.Key, t => t.Value);
    }

    private string? Refused(string file, string needle, int delta, string newName)
    {
        var before = Check();
        Assert.True(before.Ok, Messages(before));
        var at = _texts[file].IndexOf(needle, StringComparison.Ordinal);
        Assert.True(at >= 0);
        var (edits, refusal) = RenameAt(before, PathOf(file), at + delta, newName);
        Assert.Null(edits);
        return refusal;
    }

    // ------------------------------------------------------------------ fields of struct variants

    private const string ShapeFile =
        "pub enum Shape {\n"
        + "    Rect { w: int, h: int },\n"
        + "    Empty;\n\n"
        + "    pub fn area(): int {\n"
        + "        return match (this) {\n"
        + "            Rect { w, h } => w * h,\n"
        + "            .Empty => 0,\n"
        + "        };\n"
        + "    }\n"
        + "}\n";

    private const string ShapeUser =
        "import app.shape { Shape };\n\n"
        + "fn build(): int {\n"
        + "    let a = Shape.Rect { w = 1, h = 2 };\n"
        + "    let w = 3;\n"
        + "    let h = 4;\n"
        + "    let b = Shape.Rect { w, h };\n"
        + "    let c: Shape = .Rect { w = 5, h = 6 };\n"
        + "    return a.area() + b.area() + c.area();\n"
        + "}\n\n"
        + "fn read(s: Shape): int {\n"
        + "    return match (s) {\n"
        + "        .Rect { w = x, h = y } => x + y,\n"
        + "        .Empty => 0,\n"
        + "    };\n"
        + "}\n\n"
        + "fn readShort(s: Shape): int {\n"
        + "    return match (s) {\n"
        + "        Shape.Rect { w, h } => w + h,\n"
        + "        Shape.Empty => 0,\n"
        + "    };\n"
        + "}\n\n"
        + "fn main(): int { return build() + read(.Empty) + readShort(.Empty); }\n";

    private void WriteShapes()
    {
        Write("shape.lyr", ShapeFile);
        Write("app.lyr", ShapeUser);
    }

    private static void AssertWidth(Dictionary<string, string> files)
    {
        var shape = files["shape.lyr"];
        var app = files["app.lyr"];

        Assert.Contains("Rect { width: int, h: int }", shape);
        Assert.Contains("Rect { width = w, h } => w * h", shape);
        Assert.Contains("Shape.Rect { width = 1, h = 2 }", app);
        Assert.Contains("Shape.Rect { width = w, h }", app);
        Assert.Contains(".Rect { width = 5, h = 6 }", app);
        Assert.Contains(".Rect { width = x, h = y } => x + y", app);
        Assert.Contains("Shape.Rect { width = w, h } => w + h", app);
    }

    [Fact]
    public void A_field_of_a_struct_variant_renames_from_its_declaration()
    {
        WriteShapes();
        var files = Go("shape.lyr", "w: int", 0, "width");
        AssertWidth(files);
    }

    [Fact]
    public void A_field_of_a_struct_variant_renames_from_an_initializer()
    {
        WriteShapes();
        var files = Go("app.lyr", "w = 1", 0, "width");
        AssertWidth(files);
    }

    [Fact]
    public void A_field_of_a_struct_variant_renames_from_a_pattern_that_names_it()
    {
        WriteShapes();
        var files = Go("app.lyr", "w = x", 0, "width");
        AssertWidth(files);
    }

    [Fact]
    public void A_local_a_variant_pattern_binds_by_shorthand_renames_apart_from_the_field()
    {
        WriteShapes();
        var files = Go("shape.lyr", "w, h } =>", 0, "width");

        Assert.Contains("Rect { w = width, h } => width * h", files["shape.lyr"]);
        Assert.Contains("Rect { w: int, h: int }", files["shape.lyr"]);
    }

    [Fact]
    public void Preparing_a_rename_on_a_variant_field_answers_the_name()
    {
        WriteShapes();
        var result = Check();
        var file = DiagnosticMapper.FindFile(result.Sources, PathOf("shape.lyr"));
        var offset = ShapeFile.IndexOf("w: int", StringComparison.Ordinal);

        var (range, refusal) = RenameProvider.Prepare(result.Model!, RootOf(result.Model!, file), file, offset, projectWide: true);

        Assert.Null(refusal);
        Assert.Equal("w", range!.Placeholder);
        Assert.Equal(offset, range.Span.Start);
    }

    // ------------------------------------------------------------------ fields a pattern reads

    private const string PointUse =
        "pub struct Point { pub x: int, pub y: int, }\n\n"
        + "fn sum(p: Point): int {\n"
        + "    let Point { x, y } = p;\n"
        + "    return x + y;\n"
        + "}\n\n"
        + "fn diff(p: Point): int {\n"
        + "    let Point { x = a, y = b } = p;\n"
        + "    return a - b;\n"
        + "}\n\n"
        + "fn pick(p: Point): int {\n"
        + "    return match (p) {\n"
        + "        Point { x = 0, y } => y,\n"
        + "        Point { x, y = 0 } => x,\n"
        + "        _ => 7,\n"
        + "    };\n"
        + "}\n\n"
        + "fn main(): int { let p = Point { x = 1, y = 2 }; return sum(p) + diff(p) + pick(p); }\n";

    [Fact]
    public void A_field_a_pattern_reads_is_renamed_in_the_pattern()
    {
        Write("app.lyr", PointUse);
        var files = Go("app.lyr", "x: int", 0, "px");
        var app = files["app.lyr"];

        Assert.Contains("let Point { px = x, y } = p;", app);
        Assert.Contains("let Point { px = a, y = b } = p;", app);
        Assert.Contains("Point { px = 0, y } => y", app);
        Assert.Contains("Point { px = x, y = 0 } => x", app);
        Assert.Contains("Point { px = 1, y = 2 }", app);
    }

    [Fact]
    public void A_field_a_pattern_reads_is_renamed_from_the_pattern()
    {
        Write("app.lyr", PointUse);
        var files = Go("app.lyr", "x = a", 0, "px");
        Assert.Contains("let Point { px = a, y = b } = p;", files["app.lyr"]);
        Assert.Contains("pub struct Point { pub px: int", files["app.lyr"]);
    }

    [Fact]
    public void A_struct_renames_with_the_patterns_that_destructure_it()
    {
        Write("app.lyr", PointUse);
        var files = Go("app.lyr", "Point {", 0, "Pt");
        var app = files["app.lyr"];

        Assert.Contains("let Pt { x, y } = p;", app);
        Assert.Contains("Pt { x = 0, y } => y", app);
    }

    // ------------------------------------------------------------------ locals a pattern binds

    [Fact]
    public void A_local_bound_by_a_tuple_pattern_renames()
    {
        Write("app.lyr", "fn main(): int {\n    let (a, b) = (1, 2);\n    return a + b;\n}\n");
        var files = Go("app.lyr", "(a, b)", 1, "first");
        Assert.Contains("let (first, b) = (1, 2);", files["app.lyr"]);
        Assert.Contains("return first + b;", files["app.lyr"]);
    }

    [Fact]
    public void A_local_bound_in_a_variant_pattern_renames_from_a_use()
    {
        Write("app.lyr",
            "enum Opt { Some(int), None }\n\n"
            + "fn main(): int {\n"
            + "    let o = Opt.Some(2);\n"
            + "    return match (o) {\n"
            + "        .Some(v) => v + 1,\n"
            + "        .None => 0,\n"
            + "    };\n"
            + "}\n");
        var files = Go("app.lyr", "v + 1", 0, "n");
        Assert.Contains(".Some(n) => n + 1", files["app.lyr"]);
    }

    [Fact]
    public void A_local_bound_by_an_if_let_renames()
    {
        Write("app.lyr",
            "fn find(n: int): ?int { return n; }\n\n"
            + "fn main(): int {\n"
            + "    if (let v = find(21)) {\n"
            + "        return v;\n"
            + "    }\n"
            + "    return 0;\n"
            + "}\n");
        var files = Go("app.lyr", "let v", 4, "found");
        Assert.Contains("if (let found = find(21))", files["app.lyr"]);
        Assert.Contains("return found;", files["app.lyr"]);
    }

    [Fact]
    public void A_local_bound_by_a_struct_pattern_shorthand_renames_apart_from_the_field()
    {
        Write("app.lyr", PointUse);
        var files = Go("app.lyr", "x, y } = p", 0, "left");
        Assert.Contains("let Point { x = left, y } = p;", files["app.lyr"]);
        Assert.Contains("return left + y;", files["app.lyr"]);
        Assert.Contains("pub struct Point { pub x: int", files["app.lyr"]);
    }

    [Fact]
    public void A_local_bound_in_every_alternative_of_an_or_pattern_renames_in_all_of_them()
    {
        Write("app.lyr",
            "enum E { A(int), B(int), C }\n\n"
            + "fn main(): int {\n"
            + "    let e = E.B(4);\n"
            + "    return match (e) {\n"
            + "        .A(x) | .B(x) => x * 2,\n"
            + "        .C => 0,\n"
            + "    };\n"
            + "}\n");
        var files = Go("app.lyr", "x * 2", 0, "k");
        Assert.Contains(".A(k) | .B(k) => k * 2", files["app.lyr"]);
    }

    // ------------------------------------------------------------------ variants without their enum

    private const string ColorFile =
        "pub enum Color { Red, Green, Num(int) }\n\n"
        + "pub fn name(c: Color): int {\n"
        + "    return match (c) {\n"
        + "        .Red => 1,\n"
        + "        Color.Green => 2,\n"
        + "        Color.Num(n) => n,\n"
        + "    };\n"
        + "}\n";

    private const string ColorUse =
        "import app.color { Color, name };\n\n"
        + "fn pick(): Color { return .Red; }\n\n"
        + "fn other(): Color { return Color.Red; }\n\n"
        + "fn test(c: Color): int {\n"
        + "    return match (c) {\n"
        + "        .Red => 10,\n"
        + "        Color.Green => 11,\n"
        + "        .Num(k) => k,\n"
        + "    };\n"
        + "}\n\n"
        + "fn main(): int { return name(pick()) + name(other()) + test(.Green); }\n";

    [Fact]
    public void A_variant_renames_with_its_shorthand_and_its_patterns()
    {
        Write("color.lyr", ColorFile);
        Write("app.lyr", ColorUse);
        var files = Go("color.lyr", "Red, Green", 0, "Crimson");

        Assert.Contains("{ Crimson, Green, Num(int) }", files["color.lyr"]);
        Assert.Contains(".Crimson => 1", files["color.lyr"]);
        Assert.Contains("return .Crimson;", files["app.lyr"]);
        Assert.Contains("Color.Crimson;", files["app.lyr"]);
        Assert.Contains(".Crimson => 10", files["app.lyr"]);
    }

    [Fact]
    public void A_variant_renames_from_its_shorthand_pattern()
    {
        Write("color.lyr", ColorFile);
        Write("app.lyr", ColorUse);
        var files = Go("app.lyr", ".Red => 10", 1, "Crimson");
        Assert.Contains("{ Crimson, Green, Num(int) }", files["color.lyr"]);
    }

    [Fact]
    public void An_enum_renames_with_the_qualifiers_of_its_patterns()
    {
        Write("color.lyr", ColorFile);
        Write("app.lyr", ColorUse);
        var files = Go("color.lyr", "Color {", 0, "Hue");

        Assert.Contains("pub enum Hue {", files["color.lyr"]);
        Assert.Contains("Hue.Green => 2", files["color.lyr"]);
        Assert.Contains("Hue.Num(n) => n", files["color.lyr"]);
        Assert.Contains("Hue.Green => 11", files["app.lyr"]);
        Assert.Contains("import app.color { Hue, name };", files["app.lyr"]);
    }

    [Fact]
    public void A_payload_variant_renames_through_its_tuple_pattern()
    {
        Write("color.lyr", ColorFile);
        Write("app.lyr", ColorUse);
        var files = Go("color.lyr", "Num(int)", 0, "Number");
        Assert.Contains("Color.Number(n) => n", files["color.lyr"]);
        Assert.Contains(".Number(k) => k", files["app.lyr"]);
    }

    // ------------------------------------------------------------------ with

    [Fact]
    public void A_field_renames_with_the_with_expressions_that_write_it()
    {
        Write("app.lyr",
            "struct P { x: int, y: int, }\n\n"
            + "fn main(): int {\n"
            + "    let p = P { x = 1, y = 2 };\n"
            + "    let q = p with { x = 3 };\n"
            + "    let r = q with { y = 4, x = 5 };\n"
            + "    return r.x + q.y;\n"
            + "}\n");
        var files = Go("app.lyr", "x: int", 0, "px");
        Assert.Contains("p with { px = 3 }", files["app.lyr"]);
        Assert.Contains("q with { y = 4, px = 5 }", files["app.lyr"]);
        Assert.Contains("r.px", files["app.lyr"]);
    }

    // ------------------------------------------------------------------ a struct through an alias

    private const string ShapesP = "pub struct P { pub x: int, }\n";

    [Fact]
    public void A_struct_renames_when_an_importer_writes_a_literal_through_an_alias()
    {
        Write("shapes.lyr", ShapesP);
        Write("app.lyr",
            "import app.shapes { P as Q };\n\n"
            + "fn main(): int {\n"
            + "    let v = Q { x = 1 };\n"
            + "    return v.x;\n"
            + "}\n");
        var files = Go("shapes.lyr", "P {", 0, "R");

        Assert.Contains("import app.shapes { R as Q };", files["app.lyr"]);
        Assert.Contains("let v = Q { x = 1 };", files["app.lyr"]);
        Assert.Contains("pub struct R {", files["shapes.lyr"]);
    }

    [Fact]
    public void A_struct_renames_beside_a_plain_importer_and_an_aliased_one()
    {
        Write("shapes.lyr", ShapesP);
        Write("aliased.lyr",
            "import app.shapes { P as Q };\n\n"
            + "pub fn one(): int { let v: Q = Q { x = 1 }; return match (v) { Q { x } => x, _ => 0 }; }\n");
        Write("plain.lyr",
            "import app.shapes { P };\n\n"
            + "pub fn two(): int { let v = P { x = 2 }; return v.x; }\n");
        Write("app.lyr",
            "import app.aliased { one };\nimport app.plain { two };\n\n"
            + "fn main(): int { return one() + two(); }\n");
        var files = Go("shapes.lyr", "P {", 0, "R");

        Assert.Contains("import app.shapes { R as Q };", files["aliased.lyr"]);
        Assert.Contains("let v: Q = Q { x = 1 }; return match (v) { Q { x } => x, _ => 0 };", files["aliased.lyr"]);
        Assert.Contains("let v = R { x = 2 };", files["plain.lyr"]);
    }

    [Fact]
    public void An_alias_renames_with_the_literals_written_through_it()
    {
        Write("shapes.lyr", ShapesP);
        Write("app.lyr",
            "import app.shapes { P as Q };\n\n"
            + "fn main(): int {\n"
            + "    let v: Q = Q { x = 1 };\n"
            + "    return v.x;\n"
            + "}\n");
        var files = Go("app.lyr", "as Q", 3, "S");

        Assert.Contains("import app.shapes { P as S };", files["app.lyr"]);
        Assert.Contains("let v: S = S { x = 1 };", files["app.lyr"]);
        Assert.Contains("pub struct P {", files["shapes.lyr"]);
    }

    [Fact]
    public void An_alias_renames_from_a_literal_written_through_it()
    {
        Write("shapes.lyr", ShapesP);
        Write("app.lyr",
            "import app.shapes { P as Q };\n\n"
            + "fn main(): int {\n"
            + "    let v = Q { x = 1 };\n"
            + "    return v.x;\n"
            + "}\n");
        var files = Go("app.lyr", "Q { x", 0, "S");

        Assert.Contains("import app.shapes { P as S };", files["app.lyr"]);
        Assert.Contains("let v = S { x = 1 };", files["app.lyr"]);
        Assert.Contains("pub struct P {", files["shapes.lyr"]);
    }

    [Fact]
    public void A_struct_renames_when_a_block_imports_it_under_an_alias()
    {
        Write("shapes.lyr", ShapesP);
        Write("app.lyr",
            "fn main(): int {\n"
            + "    import app.shapes { P as Q };\n"
            + "    let v = Q { x = 1 };\n"
            + "    return v.x;\n"
            + "}\n");
        var files = Go("shapes.lyr", "P {", 0, "R");

        Assert.Contains("import app.shapes { R as Q };", files["app.lyr"]);
        Assert.Contains("let v = Q { x = 1 };", files["app.lyr"]);
    }

    [Fact]
    public void An_alias_a_block_imports_renames_with_the_literals_in_that_block_only()
    {
        Write("shapes.lyr", ShapesP);
        Write("app.lyr",
            "fn first(): int {\n"
            + "    import app.shapes { P as Q };\n"
            + "    let v = Q { x = 1 };\n"
            + "    return v.x;\n"
            + "}\n\n"
            + "fn second(): int {\n"
            + "    import app.shapes { P as Q };\n"
            + "    let v = Q { x = 2 };\n"
            + "    return v.x;\n"
            + "}\n\n"
            + "fn main(): int { return first() + second(); }\n");
        var files = Go("app.lyr", "as Q", 3, "S");
        var app = files["app.lyr"];

        Assert.Contains("import app.shapes { P as S };\n    let v = S { x = 1 };", app);
        Assert.Contains("import app.shapes { P as Q };\n    let v = Q { x = 2 };", app);
    }

    // ------------------------------------------------------------------ what stays refused

    private const string Greeting =
        "interface Greeter {\n    fn hi(): int;\n}\n\n"
        + "struct Person :: Greeter {\n    fn hi(): int { return 1; }\n    fn bye(): int { return 2; }\n}\n\n"
        + "fn main(): int { let p = Person {}; return p.hi() + p.bye(); }\n";

    [Fact]
    public void An_interface_method_is_refused_with_the_reason_that_implementations_would_be_left_behind()
    {
        Write("app.lyr", Greeting);

        var refusal = Refused("app.lyr", "hi(): int;", 0, "hello");

        Assert.Contains("method of the interface 'Greeter'", refusal);
    }

    [Fact]
    public void A_method_that_implements_an_interface_is_refused_with_the_reason()
    {
        Write("app.lyr", Greeting);

        var refusal = Refused("app.lyr", "hi(): int { return", 0, "hello");

        Assert.Contains("implements a method of an interface", refusal);
    }

    [Fact]
    public void A_method_that_no_interface_declares_renames_though_its_type_conforms()
    {
        Write("app.lyr", Greeting);

        var files = Go("app.lyr", "bye(): int", 0, "leave");
        Assert.Contains("p.leave()", files["app.lyr"]);
    }
}
