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

    private const string Family =
        "interface Greeter {\n    fn hi(): int;\n    fn twice(): int { return this.hi() + this.hi(); }\n}\n\n"
        + "struct Person :: Greeter {\n    fn hi(): int { return 1; }\n}\n\n"
        + "class Robot :: Greeter {\n    fn hi(): int { return 2; }\n}\n\n"
        + "enum Mood :: Greeter {\n    Up, Down;\n\n    fn hi(): int { return 3; }\n}\n\n"
        + "struct Cat { n: int, }\n\n"
        + "extend Cat :: Greeter {\n    fn hi(): int { return 4; }\n}\n\n"
        + "fn through(g: Greeter): int { return g.hi() + g.twice(); }\n"
        + "fn bound<T :: Greeter>(g: T): int { return g.hi(); }\n\n"
        + "fn main(): int {\n    let p = Person {};\n    let c = Cat { n = 1 };\n"
        + "    return p.hi() + Robot {}.hi() + Mood.Up.hi() + c.hi() + through(p) + bound(c);\n}\n";

    private static void AssertGreeted(string text)
    {
        Assert.DoesNotContain("hi(", text);
        Assert.Contains("fn hello(): int;", text);
        Assert.Contains("this.hello() + this.hello()", text);
        Assert.Contains("g.hello() + g.twice()", text);
        Assert.Contains("p.hello() + Robot {}.hello() + Mood.Up.hello() + c.hello()", text);
    }

    [Fact]
    public void An_interface_method_renames_with_every_implementation_and_call()
    {
        Write("app.lyr", Family);

        var files = Go("app.lyr", "hi(): int;", 0, "hello");

        AssertGreeted(files["app.lyr"]);
    }

    [Fact]
    public void A_method_that_implements_an_interface_renames_with_the_interface_and_the_others()
    {
        Write("app.lyr", Family);

        var files = Go("app.lyr", "hi(): int { return 2; }", 0, "hello");

        AssertGreeted(files["app.lyr"]);
    }

    [Fact]
    public void An_implementation_in_another_file_renames_too()
    {
        Write("greeter.lyr", "pub interface Greeter {\n    fn hi(): int;\n}\n");
        Write("person.lyr", "import app.greeter { Greeter };\n\npub struct Person :: Greeter {\n    pub fn hi(): int { return 1; }\n}\n");
        Write("main.lyr", "import app.greeter { Greeter };\nimport app.person { Person };\n\n"
            + "fn main(): int { let g: Greeter = Person {}; return g.hi() + Person {}.hi(); }\n");

        var files = Go("greeter.lyr", "hi()", 0, "hello");

        Assert.Contains("fn hello(): int;", files["greeter.lyr"]);
        Assert.Contains("pub fn hello(): int { return 1; }", files["person.lyr"]);
        Assert.Contains("g.hello() + Person {}.hello()", files["main.lyr"]);
    }

    [Fact]
    public void A_method_of_an_interface_is_refused_a_name_one_implementation_already_has_and_nothing_changes()
    {
        Write("app.lyr", Greeting.Replace("fn bye(): int { return 2; }", "fn hello(): int { return 2; }")
            .Replace("p.bye()", "p.hello()"));

        var refusal = Refused("app.lyr", "hi(): int;", 0, "hello");

        Assert.Contains("'hello' is already declared", refusal);
    }

    [Fact]
    public void A_method_that_implements_a_library_interface_is_refused_with_the_reason()
    {
        Write("app.lyr", "struct P :: Display {\n    fn show(): string { return \"p\"; }\n}\n\nfn main(): int { return P {}.show().length(); }\n");

        var refusal = Refused("app.lyr", "show(): string {", 0, "display");

        Assert.Contains("outside this package", refusal);
    }

    private const string Blanket =
        "interface Shout {\n    fn shout(): string;\n}\n\n"
        + "extend<T :: Display> T :: Shout {\n    fn shout(): string { return this.show(); }\n}\n\n"
        + "fn main(): int { return 3.shout().length(); }\n";

    [Fact]
    public void The_method_of_an_interface_is_refused_where_an_extend_block_for_any_type_implements_it()
    {
        Write("app.lyr", Blanket);

        var refusal = Refused("app.lyr", "shout(): string;", 0, "yell");

        Assert.Contains("extend", refusal);
    }

    [Fact]
    public void The_implementation_in_an_extend_block_for_any_type_is_refused_too()
    {
        Write("app.lyr", Blanket);

        var refusal = Refused("app.lyr", "shout(): string {", 0, "yell");

        Assert.Contains("extend", refusal);
    }

    [Fact]
    public void A_method_that_no_interface_declares_renames_though_its_type_conforms()
    {
        Write("app.lyr", Greeting);

        var files = Go("app.lyr", "bye(): int", 0, "leave");
        Assert.Contains("p.leave()", files["app.lyr"]);
    }

    // ------------------------------------------------------------------ the enum before a variant

    private const string FormFile =
        "pub enum Shape { Rect { w: int, h: int }, Dot, Circle(int), }\n";

    private const string FormUse =
        "import app.shapes;\nimport app.shapes { Shape };\nimport app.shapes { Shape as S };\n\n"
        + "fn a(): Shape { let w = 1; return Shape.Rect { w, h = 2 }; }\n"
        + "fn b(): Shape { return shapes.Shape.Rect { w = 1, h = 2 }; }\n"
        + "fn c(): Shape { return S.Rect { w = 1, h = 2 }; }\n"
        + "fn d(): Shape { return Shape.Dot; }\n"
        + "fn e(): Shape { return Shape.Circle(1); }\n"
        + "fn f(): Shape { return shapes.Shape.Dot; }\n"
        + "fn g(s: Shape): int {\n"
        + "    return match (s) {\n"
        + "        Shape.Rect { w, h } => w + h,\n"
        + "        shapes.Shape.Circle(r) => r,\n"
        + "        S.Dot => 0,\n"
        + "    };\n"
        + "}\n\n"
        + "fn main(): int { let _ = a(); let _ = b(); let _ = c(); let _ = d(); let _ = e(); let _ = f(); return g(.Dot); }\n";

    private void WriteForms()
    {
        Write("shapes.lyr", FormFile);
        Write("main.lyr", FormUse);
    }

    [Fact]
    public void An_enum_renames_with_the_qualifier_of_every_variant_form_written_with_it()
    {
        WriteForms();
        var files = Go("shapes.lyr", "Shape {", 0, "Form");
        var main = files["main.lyr"];

        Assert.Contains("import app.shapes { Form };", main);
        Assert.Contains("import app.shapes { Form as S };", main);
        Assert.Contains("return Form.Rect { w, h = 2 };", main);
        Assert.Contains("return shapes.Form.Rect { w = 1, h = 2 };", main);
        Assert.Contains("return S.Rect { w = 1, h = 2 };", main); // through the alias: stays
        Assert.Contains("return Form.Dot;", main);
        Assert.Contains("return Form.Circle(1);", main);
        Assert.Contains("return shapes.Form.Dot;", main);
        Assert.Contains("Form.Rect { w, h } => w + h", main);
        Assert.Contains("shapes.Form.Circle(r) => r", main);
        Assert.Contains("S.Dot => 0", main);
    }

    [Fact]
    public void An_alias_of_an_enum_renames_with_the_qualifiers_written_through_it()
    {
        WriteForms();
        var files = Go("main.lyr", "as S }", 3, "T");
        var main = files["main.lyr"];

        Assert.Contains("import app.shapes { Shape as T };", main);
        Assert.Contains("return T.Rect { w = 1, h = 2 };", main);
        Assert.Contains("T.Dot => 0", main);
        Assert.Contains("return Shape.Rect { w, h = 2 };", main);
    }

    [Fact]
    public void An_alias_of_an_enum_renames_from_the_qualifier_that_uses_it()
    {
        WriteForms();
        var files = Go("main.lyr", "S.Rect {", 0, "T");
        Assert.Contains("import app.shapes { Shape as T };", files["main.lyr"]);
        Assert.Contains("return T.Rect { w = 1, h = 2 };", files["main.lyr"]);
    }

    [Fact]
    public void The_cursor_on_the_enum_of_a_variant_initializer_renames_the_enum_not_the_variant()
    {
        WriteForms();
        var files = Go("main.lyr", "Shape.Rect { w, h = 2 }", 2, "Form");

        Assert.Contains("pub enum Form {", files["shapes.lyr"]);
        Assert.Contains("Rect { w: int, h: int }", files["shapes.lyr"]);
        Assert.Contains("return Form.Rect { w, h = 2 };", files["main.lyr"]);
    }

    [Fact]
    public void The_cursor_on_the_variant_of_a_variant_initializer_renames_the_variant_not_the_enum()
    {
        WriteForms();
        var files = Go("main.lyr", "Shape.Rect { w, h = 2 }", 8, "Box");

        Assert.Contains("pub enum Shape { Box {", files["shapes.lyr"]);
        Assert.Contains("return Shape.Box { w, h = 2 };", files["main.lyr"]);
        Assert.Contains("shapes.Shape.Box { w = 1", files["main.lyr"]);
    }

    /// <summary>Each name of <c>Shape.Rect { … }</c> answers for itself, in every query.</summary>
    [Fact]
    public void Each_name_of_a_variant_initializer_answers_for_itself()
    {
        WriteForms();
        var result = Check();
        Assert.True(result.Ok, Messages(result));
        var model = result.Model!;
        var main = DiagnosticMapper.FindFile(result.Sources, PathOf("main.lyr"));
        var shapes = DiagnosticMapper.FindFile(result.Sources, PathOf("shapes.lyr"));
        var root = RootOf(model, main);
        var at = FormUse.IndexOf("Shape.Rect { w, h = 2 }", StringComparison.Ordinal);
        var onEnum = at + 2;
        var onVariant = at + 8;

        // prepareRename answers the name under the cursor
        var (enumRange, _) = RenameProvider.Prepare(model, root, main, onEnum, projectWide: true);
        var (variantRange, _) = RenameProvider.Prepare(model, root, main, onVariant, projectWide: true);
        Assert.Equal("Shape", enumRange!.Placeholder);
        Assert.Equal(at, enumRange.Span.Start);
        Assert.Equal("Rect", variantRange!.Placeholder);
        Assert.Equal(at + 6, variantRange.Span.Start);

        // definition: the enum's name, and the variant's
        var enumAt = FormFile.IndexOf("Shape", StringComparison.Ordinal);
        var variantAt = FormFile.IndexOf("Rect", StringComparison.Ordinal);
        Assert.Equal(enumAt, DefinitionProvider.At(model, root, main, onEnum)!.NameSpan.Start);
        Assert.Equal(variantAt, DefinitionProvider.At(model, root, main, onVariant)!.NameSpan.Start);

        // hover
        var enumHover = HoverProvider.At(model, root, main, onEnum)!;
        var variantHover = HoverProvider.At(model, root, main, onVariant)!;
        Assert.Equal(at, enumHover.Span.Start);
        Assert.NotEqual(enumHover.Markdown, variantHover.Markdown);
        Assert.Contains("Shape", enumHover.Markdown);
        Assert.DoesNotContain("Rect", enumHover.Markdown);

        // references: the enum's include the qualifiers, the variant's do not
        var enumRefs = ReferenceProvider.At(model, root, main, onEnum, includeDeclaration: true)!;
        Assert.Contains(enumRefs, r => r.File == main && r.Span.Start == at);
        Assert.Contains(enumRefs, r => r.File == shapes && r.Span.Start == enumAt);
        var variantRefs = ReferenceProvider.At(model, root, main, onVariant, includeDeclaration: true)!;
        Assert.DoesNotContain(variantRefs, r => r.File == main && r.Span.Start == at);
        Assert.Contains(variantRefs, r => r.File == shapes && r.Span.Start == variantAt);
    }

    [Fact]
    public void A_module_name_before_the_enum_answers_nothing_to_rename()
    {
        WriteForms();
        var result = Check();
        var main = DiagnosticMapper.FindFile(result.Sources, PathOf("main.lyr"));
        var model = result.Model!;
        var onModule = FormUse.IndexOf("shapes.Shape.Rect", StringComparison.Ordinal) + 2;

        var (range, refusal) = RenameProvider.Prepare(model, RootOf(model, main), main, onModule, projectWide: true);

        Assert.Null(range);
        Assert.NotNull(refusal);
    }

    // ------------------------------------------------------------------ a name that is taken

    [Fact]
    public void A_field_is_refused_the_name_of_its_sibling()
    {
        Write("app.lyr", "pub struct Point { pub x: int, pub y: int, }\n\nfn main(): int { let p = Point { x, y = 2 }; return p.y; }\n"
            .Replace("{ x, y = 2 }", "{ x = 1, y = 2 }"));
        var refusal = Refused("app.lyr", "x: int", 0, "y");
        Assert.Contains("'y' is already declared", refusal);
    }

    [Fact]
    public void A_variant_field_is_refused_the_name_of_its_sibling()
    {
        WriteForms();
        var refusal = Refused("shapes.lyr", "w: int", 0, "h");
        Assert.Contains("'h' is already declared", refusal);
    }

    [Fact]
    public void A_variant_is_refused_the_name_of_its_sibling()
    {
        WriteForms();
        var refusal = Refused("shapes.lyr", "Rect {", 0, "Dot");
        Assert.Contains("'Dot' is already declared", refusal);
    }

    [Fact]
    public void A_function_is_refused_the_name_of_another_in_its_module()
    {
        Write("app.lyr", "fn one(): int { return 1; }\nfn two(): int { return 2; }\nfn main(): int { return one() + two(); }\n");
        Assert.Contains("'two' is already declared", Refused("app.lyr", "one()", 0, "two"));
    }

    [Fact]
    public void A_function_is_refused_a_name_an_importer_already_has()
    {
        Write("util.lyr", "pub fn value(): int { return 1; }\n");
        Write("app.lyr", "import app.util { value };\n\nfn amount(): int { return 2; }\n\nfn main(): int { return value() + amount(); }\n");
        Assert.Contains("'amount' is already declared", Refused("util.lyr", "value()", 0, "amount"));
    }

    [Fact]
    public void A_local_is_refused_the_name_of_another_local_of_its_block()
    {
        Write("app.lyr", "fn main(): int {\n    let q = 1;\n    let moved = 2;\n    return q + moved;\n}\n");
        Assert.Contains("'q' is already declared", Refused("app.lyr", "moved =", 0, "q"));
    }

    [Fact]
    public void A_local_is_refused_the_name_of_a_parameter_it_would_hide()
    {
        Write("app.lyr", "fn f(n: int): int {\n    let m = n + 1;\n    return m + n;\n}\n\nfn main(): int { return f(1); }\n");
        Assert.Contains("'n'", Refused("app.lyr", "m = n", 0, "n"));
    }

    [Fact]
    public void A_local_is_refused_the_name_of_a_function_it_would_hide()
    {
        Write("app.lyr", "fn helper(): int { return 1; }\n\nfn main(): int {\n    let a = 1;\n    return a + helper();\n}\n");
        Assert.Contains("'helper'", Refused("app.lyr", "a = 1", 0, "helper"));
    }

    [Fact]
    public void A_local_is_refused_the_name_of_a_pattern_binding_it_would_hide()
    {
        Write("app.lyr",
            "enum Opt { Some(int), None }\n\n"
            + "fn main(): int {\n"
            + "    let o = Opt.Some(2);\n"
            + "    return match (o) {\n"
            + "        .Some(v) => {\n"
            + "            let w = v + 1;\n"
            + "            w + v\n"
            + "        },\n"
            + "        .None => 0,\n"
            + "    };\n"
            + "}\n");
        Assert.Contains("'v'", Refused("app.lyr", "w = v", 0, "v"));
    }

    [Fact]
    public void A_function_is_refused_a_name_that_a_local_would_capture_at_a_call()
    {
        Write("app.lyr", "fn helper(): int { return 1; }\n\nfn g(): int {\n    let n = 1;\n    return n + helper();\n}\n\nfn main(): int { return g(); }\n");
        Assert.Contains("a local 'n'", Refused("app.lyr", "helper()", 0, "n"));
    }

    [Fact]
    public void A_name_that_means_nothing_else_where_it_stands_is_accepted()
    {
        // Two blocks that never see each other may both name a local 'k'; the parameter 'n' of
        // another function is no part of this one.
        Write("app.lyr",
            "fn f(n: int): int { return n; }\n\n"
            + "fn main(): int {\n"
            + "    var total = 0;\n"
            + "    if (true) { let a = 1; total = total + a; }\n"
            + "    if (true) { let k = 2; total = total + k; }\n"
            + "    return total + f(1);\n"
            + "}\n");
        var files = Go("app.lyr", "a = 1", 0, "k");
        Assert.Contains("let k = 1; total = total + k;", files["app.lyr"]);
    }

    // ------------------------------------------------------------------ a type alias in a pattern

    private const string AliasPatterns =
        "enum Color { Red, Green, Num(int) }\n"
        + "type C = Color;\n"
        + "struct P { x: int }\n"
        + "type Q = P;\n\n"
        + "fn name(c: C): int {\n"
        + "    return match (c) {\n"
        + "        C.Red => 1,\n"
        + "        C.Green => 2,\n"
        + "        C.Num(n) => n,\n"
        + "    };\n"
        + "}\n\n"
        + "fn get(p: Q): int { return match (p) { Q { x } => x }; }\n\n"
        + "fn main(): int { return name(C.Red) + get(P { x = 1 }); }\n";

    [Fact]
    public void An_enum_renames_and_leaves_the_alias_a_pattern_is_written_through()
    {
        Write("app.lyr", AliasPatterns);
        var files = Go("app.lyr", "enum Color", 5, "Hue");

        Assert.Contains("enum Hue {", files["app.lyr"]);
        Assert.Contains("type C = Hue;", files["app.lyr"]);
        Assert.Contains("C.Red => 1", files["app.lyr"]);
        Assert.Contains("C.Num(n) => n", files["app.lyr"]);
    }

    [Fact]
    public void An_alias_renames_with_the_qualifiers_of_its_patterns()
    {
        Write("app.lyr", AliasPatterns);
        var files = Go("app.lyr", "C.Red => 1", 0, "D");

        Assert.Contains("type D = Color;", files["app.lyr"]);
        Assert.Contains("fn name(c: D)", files["app.lyr"]);
        Assert.Contains("D.Red => 1", files["app.lyr"]);
        Assert.Contains("D.Green => 2", files["app.lyr"]);
        Assert.Contains("D.Num(n) => n", files["app.lyr"]);
        Assert.Contains("name(D.Red)", files["app.lyr"]);
        Assert.Contains("enum Color {", files["app.lyr"]);
    }

    [Fact]
    public void An_alias_renames_from_its_declaration_with_the_qualifiers_of_its_patterns()
    {
        Write("app.lyr", AliasPatterns);
        var files = Go("app.lyr", "type C", 5, "D");

        Assert.Contains("D.Red => 1", files["app.lyr"]);
        Assert.Contains("D.Num(n) => n", files["app.lyr"]);
    }

    [Fact]
    public void A_variant_renames_from_a_pattern_written_through_an_alias()
    {
        Write("app.lyr", AliasPatterns);
        var files = Go("app.lyr", "C.Red => 1", 2, "Crimson");

        Assert.Contains("enum Color { Crimson,", files["app.lyr"]);
        Assert.Contains("C.Crimson => 1", files["app.lyr"]);
        Assert.Contains("name(C.Crimson)", files["app.lyr"]);
    }

    [Fact]
    public void A_struct_renames_and_leaves_the_alias_a_field_pattern_is_written_through()
    {
        Write("app.lyr", AliasPatterns);
        var files = Go("app.lyr", "struct P", 7, "R");

        Assert.Contains("struct R {", files["app.lyr"]);
        Assert.Contains("type Q = R;", files["app.lyr"]);
        Assert.Contains("Q { x } => x", files["app.lyr"]);
        Assert.Contains("R { x = 1 }", files["app.lyr"]);
    }

    [Fact]
    public void An_alias_renames_from_a_field_pattern_written_through_it()
    {
        Write("app.lyr", AliasPatterns);
        var files = Go("app.lyr", "Q { x } =>", 0, "S");

        Assert.Contains("type S = P;", files["app.lyr"]);
        Assert.Contains("fn get(p: S)", files["app.lyr"]);
        Assert.Contains("S { x } => x", files["app.lyr"]);
        Assert.Contains("struct P {", files["app.lyr"]);
    }

    [Fact]
    public void A_field_renames_with_the_pattern_written_through_an_alias()
    {
        Write("app.lyr", AliasPatterns);
        var files = Go("app.lyr", "struct P { x", 11, "w");

        Assert.Contains("struct P { w: int }", files["app.lyr"]);
        Assert.Contains("Q { w = x } => x", files["app.lyr"]);
    }

    // ------------------------------------------------------------------ lyric#787: forms the issue named

    [Fact]
    public void A_field_renames_and_writes_out_the_shorthand_initializer()
    {
        Write("app.lyr", "struct Point { x: int, y: int }\nfn main(): int { let x = 1; let p = Point { x, y = 2 }; return p.x + p.y; }\n");
        var files = Go("app.lyr", "x: int", 0, "width");
        Assert.Contains("Point { width = x, y = 2 }", files["app.lyr"]);
    }

    [Fact]
    public void A_local_renames_apart_from_the_field_of_a_shorthand_initializer()
    {
        Write("app.lyr", "struct Point { x: int, y: int }\nfn main(): int { let x = 1; let p = Point { x, y = 2 }; return p.x + p.y; }\n");
        var files = Go("app.lyr", "let x", 4, "val");
        Assert.Contains("Point { x = val, y = 2 }", files["app.lyr"]);
    }

    [Fact]
    public void A_function_renames_and_leaves_the_alias_it_is_imported_as()
    {
        Write("m.lyr", "pub fn f(): int { return 1; }\n");
        Write("app.lyr", "import app.m { f as g };\nfn main(): int { return g(); }\n");
        var files = Go("m.lyr", "f()", 0, "f2");
        Assert.Contains("import app.m { f2 as g }", files["app.lyr"]);
        Assert.Contains("return g()", files["app.lyr"]);
    }

    [Fact]
    public void A_function_renames_from_the_name_in_an_aliased_import_leaf()
    {
        Write("m.lyr", "pub fn f(): int { return 1; }\n");
        Write("app.lyr", "import app.m { f as g };\nfn main(): int { return g(); }\n");
        var files = Go("app.lyr", "f as g", 0, "f2");
        Assert.Contains("import app.m { f2 as g }", files["app.lyr"]);
    }

    [Fact]
    public void An_import_alias_renames_from_the_alias_in_the_clause()
    {
        Write("m.lyr", "pub fn f(): int { return 1; }\n");
        Write("app.lyr", "import app.m { f as g };\nfn main(): int { return g(); }\n");
        var files = Go("app.lyr", "g }", 0, "h");
        Assert.Contains("f as h", files["app.lyr"]);
        Assert.Contains("return h()", files["app.lyr"]);
    }

    [Fact]
    public void A_parameter_renames_with_the_labels_of_the_named_arguments()
    {
        Write("app.lyr", "fn conn(host: int): int { return host; }\nfn main(): int { return conn(host: 1); }\n");
        var files = Go("app.lyr", "host: int", 0, "name");
        Assert.Contains("conn(name: 1)", files["app.lyr"]);
    }

    [Fact]
    public void A_field_renames_with_the_struct_pattern_that_names_it()
    {
        Write("app.lyr", "struct Point { x: int, y: int }\nfn main(): int { let p = Point { x = 1, y = 2 }; let Point { x = v, y } = p; return v + y; }\n");
        var files = Go("app.lyr", "x: int", 0, "width");
        Assert.Contains("Point { width = v, y }", files["app.lyr"]);
    }

    [Fact]
    public void A_function_renames_with_the_documentation_link_that_names_it()
    {
        Write("app.lyr", "/// See [helper].\npub fn helper(): int { return 1; }\nfn main(): int { return helper(); }\n");
        var files = Go("app.lyr", "helper():", 0, "aid");
        Assert.Contains("[aid]", files["app.lyr"]);
    }

    // ------------------------------------------------------------------ the leftovers of lyric#787

    private const string Named =
        "interface Seq {\n    type Item;\n    fn first(): Self.Item;\n}\n\n"
        + "struct Nums :: Seq {\n    type Item = int;\n    fn first(): int { return 1; }\n}\n\n"
        + "fn take<S :: [Seq<Item = int>]>(s: S): int {\n    let x: S.Item = s.first();\n    return x;\n}\n\n"
        + "fn main(): int { return take(Nums {}); }\n";

    [Fact]
    public void Renaming_an_associated_type_renames_the_name_in_a_named_type_argument()
    {
        Write("app.lyr", Named);

        var texts = Go("app.lyr", "type Item;", 5, "Elem");

        Assert.Contains("Seq<Elem = int>", texts["app.lyr"]);
        Assert.DoesNotContain("Item", texts["app.lyr"]);
    }

    [Fact]
    public void Renaming_from_the_name_in_a_named_type_argument_renames_the_associated_type()
    {
        Write("app.lyr", Named);

        var texts = Go("app.lyr", "Item = int>", 0, "Elem");

        Assert.Contains("type Elem;", texts["app.lyr"]);
        Assert.DoesNotContain("Item", texts["app.lyr"]);
    }

    [Fact]
    public void A_documentation_link_to_a_method_of_an_extend_block_follows_its_rename()
    {
        Write("app.lyr", "struct Box { n: int }\n\nextend Box {\n    fn grow(): int { return this.n + 1; }\n}\n\n"
            + "/// Calls [Box.grow].\nfn main(): int { return Box { n = 1 }.grow(); }\n");

        var texts = Go("app.lyr", "fn grow", 3, "widen");

        Assert.Contains("[Box.widen]", texts["app.lyr"]);
        Assert.DoesNotContain("grow", texts["app.lyr"]);
    }

    private const string RetryMacro =
        "import std.syntax { Block, Expr, Stmt };\n\n"
        + "pub macro retry(n: Expr, body: Block): Stmt[] {\n"
        + "    return quote {\n        var attempts = 0;\n        loop {\n            attempts += 1;\n            try {\n"
        + "                #{body}\n                break;\n            } catch (e) {\n                if (attempts >= #{n}) {\n"
        + "                    throw e;\n                }\n            }\n        }\n    };\n}\n";

    private const string RetryUse =
        "import app.tools { retry };\n\nfn main(): int {\n    var r = 0;\n    retry!(2) { r = 1; };\n    return r;\n}\n";

    [Fact]
    public void A_macro_is_not_renamed_because_its_calls_are_written_before_expansion()
    {
        Write("tools.lyr", RetryMacro);
        Write("main.lyr", RetryUse);

        var refusal = Refused("tools.lyr", "retry(", 0, "again");

        Assert.Contains("is a macro", refusal);
        Assert.Contains("retry!(2)", _texts["main.lyr"]);
    }

    [Fact]
    public void A_name_the_arguments_of_a_macro_call_use_is_renamed_through_its_declaration()
    {
        // The counter-check: what a macro call holds as an argument is ordinary code, and the rename
        // from a use outside it reaches it.
        Write("tools.lyr", RetryMacro);
        Write("main.lyr", RetryUse);

        var texts = Go("main.lyr", "return r", 7, "q");

        Assert.Contains("retry!(2) { q = 1; };", texts["main.lyr"]);
    }

    [Fact]
    public void A_name_inside_a_macro_call_is_not_offered_for_rename_from_there()
    {
        Write("tools.lyr", RetryMacro);
        Write("main.lyr", RetryUse);

        var refusal = Refused("main.lyr", "r = 1", 0, "q");

        Assert.False(string.IsNullOrEmpty(refusal));
    }
}
