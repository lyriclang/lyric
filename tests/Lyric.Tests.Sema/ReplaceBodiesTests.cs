using Lyric.Core;
using Lyric.Core.Rendering;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Sema;

/// <summary>
/// A module whose edit changed no declaration is given its new tree and keeps every symbol (<see cref="Compilation.TryReplaceBodies"/>); the
/// check of it alone, carried on from the check of the whole, says what a fresh check of the edited program says — in the same words and at the
/// same places. What it cannot do it refuses, and says why.
/// </summary>
public class ReplaceBodiesTests
{
    private static readonly (string Name, string Text)[] Program =
    [
        ("lib", "pub struct P { pub x: int }\npub fn f(a: int): int {\n    return a;\n}\npub fn g(p: P): int { return p.x; }\nfn local(): int { return 1; }\n"),
        ("use", "import app.lib { P, f, g };\npub fn u(): int {\n    let p = P { x = 1 };\n    return f(1) + g(p);\n}\n"),
        ("other", "pub fn o(): int { return 2; }\n"),
    ];

    private sealed class Built
    {
        public SourceManager Sm = null!;
        public DiagnosticEngine De = null!;
        public Compilation Comp = null!;
        public BindingResult Binding = null!;
        public TypeResult Types = null!;
        public Dictionary<string, FileId> Files = [];
        public ModuleSymbol Module(string name) => Comp.Modules.Single(m => m.FullName == "app." + name);
    }

    private static Built Build((string Name, string Text)[] modules)
    {
        var b = new Built { Sm = new SourceManager() };
        b.De = new DiagnosticEngine(b.Sm);
        b.Comp = new Compilation(b.Sm, b.De) { ModuleLoader = StdlibLoader.ForRoot(Path.Combine(ScopedCheckTests.RepoRoot(), "stdlib5"), b.Sm, b.De) };
        foreach (var (name, text) in modules)
        {
            var file = b.Sm.AddVirtual(name + ".lyr", text);
            b.Files[name] = file;
            b.Comp.AddModule(new Parser(b.Sm, file, b.De).ParseModule(), "app." + name);
        }
        b.Binding = b.Comp.Resolve();
        b.Types = Semantics.Analyze(b.Comp, b.Binding, b.De);
        return b;
    }

    // what the program says, with where and what it points at: not through the renderer, which says a message once only
    private static string Said(Built b) => string.Join("\n", b.De.SortedSnapshot().Select(d =>
        $"{d.Severity}[{d.Code}] {b.Sm.GetPath(d.Span.File)}:{b.Sm.LocateStart(d.Span).Line}:{b.Sm.LocateStart(d.Span).Column} {d.Message}"
        + string.Concat((d.Labels ?? []).Select(l => $" ::: {b.Sm.GetPath(l.Span.File)}:{b.Sm.LocateStart(l.Span).Line} {l.Label}"))
        + string.Concat((d.Notes ?? []).Select(n => " ## " + n.Message))));

    private static (string? Refused, int Rechecked) Edit(Built b, string module, string text, bool pointers = true)
    {
        var m = b.Module(module);
        var file = b.Files[module];
        if (pointers)
        {
            var done = IncrementalCheck.Apply(b.Comp, b.Binding, b.De, b.Types, m, text, "t");
            if (done.Done) { Assert.Empty(b.Comp.StaleSymbols(m)); b.Types = done.Types; }
            return (done.Fallback, done.Checked);
        }
        // the control: the module alone, without what points into it
        b.Sm.Update(file, text);
        var scratch = new DiagnosticEngine(b.Sm);
        var parsed = new Parser(b.Sm, file, scratch).ParseModule();
        Assert.Equal(0, scratch.Count);
        var refused = b.Comp.TryReplaceBodies(m, parsed, b.Binding, b.Types);
        if (refused is not null) return (refused, 0);
        var again = new HashSet<ModuleSymbol> { m };
        b.Types.RemoveFrom(m); b.De.TakeBack(m.FullName);
        var checker = new TypeChecker(b.Comp, b.Binding, b.De, scope: again, continuing: b.Types);
        b.Types = checker.Check();
        Semantics.AfterTheCheckAgain(b.Comp, b.Binding, b.De, b.Types, checker);
        return (null, 1);
    }

    private static string[] Sizes(Built b) => b.Types.OriginReport().OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}={e.Value.Entries}").ToArray();

    private static void Equal((string Name, string Text)[] edited, string module, string text, bool expectRefusal = false)
    {
        var carried = Build(Program);
        var (refused, count) = Edit(carried, module, text);
        if (expectRefusal) { Assert.NotNull(refused); return; }
        Assert.True(refused is null, "refused: " + refused);
        var fresh = Build(edited);
        Assert.Equal(Said(fresh), Said(carried));
        Assert.Equal(Sizes(fresh), Sizes(carried));
        Assert.True(count >= 1);
    }

    private static (string, string)[] With(string module, string text) => Program.Select(p => p.Name == module ? (p.Name, text) : p).ToArray();

    // a string is written with its length, so a literal that holds the text a tree is written with cannot make two trees one text
    [Fact]
    public void A_string_in_the_text_of_a_tree_has_its_length_before_it()
    {
        string Skeleton(string t)
        {
            var sm = new SourceManager();
            return NodeText.Skeleton(new Parser(sm, sm.AddVirtual("x", t), new DiagnosticEngine(sm)).ParseModule());
        }
        var one = Skeleton("pub fn f(): int { return 1; }\npub let a = \"x\\\";Name=\\\"y\";\n");
        var two = Skeleton("pub fn f(): int { return 1; }\npub let a = \"x\";\n");
        Assert.Contains("\"1:x\"", two);
        Assert.NotEqual(one, two);
    }

    [Fact]
    public void Warnings_and_rules_of_the_edited_module_come_and_go_with_the_edit_and_those_of_the_others_stay()
    {
        var unused = Program[0].Text.Replace("return a;", "let unused = 1;\n    return a;");
        var b = Build(Program);
        var other = Said(b);
        var (refused, count) = Edit(b, "lib", unused);
        Assert.True(refused is null, refused);
        Assert.Equal(1, count);
        var fresh = Build(With("lib", unused));
        Assert.Equal(Said(fresh), Said(b));
        Assert.NotEqual(other, Said(b));              // the edit did say something new
        var (back, _) = Edit(b, "lib", Program[0].Text);
        Assert.Null(back);
        Assert.Equal(other, Said(b));
    }

    // What a warning of one module hangs on can be the body of another: the edit of the one is the edit of what is said of the other.
    private static void SaysWhatAFreshCheckSays((string Name, string Text)[] basis, string module, string text, string code)
    {
        var carried = Build(basis);
        var before = Said(carried);
        var (refused, _) = Edit(carried, module, text);
        Assert.True(refused is null, "refused: " + refused);
        var fresh = Build(basis.Select(p => p.Name == module ? (p.Name, text) : p).ToArray());
        Assert.Equal(Said(fresh), Said(carried));
        // the edit changed what the program says of the code (the case is not one that proves nothing)
        Assert.NotEqual(code is "" ? before : Mentions(before, code), code is "" ? Said(carried) : Mentions(Said(carried), code));
    }

    private static string Mentions(string said, string code) => string.Join("\n", said.Split('\n').Where(l => l.Contains(code)));

    private static readonly (string Name, string Text)[] Called =
    [
        ("b", "fn helper(): int { return 1; }\npub fn keep(): int { return 2; }\n"),
        ("a", "import app.b { helper, keep };\npub fn run(): int {\n    return helper() + keep();\n}\n"),
    ];

    [Fact]
    public void A_function_whose_only_call_an_edit_of_another_module_takes_away_is_said_to_be_unused()
    {
        SaysWhatAFreshCheckSays(Called, "a", "import app.b { helper, keep };\npub fn run(): int {\n    return keep();\n}\n", "LYR-SEM0201");
    }

    [Fact]
    public void A_function_that_an_edit_of_another_module_calls_is_no_longer_said_to_be_unused()
    {
        var basis = Called.Select(p => p.Name == "a" ? (p.Name, "import app.b { helper, keep };\npub fn run(): int {\n    return keep();\n}\n") : p).ToArray();
        SaysWhatAFreshCheckSays(basis, "a", Called[1].Text, "LYR-SEM0201");
    }

    // a program is one that starts threads by what is imported, and an import in a body counts: such an edit is the resolver's, and the swap does not take it
    [Fact]
    public void An_import_written_in_a_body_is_not_taken_in_place_for_it_changes_what_is_said_of_the_other_modules()
    {
        var basis = new[]
        {
            ("g", "var hits = 0;\npub fn bump(): int { hits = hits + 1; return hits; }\n"),
            ("t", "pub fn f(): int {\n    return 1;\n}\n"),
        };
        var b = Build(basis);
        var (refused, _) = Edit(b, "t", "pub fn f(): int {\n    import std.thread { Thread };\n    return 1;\n}\n");
        Assert.Equal("an import written in a function body changed", refused);
    }

    [Fact]
    public void A_wrapper_is_said_to_leave_its_handle_open_when_an_edit_of_another_module_takes_the_close_out_of_its_close()
    {
        var basis = new[]
        {
            ("res", "pub class Handle :: [Closeable] { pub fn close(): void { } }\npub fn open(): Handle { return Handle { }; }\npub class Wrap :: [Closeable] {\n    pub h: Handle,\n    pub fn close(): void {\n        this.h.close();\n    }\n}\npub fn wrap(h: Handle): Wrap { return Wrap { h = h }; }\n"),
            ("user", "import app.res { Wrap, wrap, open };\npub fn go(): void {\n    using let w = wrap(open());\n}\n"),
        };
        SaysWhatAFreshCheckSays(basis, "res", basis[0].Item2.Replace("this.h.close();", "let _ = 1;"), "LYR-SEM0144");
    }

    [Fact]
    public void An_edit_that_is_refused_before_the_swap_leaves_the_text_of_the_file_as_it_was()
    {
        var b = Build(Program);
        var was = b.Sm.GetText(b.Files["lib"]);
        var (refused, _) = Edit(b, "lib", Program[0].Text + "pub fn (");
        Assert.NotNull(refused);
        Assert.Equal(was, b.Sm.GetText(b.Files["lib"]));
    }

    [Fact]
    public void Edits_in_bodies_leave_no_binding_of_an_old_tree_behind()
    {
        var b = Build(Program);
        var texts = new[] { Program[0].Text.Replace("return a;", "return a + 1;"), Program[0].Text };
        var counts = new List<int>();
        for (var i = 0; i < 20; i++) { Assert.Null(Edit(b, "lib", texts[i % 2]).Refused); counts.Add(b.Binding.Count); }
        // the same text, the same number of bindings, however many edits came between
        Assert.Equal(counts[2], counts[18]);
        Assert.Equal(counts[3], counts[19]);
    }

    [Fact]
    public void An_edit_that_gives_the_program_an_error_and_one_that_takes_it_away_have_the_warnings_of_every_module_go_and_come()
    {
        var b = Build(Program);
        var clean = Said(b);
        Assert.Contains("Warning", clean);            // undocumented pub names, in every module
        var wrong = Program[0].Text.Replace("return a;", "return \"s\";");
        var r = IncrementalCheck.Apply(b.Comp, b.Binding, b.De, b.Types, b.Module("lib"), wrong, "t");
        Assert.True(r.Done, r.Fallback);
        b.Types = r.Types;
        Assert.Equal(Said(Build(With("lib", wrong))), Said(b));
        Assert.DoesNotContain("Warning", Said(b));
        var healed = IncrementalCheck.Apply(b.Comp, b.Binding, b.De, b.Types, b.Module("lib"), Program[0].Text, "t");
        Assert.True(healed.Done, healed.Fallback);
        Assert.Equal(clean, Said(b));
    }

    [Fact]
    public void A_body_is_edited_and_nothing_else_is_checked_but_the_module()
    {
        var text = Program[0].Text.Replace("return a;", "return a + 1;");
        var carried = Build(Program);
        var (refused, count) = Edit(carried, "lib", text);
        Assert.True(refused is null, refused);
        Assert.Equal(1, count);
        Assert.Equal(Said(Build(With("lib", text))), Said(carried));
    }

    [Fact]
    public void An_edit_that_makes_a_body_wrong_says_so_as_a_fresh_check_does_and_goes_again_when_it_is_right()
    {
        var wrong = Program[0].Text.Replace("return a;", "return \"s\";");
        Equal(With("lib", wrong), "lib", wrong);
        var carried = Build(Program);
        Edit(carried, "lib", wrong);
        Assert.Contains("LYR-SEM", Said(carried));
        var (refused, _) = Edit(carried, "lib", Program[0].Text);
        Assert.Null(refused);
        Assert.Equal(Said(Build(Program)), Said(carried));
    }

    [Fact]
    public void A_line_added_above_moves_every_declaration_and_what_points_at_them_is_said_again()
    {
        // 'use' calls f("s") and the error points at the parameter of f, in lib: the lines of lib move, and so must the pointer
        var use = Program[1].Text.Replace("f(1)", "f(\"s\")");
        var programs = With("use", use);
        var shifted = "\n\n// a new first line\n" + Program[0].Text.Replace("return a;", "return a;  ");
        var carried = Build(programs);
        var hadPointer = carried.De.HomesPointingInto(carried.Files["lib"]).Count;
        var (refused, count) = Edit(carried, "lib", shifted);
        Assert.Null(refused);
        var fresh = Build(programs.Select(p => p.Item1 == "lib" ? (p.Item1, shifted) : p).ToArray());
        Assert.Equal(Said(fresh), Said(carried));
        Assert.True(hadPointer > 0, "the program has a message that points into lib");
        Assert.True(count > 1, "what pointed into lib was checked again");
    }

    [Fact]
    public void A_changed_declaration_is_not_an_edit_of_bodies_and_is_taken_in_place_as_a_declared_module()
    {
        // what the edit of bodies refuses (the declarations differ) the edit of declarations takes: the module is declared again
        Assert.Null(Edit(Build(Program), "lib", Program[0].Text.Replace("pub fn f(a: int)", "pub fn f(a: bool)")).Refused);
        Assert.Null(Edit(Build(Program), "lib", Program[0].Text + "fn extra(): int { return 3; }\n").Refused);
        Assert.Null(Edit(Build(Program), "lib", Program[0].Text.Replace("pub x: int", "pub x: bool")).Refused);
    }

    [Fact]
    public void Without_it_the_symbols_stand_for_nodes_that_are_gone()
    {
        // the control of the test above: a module given its tree and nothing else leaves stale symbols, and the scan sees them
        var b = Build(Program);
        var m = b.Module("lib");
        b.Sm.Update(b.Files["lib"], Program[0].Text.Replace("return a;", "return a + 1;"));
        var parsed = new Parser(b.Sm, b.Files["lib"], new DiagnosticEngine(b.Sm)).ParseModule();
        b.Comp.ReplaceAst(m, parsed);
        Assert.NotEmpty(b.Comp.StaleSymbols(m));
    }

    [Fact]
    public void A_name_a_user_has_not_got_yet_and_gets_and_loses_again_is_what_a_fresh_check_says_each_time()
    {
        // 'use' names 'late', which lib does not declare: the declaration change is refused, and the carrying on is the full check
        var user = "import app.lib { late };\npub fn u(): int { return late(); }\n";
        var withUser = With("use", user);
        var withLate = withUser.Select(p => p.Item1 == "lib" ? (p.Item1, p.Item2 + "pub fn late(): int { return 1; }\n") : p).ToArray();
        var b = Build(withUser);
        Assert.NotNull(Edit(b, "lib", withLate.Single(p => p.Item1 == "lib").Item2).Refused);       // a declaration came: not an edit of bodies
        // a body edit meanwhile leaves the user's error as it was
        var (refused, _) = Edit(b, "lib", Program[0].Text.Replace("return a;", "return a * 2;"));
        Assert.Null(refused);
        Assert.Equal(Said(Build(withUser.Select(p => p.Item1 == "lib" ? (p.Item1, Program[0].Text.Replace("return a;", "return a * 2;")) : p).ToArray())), Said(b));
    }

    [Fact]
    public void Without_checking_again_what_points_into_the_module_the_message_points_to_the_old_lines()
    {
        // the control of the position test
        var use = Program[1].Text.Replace("f(1)", "f(\"s\")");
        var programs = With("use", use);
        var shifted = "\n\n// a new first line\n" + Program[0].Text;
        var carried = Build(programs);
        Assert.Null(Edit(carried, "lib", shifted, pointers: false).Refused);
        var fresh = Build(programs.Select(p => p.Item1 == "lib" ? (p.Item1, shifted) : p).ToArray());
        Assert.NotEqual(Said(fresh), Said(carried));
    }

    [Fact]
    public void A_module_with_a_message_of_the_resolver_is_refused()
    {
        var bad = new[]
        {
            ("lib", Program[0].Text),
            ("use", "import app.lib { nothere };\npub fn u(): int { return 1; }\n"),
            ("other", "pub fn o(): int { return 2; }\n"),
        };
        var b = Build(bad);
        Assert.Contains("nothere", Said(Build(bad)));
        Assert.NotNull(Edit(b, "use", bad[1].Item2.Replace("return 1;", "return 3;")).Refused);
    }

    [Fact]
    public void A_cycle_of_two_modules_is_edited_as_any_other()
    {
        var cyc = new[]
        {
            ("lib", "import app.use { u };\npub fn f(): int { return 1; }\npub fn h(): int { return u(); }\n"),
            ("use", "import app.lib { f };\npub fn u(): int { return f(); }\n"),
            ("other", "pub fn o(): int { return 2; }\n"),
        };
        var edited = cyc[0].Item2.Replace("return 1;", "return 3;");
        var carried = Build(cyc);
        var (refused, _) = Edit(carried, "lib", edited);
        Assert.True(refused is null, refused);
        var fresh = Build(cyc.Select(p => p.Item1 == "lib" ? (p.Item1, edited) : p).ToArray());
        Assert.Equal(Said(fresh), Said(carried));
        Assert.Equal(Sizes(fresh), Sizes(carried));
    }

    [Fact]
    public void A_re_export_is_left_as_it_was_by_an_edit_of_a_body_in_the_module_it_passes_on()
    {
        var chain = new[]
        {
            ("lib", Program[0].Text),
            ("use", "pub import app.lib { f };\n"),
            ("other", "import app.use { f };\npub fn o(): int { return f(1); }\n"),
        };
        var edited = chain[0].Item2.Replace("return a;", "return a - 1;");
        var carried = Build(chain);
        var (refused, count) = Edit(carried, "lib", edited);
        Assert.True(refused is null, refused);
        Assert.Equal(Said(Build(chain.Select(p => p.Item1 == "lib" ? (p.Item1, edited) : p).ToArray())), Said(carried));
        Assert.Equal(Sizes(Build(chain.Select(p => p.Item1 == "lib" ? (p.Item1, edited) : p).ToArray())), Sizes(carried));
    }

    private static string Dependencies(Built b, bool kept) =>
        string.Join("|", IncrementalCheck.DependenciesOf(b.Comp, b.Binding, b.Types, "t", kept).OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}>{string.Join(",", e.Value)}"));

    [Fact]
    public void A_module_that_stops_passing_another_on_is_said_as_a_whole_check_says_it()
    {
        (string, string)[] Basis(string mid) =>
            [("lib", "pub fn f(a: int): int { return a; }\n"), ("mid", mid), ("use", "import app.mid { f };\npub fn u(): int { return f(1); }\n"), ("other", "pub fn o(): int { return 2; }\n")];
        var carried = Build(Basis("pub import app.lib { f };\n"));
        var (refused, _) = Edit(carried, "mid", "import app.lib { f };\n");
        // the importers read the names through the module: the edit is not taken in place, or what it says is what a whole check says
        if (refused is null) Assert.Equal(Said(Build(Basis("import app.lib { f };\n"))), Said(carried));
        else Assert.Contains("passes", refused);
    }

    [Fact]
    public void The_dependencies_the_model_keeps_are_those_a_whole_check_has_after_edits_that_change_what_a_module_imports()
    {
        (string, string)[] Basis(Dictionary<string, string> t) => [("lib", t["lib"]), ("mid", t["mid"]), ("use", t["use"]), ("other", t["other"])];
        var texts = new Dictionary<string, string>
        {
            ["lib"] = "pub fn f(a: int): int { return a; }\npub fn g(a: int): int { return a; }\n",
            ["mid"] = "pub import app.lib { f };\n",
            ["use"] = "pub fn u(): int { return 1; }\n",
            ["other"] = "pub fn o(): int { return 2; }\n",
        };
        var steps = new (string Module, string Text)[]
        {
            ("use", "import app.mid { f };\npub fn u(): int { return f(1); }\n"),           // the dependence goes through the re-export
            ("other", "import app.use { u };\npub fn o(): int { return u(); }\n"),          // a chain: other, use, nothing more
            ("use", "import app.lib { g };\npub fn u(): int { return g(1); }\n"),          // use takes its import to another module
            ("other", "pub fn o(): int { return 2; }\n"),                                   // its import taken out
            ("use", "pub fn u(): int { return 3; }\n"),                                     // and the other's
        };
        var carried = Build(Basis(texts));
        var stale = Dependencies(carried, kept: true);
        var i = 0;
        foreach (var (module, text) in steps)
        {
            i++;
            texts[module] = text;
            var (refused, _) = Edit(carried, module, text);
            Assert.True(refused is null, $"step {i} refused: {refused}");
            var fresh = Build(Basis(texts));
            Assert.Equal(Said(fresh), Said(carried));
            var whole = Dependencies(fresh, kept: false);
            var kept = Dependencies(carried, kept: true);
            Assert.True(whole == kept, $"step {i} ({module}): whole {whole}\n kept  {kept}");
            // the control: the table as it stood before the edits is not what the program has after the first of them
            if (i == 1) Assert.NotEqual(stale, whole);
        }
    }

    // The rules say again what they say of the modules that were checked again and leave what they said of the others where it stands: what a
    // rule says of a module reads another's declaration (a type's word, a function's 'mut'), and such a change checks the module again.
    private static readonly (string, string)[] RuleBasis =
    [
        ("lib", "pub struct T { pub x: int }\npub fn f(a: int): int { return a; }\n"),
        ("use", "import app.lib { T, f };\npub fn g(t: T): int { return f(t.x); }\n"),
        ("other", "mut fn bad(): int { return 1; }\npub fn o(): int { return 2; }\n"),
    ];

    [Theory]
    [InlineData("lib", "struct T { pub x: int }\npub fn f(a: int): int { return a; }\n", "LYR-SEM0151")]                       // a type another's public function names is no longer public
    [InlineData("lib", "pub struct T { pub x: int }\npub fn f(a: int): int { return a + 1; }\n", "")]                            // a body: nothing else is said again
    [InlineData("use", "import app.lib { T, f };\npub fn g(t: T): int { return f(t.x) + 1; }\n", "")]
    public void The_rules_say_again_for_the_modules_that_were_checked_again_as_a_whole_check_says_them(string module, string text, string code)
    {
        var carried = Build(RuleBasis);
        var (refused, _) = Edit(carried, module, text);
        Assert.True(refused is null, refused);
        var fresh = Build(RuleBasis.Select(p => p.Item1 == module ? (p.Item1, text) : p).ToArray());
        Assert.Equal(Said(fresh), Said(carried));
        Assert.Contains("LYR-SEM0023", Said(carried));                                            // the module nobody touched still has its message, said once
        Assert.Equal(1, Said(carried).Split("LYR-SEM0023").Length - 1);
        if (code != "") Assert.Contains(code, Said(carried));
        // and the edit back says what the first check said
        var (back, _) = Edit(carried, module, RuleBasis.Single(p => p.Item1 == module).Item2);
        Assert.True(back is null, back);
        Assert.Equal(Said(Build(RuleBasis)), Said(carried));
    }

    // Body edits of a module with the same declarations: what could a body change that another module's check reads? A type written nowhere
    // (a function without a return type, a let without one), a thrown set written nowhere.
    public static IEnumerable<object[]> Derived() =>
    [
        ["pub fn r() { return 1; }\n", "pub fn r() { return \"s\"; }\n"],
        ["pub fn r(): int { return 1; }\npub fn t() throws Error { try r(); }\n", "pub fn t() throws Error { }\npub fn r(): int { return 2; }\n"],
        ["pub let k: int = 1;\npub fn f(): int { return k; }\n", "pub let k: int = 1;\npub fn f(): int { return k + 1; }\n"],
        ["pub fn f(): int { let x = 1; return x; }\n", "pub fn f(): int { let x = 1.5; return 2; }\n"],
        ["pub fn f(): int { return 1; }\nfn g() { f(); }\n", "pub fn f(): int { return 1; }\nfn g() { f(); f(); }\n"],
    ];

    [Theory]
    [MemberData(nameof(Derived))]
    public void A_body_edit_that_leaves_the_declarations_leaves_the_fingerprint_as_it_was(string before, string after)
    {
        string Print(string text)
        {
            var b = Build([("lib", text), ("use", "pub fn u(): int { return 1; }\n"), ("other", "pub fn o(): int { return 2; }\n")]);
            var m = b.Module("lib");
            return ModuleFingerprint.Of(m, b.Binding, b.Types, "t");
        }
        var (a, c) = (Print(before), Print(after));
        string Skeleton(string t)
        {
            var sm = new SourceManager();
            return NodeText.Skeleton(new Parser(sm, sm.AddVirtual("x", t), new DiagnosticEngine(sm)).ParseModule());
        }
        if (Skeleton(before) != Skeleton(after)) return;   // the edit changes a declaration: not the case this is about
        Assert.Equal(a, c);
    }

    private static readonly (string Name, string Text)[] Chain =
    [
        ("lib", "pub fn f(a: int): int {\n    return a;\n}\n"),
        ("mid", "import app.lib { f };\npub fn m(): int { return f(1); }\n"),
        ("top", "import app.mid { m };\npub fn t(): int { return m(); }\n"),
        ("side", "pub fn s(): int { return 2; }\n"),
        ("side2", "pub fn s2(): int { return 3; }\n"),
        ("side3", "pub fn s3(): int { return 4; }\n"),
    ];

    [Fact]
    public void An_edit_of_a_body_checks_one_module_of_the_program_and_says_what_the_check_of_the_whole_says()
    {
        var edited = Chain[0].Text.Replace("return a;", "return a + 1;");
        var b = Build(Chain);
        var r = IncrementalCheck.Apply(b.Comp, b.Binding, b.De, b.Types, b.Module("lib"), edited, "t");
        Assert.True(r.Done, r.Fallback);
        Assert.Equal(1, r.Checked);
        Assert.Equal(b.Comp.Modules.Count, r.Total);
        var fresh = Build(Chain.Select(c => c.Name == "lib" ? (c.Name, edited) : c).ToArray());
        Assert.Equal(Said(fresh), Said(b));
    }

    [Fact]
    public void A_changed_interface_has_the_modules_that_depend_on_it_checked_and_no_others()
    {
        var edited = Chain[0].Text.Replace("return a;", "return a + 1;");
        var b = Build(Chain);
        // the fingerprint of the module says the interface changed, as a derived type would
        var r = IncrementalCheck.Apply(b.Comp, b.Binding, b.De, b.Types, b.Module("lib"), edited, "t",
            (m, t) => m.FullName == "app.lib" ? Said(b).Length + "|" + b.Sm.GetText(b.Files["lib"]) : "same");
        Assert.True(r.Done, r.Fallback);
        Assert.Equal(2, r.Checked);   // lib and mid: mid names lib's f; top names mid
    }

    [Fact]
    public void A_text_the_reader_has_a_say_on_outside_the_bodies_is_a_fallback_with_its_reason()
    {
        var b = Build(Chain);
        // a declaration that changed is taken in place; what the reader says outside the bodies is not
        var c = Build(Chain);
        Assert.Contains("reader", IncrementalCheck.Apply(c.Comp, c.Binding, c.De, c.Types, c.Module("lib"), Chain[0].Text + "pub fn (", "t").Fallback);
    }

    [Fact]
    public void Syntax_errors_in_bodies_are_taken_in_place_and_say_what_a_fresh_check_says_at_every_step()
    {
        var b = Build(Chain);
        string[] texts =
        [
            Chain[0].Text.Replace("return a;", "return a + 1;"),
            Chain[0].Text.Replace("return a;", "return a +;"),
            Chain[0].Text.Replace("return a;", "return (a;"),
            Chain[0].Text.Replace("return a;", "return a."),
            Chain[0].Text.Replace("return a;", "return a * 2;"),
        ];
        foreach (var text in texts)
        {
            var r = IncrementalCheck.Apply(b.Comp, b.Binding, b.De, b.Types, b.Module("lib"), text, "t");
            Assert.True(r.Done, r.Fallback);
            Assert.Equal(1, r.Checked);
            b.Types = r.Types;
            var fresh = Build(Chain.Select(c => c.Name == "lib" ? (c.Name, text) : c).ToArray());
            Assert.True(Said(fresh) == Said(b), text + "\nFRESH:\n" + Said(fresh) + "\nCARRIED:\n" + Said(b));
        }
    }

    [Fact]
    public void A_syntax_error_outside_the_bodies_is_a_fallback_with_what_the_reader_says_and_the_text_after_it_is_taken_again()
    {
        var b = Build(Chain);
        string[] texts =
        [
            Chain[0].Text + "pub fn (\n",
            Chain[0].Text.Replace("return a;", "return a; }"),
            Chain[0].Text.Replace("return a;", "return a * 2;"),
        ];
        var expected = new[] { true, true, false };
        for (var i = 0; i < texts.Length; i++)
        {
            var r = IncrementalCheck.Apply(b.Comp, b.Binding, b.De, b.Types, b.Module("lib"), texts[i], "t");
            var sm = new SourceManager();
            var fresh = new DiagnosticEngine(sm);
            new Parser(sm, sm.AddVirtual("lib.lyr", texts[i]), fresh).ParseModule();
            Assert.Equal(fresh.Diagnostics.Select(d => (d.Code, d.Message)), r.ReaderMessages.Select(d => (d.Code, d.Message)));
            Assert.Equal(expected[i], !r.Done);
            if (r.Done) b.Types = r.Types;
        }
        Assert.Equal(Said(Build(Chain.Select(c => c.Name == "lib" ? (c.Name, texts[^1]) : c).ToArray())), Said(b));
    }

    private static string PrintOf(Built b, string module) => ModuleFingerprint.Text(b.Module(module), b.Binding, b.Types, "t");

    /// <summary>What a check of a module depends on is written the same whether the module was checked whole or its edit was taken in place: a
    /// conformance the resolver synthesizes (it writes a block for it and takes it off the list the type names) is not lost or found again.</summary>
    [Theory]
    [InlineData("a comment", "\n// typed\n")]
    [InlineData("a body", "\npub fn zz(): int { return 1; }\n")]
    public void The_fingerprint_of_a_module_after_an_edit_is_the_one_a_fresh_check_gives(string what, string added)
    {
        (string, string)[] program =
        [
            ("lib", "pub struct P :: Equatable { pub x: int }\npub fn f(a: int): int {\n    return a;\n}\n"),
            ("use", "import app.lib { P, f };\npub fn u(): int {\n    return f(1);\n}\n"),
        ];
        var b = Build(program);
        var before = PrintOf(b, "lib");
        var text = program[0].Item2 + added;
        var done = Edit(b, "lib", text);
        Assert.Null(done.Refused);
        var fresh = Build([("lib", text), program[1]]);
        Assert.Equal(PrintOf(fresh, "lib"), PrintOf(b, "lib"));
        Assert.Equal(PrintOf(fresh, "use"), PrintOf(b, "use"));
        Assert.Equal(before.Split('\n').Where(l => !l.Contains("zz")), PrintOf(b, "lib").Split('\n').Where(l => !l.Contains("zz")));
    }
}
