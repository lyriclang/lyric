using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Sema;

/// <summary>
/// A module whose edit changed declarations is declared again and keeps the symbols of the names it still declares (<see cref="Compilation.TryReplaceDeclarations"/>);
/// what the other modules hold of it is the object it was, so a check of the module alone and of what depends on its interface says what a fresh check of
/// the edited program says.
/// </summary>
public class ReplaceDeclarationsTests
{
    private static readonly (string Name, string Text)[] Program =
    [
        ("a", "pub struct P { pub x: int }\npub fn f(p: P): int { return p.x; }\npub fn g(p: P): int { return p.x + 1; }\n"),
        ("b", "import app.a { P, f, g };\npub fn make(): P { return P { x = 1 }; }\npub fn take(p: P): int { return f(p) + g(p); }\n"),
        ("c", "import app.b { make, take };\npub fn run(): int { return take(make()); }\n"),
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
            var read = ParsedModule.Parse(b.Sm, file, b.De);
            b.Comp.AddModule(read.Ast, "app." + name, false, read.Documentation);
        }
        b.Binding = b.Comp.Resolve();
        b.Types = Semantics.Analyze(b.Comp, b.Binding, b.De);
        return b;
    }

    private static string Said(Built b) => string.Join("\n", b.De.SortedSnapshot().Select(d =>
        $"{d.Severity}[{d.Code}] {b.Sm.GetPath(d.Span.File)}:{b.Sm.LocateStart(d.Span).Line}:{b.Sm.LocateStart(d.Span).Column} {d.Message}"));

    private static string[] Sizes(Built b) => b.Types.OriginReport().Where(e => e.Key != "_blockConformances").OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}={e.Value.Entries}").ToArray();

    /// <summary>Takes the edit in place and says what a fresh check of the edited program says; the symbols the other modules hold are the ones they held.</summary>
    private static (IncrementalResult Done, Built Carried) InPlace(string module, string text)
    {
        var carried = Build(Program);
        var p = carried.Module("a").Members.LookupLocal("P");
        var heldByB = carried.Binding.Resolve(carried.Comp.AstOf(carried.Module("b")).Declarations.OfType<AST.FunctionDecl>().First(d => d.Name == "make").ReturnType!);
        var done = IncrementalCheck.Apply(carried.Comp, carried.Binding, carried.De, carried.Types, carried.Module(module), text, "t");
        Assert.True(done.Done, "fell back: " + done.Fallback);
        carried.Types = done.Types;
        var fresh = Build(Program.Select(m => m.Name == module ? (m.Name, text) : m).ToArray());
        Assert.Equal(Said(fresh), Said(carried));
        Assert.Equal(Sizes(fresh), Sizes(carried));
        Assert.Empty(carried.Comp.StaleSymbols(carried.Module(module)));
        // what b holds of a is what it held
        var stillHeld = carried.Binding.Resolve(carried.Comp.AstOf(carried.Module("b")).Declarations.OfType<AST.FunctionDecl>().First(d => d.Name == "make").ReturnType!);
        Assert.Same(heldByB, stillHeld);
        if (carried.Module("a").Members.LookupLocal("P") is { } now) Assert.Same(p, now);
        return (done, carried);
    }

    [Fact]
    public void A_type_given_a_private_member_is_the_type_it_was_and_the_program_says_what_a_fresh_check_says()
    {
        // a private field is part of what the importers read (it decides who may build the type), so they are checked as well
        var (done, _) = InPlace("a", Program[0].Text.Replace("pub x: int }", "pub x: int, private y: int }"));
        Assert.True(done.Checked >= 2);
    }

    [Fact]
    public void A_type_given_a_public_field_is_the_type_it_was_and_what_depends_on_it_is_checked()
    {
        var (done, carried) = InPlace("a", Program[0].Text.Replace("pub x: int }", "pub x: int, pub y: string }"));
        Assert.True(done.Checked >= 2, $"{done.Checked}");
        Assert.NotNull(((TypeSymbol)carried.Module("a").Members.LookupLocal("P")!).Members.LookupLocal("y"));
    }

    [Fact]
    public void A_name_that_changes_its_kind_keeps_its_symbol()
    {
        InPlace("a", Program[0].Text.Replace("pub struct P", "pub class P"));
    }

    /// <summary>The value of a constant is a length in another module, also through a private
    /// constant and through a module between the two: an edit of it says there what a fresh check
    /// says.</summary>
    [Theory]
    [InlineData("const base = 2;", "const base = 3;")]
    [InlineData("pub const side = base;", "pub const side = base + 1;")]
    public void A_constant_whose_value_changes_says_in_its_readers_what_a_fresh_check_says(string from, string to)
    {
        var program = new (string Name, string Text)[]
        {
            ("a", "const base = 2;\npub const side = base;\n"),
            ("m", "import app.a { side };\npub const width = side;\n"),
            ("b", "import app.m { width };\npub fn f(): int { let x: int[width] = [1, 2]; return x.length(); }\n"),
        };
        var carried = Build(program);
        Assert.DoesNotContain("Error[", Said(carried));
        var text = program[0].Text.Replace(from, to);
        var done = IncrementalCheck.Apply(carried.Comp, carried.Binding, carried.De, carried.Types, carried.Module("a"), text, "t");
        var fresh = Build(program.Select(x => x.Name == "a" ? (x.Name, text) : x).ToArray());
        Assert.Contains("Error[", Said(fresh));
        // where the edit is not taken in place, the editor checks the whole program anew
        if (done.Done) Assert.Equal(Said(fresh), Said(carried));
    }

    private const string Deepest = "pub fn deepest<const N: int>(): int { let a: ?int[N] = null; return N; }\n";

    /// <summary>Whether a value handed on is a length is a matter of bodies, two modules away too: an
    /// edit in place says what a fresh check says, in both directions.</summary>
    [Theory]
    [InlineData("b", "return M;", "return inner<M>();")]
    [InlineData("b", "return inner<M>();", "return M;")]
    [InlineData("c", "return N;", "return deepest<N>();")]
    [InlineData("c", "return deepest<N>();", "return N;")]
    public void A_value_that_becomes_or_stops_being_a_length_says_what_a_fresh_check_says(string edited, string from, string to)
    {
        var inB = edited == "b" ? from : "return inner<M>();";
        var inC = edited == "c" ? from : "return deepest<N>();";
        var program = new (string Name, string Text)[]
        {
            ("d", Deepest),
            ("c", "import app.d { deepest };\npub fn inner<const N: int>(): int { " + inC + " }\n"),
            ("b", "import app.c { inner };\npub fn outer<const M: int>(): int { " + inB + " }\n"),
            ("a", "import app.b { outer };\npub fn run(): int { return outer<0>(); }\n"),
        };
        EditSaysWhatAFreshCheckSays(program, edited, from, to);
    }

    [Theory]
    [InlineData("return M;", "return Deep<M>();")]
    [InlineData("return Deep<M>();", "return M;")]
    public void The_same_within_one_module(string from, string to)
    {
        var program = new (string Name, string Text)[]
        {
            ("d", Deepest.Replace("deepest", "Deep")),
            ("b", "import app.d { Deep };\nfn outer<const M: int>(): int { " + from + " }\npub fn run(): int { return outer<0>(); }\n"),
        };
        EditSaysWhatAFreshCheckSays(program, "b", from, to);
    }

    private static void EditSaysWhatAFreshCheckSays((string Name, string Text)[] program, string edited, string from, string to)
    {
        var carried = Build(program);
        var text = program.Single(m => m.Name == edited).Text.Replace(from, to);
        var fresh = Build(program.Select(m => m.Name == edited ? (m.Name, text) : m).ToArray());
        Assert.NotEqual(Said(fresh), Said(carried));
        var done = IncrementalCheck.Apply(carried.Comp, carried.Binding, carried.De, carried.Types, carried.Module(edited), text, "t");
        // where the edit is not taken in place, the editor checks the whole program anew
        Assert.True(done.Done, "fell back: " + done.Fallback);
        Assert.Equal(Said(fresh), Said(carried));
    }

    /// <summary>A length the program computes may be made of any function's body: with one, no edit
    /// is taken in place.</summary>
    [Fact]
    public void A_computed_length_takes_no_edit_in_place()
    {
        var program = new (string Name, string Text)[]
        {
            ("a", "pub const side = two();\nfn two(): int { return 2; }\n"),
            ("b", "import app.a { side };\npub fn f(): int { let x: ?int[side] = null; return 1; }\n"),
        };
        var carried = Build(program);
        var done = IncrementalCheck.Apply(carried.Comp, carried.Binding, carried.De, carried.Types, carried.Module("a"), program[0].Text.Replace("return 2;", "return 3;"), "t");
        Assert.False(done.Done);
    }

    /// <summary>A module that names a length is checked anew with the program; one that only
    /// declares constants takes an edit of a body by itself.</summary>
    [Fact]
    public void A_length_by_name_is_not_taken_in_place()
    {
        var program = new (string Name, string Text)[]
        {
            ("a", "pub const side = 2;\npub fn g(): int { return 1; }\n"),
            ("b", "import app.a { side };\npub fn f(): int { let x: int[side] = [1, 2]; return x.length(); }\n"),
        };
        var carried = Build(program);
        var inA = IncrementalCheck.Apply(carried.Comp, carried.Binding, carried.De, carried.Types, carried.Module("a"), program[0].Text.Replace("return 1;", "return 2;"), "t");
        Assert.True(inA.Done, "fell back: " + inA.Fallback);
        Assert.Equal(1, inA.Checked);
        var inB = IncrementalCheck.Apply(carried.Comp, carried.Binding, carried.De, inA.Types, carried.Module("b"), program[1].Text.Replace("return x.length();", "return 2;"), "t");
        Assert.False(inB.Done);
    }

    [Fact]
    public void A_function_that_becomes_a_constant_is_gone_and_the_constant_is_new()
    {
        var carried = Build(Program);
        var f = carried.Module("a").Members.LookupLocal("f");
        var text = Program[0].Text.Replace("pub fn f(p: P): int { return p.x; }", "pub let f = 1;");
        var done = IncrementalCheck.Apply(carried.Comp, carried.Binding, carried.De, carried.Types, carried.Module("a"), text, "t");
        Assert.True(done.Done, "fell back: " + done.Fallback);
        carried.Types = done.Types;
        var fresh = Build(Program.Select(m => m.Name == "a" ? (m.Name, text) : m).ToArray());
        Assert.Equal(Said(fresh), Said(carried));
        Assert.Equal(Sizes(fresh), Sizes(carried));
        Assert.NotSame(f, carried.Module("a").Members.LookupLocal("f"));
        Assert.IsType<GlobalSymbol>(carried.Module("a").Members.LookupLocal("f"));
    }

    [Fact]
    public void Two_declarations_that_swap_their_names_are_checked_as_the_swapped_program_is()
    {
        var swapped = Program[0].Text.Replace("pub fn f(p: P): int { return p.x; }", "pub fn TMP(p: P): int { return p.x; }")
            .Replace("pub fn g(p: P): int { return p.x + 1; }", "pub fn f(p: P): int { return p.x + 1; }")
            .Replace("pub fn TMP(", "pub fn g(");
        InPlace("a", swapped);
    }

    [Fact]
    public void Two_types_that_swap_their_names_are_checked_as_the_swapped_program_is()
    {
        var two = new (string, string)[] { ("a", "pub struct A { pub x: int }\npub struct B { pub y: string }\n"), ("b", "import app.a { A, B };\npub fn useA(a: A): int { return a.x; }\npub fn useB(b: B): string { return b.y; }\n") };
        var carried = Build(two);
        var a = carried.Module("a").Members.LookupLocal("A");
        var text = "pub struct B { pub x: int }\npub struct A { pub y: string }\n";
        var done = IncrementalCheck.Apply(carried.Comp, carried.Binding, carried.De, carried.Types, carried.Module("a"), text, "t");
        Assert.True(done.Done, "fell back: " + done.Fallback);
        carried.Types = done.Types;
        var fresh = Build(new (string, string)[] { ("a", text), two[1] });
        Assert.Equal(Said(fresh), Said(carried));
        Assert.Equal(Sizes(fresh), Sizes(carried));
        Assert.Same(a, carried.Module("a").Members.LookupLocal("A"));
    }

    [Fact]
    public void A_function_renamed_that_an_importer_names_is_a_message_of_the_resolver_and_the_program_is_checked_whole()
    {
        // b imports 'f' by name: with the name gone the resolver says so, which it cannot take back; the caller checks the whole program
        var carried = Build(Program);
        var text = Program[0].Text.Replace("pub fn f(p: P)", "pub fn h(p: P)");
        var done = IncrementalCheck.Apply(carried.Comp, carried.Binding, carried.De, carried.Types, carried.Module("a"), text, "t");
        Assert.Equal("the resolver says something of the new text", done.Fallback);
    }

    [Fact]
    public void A_module_declared_again_without_keeping_its_symbols_is_not_the_one_the_importers_hold()
    {
        // the control of the proofs above: they would pass as well if the symbols were new ones and nothing held the old
        var carried = Build(Program);
        var p = carried.Module("a").Members.LookupLocal("P");
        var text = Program[0].Text.Replace("pub x: int }", "pub x: int, pub y: string }");
        carried.Sm.Update(carried.Files["a"], text);
        var parsed = new Parser(carried.Sm, carried.Files["a"], new DiagnosticEngine(carried.Sm)).ParseModule();
        carried.Comp.Redeclare(carried.Module("a"), parsed, carried.Binding, keepSymbols: false);
        Assert.NotSame(p, carried.Module("a").Members.LookupLocal("P"));
    }

    [Fact]
    public void A_type_whose_interface_brings_another_keeps_the_block_written_for_it_and_the_edit_of_another_type_is_taken_in_place()
    {
        var basis = new (string, string)[]
        {
            ("a", "pub interface Shown :: [Display] { }\npub struct P :: Shown { pub x: int }\npub struct Q { pub y: int }\npub fn q(v: Q): int { return v.y; }\n"),
            ("b", "import app.a { P, Q, q };\npub fn user(v: Q): int { return q(v); }\n"),
        };
        var carried = Build(basis);
        var text = basis[0].Item2.Replace("pub y: int", "pub y: string").Replace("return v.y;", "return 1;");
        var done = IncrementalCheck.Apply(carried.Comp, carried.Binding, carried.De, carried.Types, carried.Module("a"), text, "t");
        Assert.True(done.Done, "fell back: " + done.Fallback);
        carried.Types = done.Types;
        var fresh = Build(new (string, string)[] { ("a", text), basis[1] });
        Assert.Equal(Said(fresh), Said(carried));
        Assert.Equal(Sizes(fresh), Sizes(carried));
    }

    private static readonly (string Name, string Text)[] Members =
    [
        ("a", "pub struct P { pub x: int }\nextend P { pub fn twice(): int { return this.x * 2; } }\n"),
        ("b", "import app.a { P };\npub fn make(): P { return P { x = 1 }; }\n"),
        ("c", "import app.b { make };\npub fn run(): int { return make().x + make().twice(); }\n"),
    ];

    private static void MembersEdit(string text)
    {
        var carried = Build(Members);
        var done = IncrementalCheck.Apply(carried.Comp, carried.Binding, carried.De, carried.Types, carried.Module("a"), text, "t");
        var fresh = Build(Members.Select(m => m.Name == "a" ? (m.Name, text) : m).ToArray());
        Assert.True(done.Done, "fell back: " + done.Fallback);
        carried.Types = done.Types;
        Assert.Equal(Said(fresh), Said(carried));
        Assert.Equal(Sizes(fresh), Sizes(carried));
    }

    [Fact]
    public void A_module_that_reaches_a_type_only_through_a_call_says_what_a_fresh_check_says_when_the_field_changes_its_type()
        => MembersEdit(Members[0].Text.Replace("pub x: int", "pub x: string").Replace("this.x * 2", "2"));

    [Fact]
    public void A_module_that_reaches_a_type_only_through_a_call_says_what_a_fresh_check_says_when_the_field_is_renamed()
        => MembersEdit(Members[0].Text.Replace("pub x: int", "pub z: int").Replace("this.x", "this.z"));

    private static readonly (string Name, string Text)[] Inside =
    [
        ("a", "pub struct P { pub x: int,\n    pub fn twice(): int { return this.x * 2; } }\n"),
        Members[1], Members[2],
    ];

    [Fact]
    public void A_module_that_reaches_a_type_only_through_a_call_says_what_a_fresh_check_says_when_a_method_in_the_body_changes_its_head()
    {
        var carried = Build(Inside);
        var text = Inside[0].Text.Replace("fn twice(): int", "fn twice(k: int): int");
        var done = IncrementalCheck.Apply(carried.Comp, carried.Binding, carried.De, carried.Types, carried.Module("a"), text, "t");
        Assert.True(done.Done, "fell back: " + done.Fallback);
        carried.Types = done.Types;
        var fresh = Build(Inside.Select(m => m.Name == "a" ? (m.Name, text) : m).ToArray());
        Assert.Equal(Said(fresh), Said(carried));
        Assert.Equal(Sizes(fresh), Sizes(carried));
        Assert.Contains("LYR-", Said(carried));      // c calls twice() with no argument: the edit gave it a message
    }

    [Fact]
    public void A_method_of_an_extend_block_of_a_type_of_the_module_that_changes_its_head_is_taken_in_place_and_c_says_what_a_fresh_check_says()
        => MembersEdit(Members[0].Text.Replace("fn twice(): int", "fn twice(k: int): int"));

    [Fact]
    public void A_block_that_reaches_a_type_of_another_module_is_checked_whole_for_the_reason_that_the_blocks_changed()
    {
        var basis = new (string, string)[]
        {
            ("a", "pub struct P { pub x: int }\n"),
            ("b", "import app.a { P };\nextend P { pub fn twice(): int { return this.x * 2; } }\n"),
        };
        var carried = Build(basis);
        var done = IncrementalCheck.Apply(carried.Comp, carried.Binding, carried.De, carried.Types, carried.Module("b"),
            basis[1].Item2.Replace("fn twice(): int", "fn twice(k: int): int"), "t");
        Assert.Equal("the extension blocks of the program changed", done.Fallback);
    }

    [Fact]
    public void The_blocks_of_the_registry_are_in_the_order_of_a_fresh_run_after_edits_of_declarations_and_blocks()
    {
        var basis = new (string, string)[]
        {
            ("a", "pub interface Shown :: [Display] { }\npub struct P :: Shown { pub x: int }\nextend P { pub fn twice(): int { return this.x * 2; } }\npub struct Q { pub y: int }\n"),
            ("b", "import app.a { P, Q };\nextend Q { pub fn one(): int { return 1; } }\n"),
        };
        string Order(Built b) => string.Join("\n", b.Comp.Extensions.Blocks.Select(x => x.Module.FullName + ":" + Lyric.Sema.NodeText.Of(x.Decl.Target)));
        string[] texts =
        [
            basis[0].Item2.Replace("pub y: int", "pub y: string"),
            basis[0].Item2.Replace("pub struct Q { pub y: int }\n", "pub struct R { pub z: int }\npub struct Q { pub y: int }\n"),
            basis[0].Item2,
        ];
        var carried = Build(basis);
        foreach (var text in texts)
        {
            var done = IncrementalCheck.Apply(carried.Comp, carried.Binding, carried.De, carried.Types, carried.Module("a"), text, "t");
            Assert.True(done.Done, "fell back: " + done.Fallback);
            carried.Types = done.Types;
            var fresh = Build(new (string, string)[] { ("a", text), basis[1] });
            Assert.Equal(Order(fresh), Order(carried));
        }
    }

    /// <summary>Takes each text in place after the other and says, after each, what a fresh check of the edited program says; none may fall back.</summary>
    private static void EachInPlaceAsFresh((string, string)[] basis, string module, params string[] texts)
    {
        var carried = Build(basis);
        foreach (var text in texts)
        {
            var done = IncrementalCheck.Apply(carried.Comp, carried.Binding, carried.De, carried.Types, carried.Module(module), text, "t");
            Assert.True(done.Done, "fell back: " + done.Fallback);
            carried.Types = done.Types;
            var fresh = Build(basis.Select(m => m.Item1 == module ? (m.Item1, text) : m).ToArray());
            Assert.True(Said(fresh) == Said(carried), $"after the edit to [{text}] (checked {done.Checked} of {done.Total}) a fresh check says\n{Said(fresh)}\nand the carried one\n{Said(carried)}");
            var (sf, sc) = (Sizes(fresh), Sizes(carried));
            Assert.True(sf.SequenceEqual(sc), $"after the edit to [{text}] sizes differ: {string.Join(", ", sf.Except(sc))} / {string.Join(", ", sc.Except(sf))}");
        }
    }

    [Fact]
    public void A_block_of_the_module_for_its_own_type_that_meets_a_blanket_block_of_another_is_said_where_a_fresh_check_says_it_and_is_gone_when_taken_back()
    {
        var shown = "pub interface Shown { fn zshow(): string; }\nextend<T> T :: Shown { fn zshow(): string { return \"any\"; } }\n";
        var plain = "import app.d { Shown };\npub struct P { pub x: int }\n";
        var twice = plain + "extend P :: Shown { fn zshow(): string { return \"p\"; } }\n";
        var basis = new (string, string)[] { ("d", shown), ("a", plain), ("b", "import app.a { P };\npub fn f(p: P): int { return p.x; }\n") };
        EachInPlaceAsFresh(basis, "a", twice, plain, twice, plain);
        // control: the fresh check does say something of the first, or the equality above proves nothing
        Assert.Contains("SEM0133", Said(Build(basis.Select(m => m.Item1 == "a" ? ("a", twice) : m).ToArray())));
    }

    [Fact]
    public void A_conformance_of_a_type_that_meets_a_blanket_block_of_another_module_is_said_where_a_fresh_check_says_it_and_is_gone_when_taken_back()
    {
        var shown = "pub interface Shown { fn zshow(): string; }\nextend<T> T :: Shown { fn zshow(): string { return \"any\"; } }\n";
        var plain = "import app.d { Shown };\npub struct P { pub x: int, pub fn zshow(): string { return \"p\"; } }\n";
        var twice = plain.Replace("struct P {", "struct P :: Shown {");
        var basis = new (string, string)[] { ("d", shown), ("a", plain), ("b", "import app.a { P };\npub fn f(p: P): int { return p.x; }\n") };
        EachInPlaceAsFresh(basis, "a", twice, plain, twice, plain);
    }

    [Fact]
    public void A_conformance_taken_from_a_type_is_said_in_the_module_that_uses_it_and_not_in_the_one_that_reaches_it_through_that()
    {
        var shown = "pub interface Shown { fn zshow(): string; }\n";
        var with = "import app.d { Shown };\npub struct P :: Shown { pub x: int, pub fn zshow(): string { return \"p\"; } }\n";
        var without = "import app.d { Shown };\npub struct P { pub x: int, pub fn zshow(): string { return \"p\"; } }\n";
        var b = "import app.a { P };\nimport app.d { Shown };\npub fn mk(): P { return P { x: 1 }; }\npub fn f<T :: Shown>(t: T): string { return t.zshow(); }\npub fn g(p: P): string { return f(p); }\n";
        var c = "import app.b { mk, g };\npub fn h(): string { return g(mk()); }\n";
        var basis = new (string, string)[] { ("d", shown), ("a", with), ("b", b), ("c", c) };
        EachInPlaceAsFresh(basis, "a", without, with, without);
        Assert.Contains("b.lyr", Said(Build(basis.Select(m => m.Item1 == "a" ? ("a", without) : m).ToArray())));
    }

    [Fact]
    public void A_module_declared_again_a_hundred_times_holds_the_files_it_held_after_the_first()
    {
        var text = "pub interface Shown :: [Display] { }\npub struct P :: Shown { pub x: int }\npub struct Q :: [Equatable] { pub y: int }\n";
        var carried = Build([("a", text), ("b", "import app.a { P };\npub fn f(p: P): int { return p.x; }\n")]);
        var variants = new[] { text, text.Replace("pub x: int", "pub x: int, pub w: int") };
        int Files() => carried.Sm.FileCount;
        var after = -1;
        for (var i = 0; i < 100; i++)
        {
            var done = IncrementalCheck.Apply(carried.Comp, carried.Binding, carried.De, carried.Types, carried.Module("a"), variants[i % 2], "t");
            Assert.True(done.Done, "fell back: " + done.Fallback);
            carried.Types = done.Types;
            if (i == 1) after = Files();
        }
        Assert.Equal(after, Files());
    }

    [Fact]
    public void A_member_that_is_not_there_is_unknown_and_one_that_is_private_is_not_visible_and_the_message_follows_the_edit()
    {
        var basis = new (string, string)[]
        {
            ("a", "pub struct P { pub x: int }\n"),
            ("b", "import app.a { P };\npub fn u(p: P): int { return p.hidden; }\n"),
        };
        string[] texts =
        [
            "pub struct P { pub x: int, hidden: int }\n",
            "pub struct P { pub x: int }\n",
            "pub struct P { pub x: int, hidden: string }\n",
            "pub struct P { pub x: int }\n",
        ];
        var carried = Build(basis);
        var said = new List<string>();
        foreach (var text in texts)
        {
            var done = IncrementalCheck.Apply(carried.Comp, carried.Binding, carried.De, carried.Types, carried.Module("a"), text, "t");
            Assert.True(done.Done, "fell back: " + done.Fallback);
            carried.Types = done.Types;
            var fresh = Build(new (string, string)[] { ("a", text), basis[1] });
            Assert.Equal(Said(fresh), Said(carried));
            said.Add(Said(carried));
        }
        // the cases are not alike: the message of b changes with the edit
        Assert.NotEqual(said[0], said[1]);
        Assert.Equal(said[1], said[3]);
    }

    [Fact]
    public void A_qualified_name_that_is_not_there_is_unknown_and_one_that_is_private_is_not_visible_and_the_message_follows_the_edit()
    {
        var basis = new (string, string)[]
        {
            ("a", "pub struct P { pub x: int }\n"),
            ("b", "import app.a;\npub fn t(): int { return app.a.hidden(); }\n"),
        };
        string[] texts = ["pub struct P { pub x: int }\nfn hidden(): int { return 1; }\n", "pub struct P { pub x: int }\n", "pub struct P { pub x: int }\nfn hidden(): int { return 1; }\n"];
        var carried = Build(basis);
        var said = new List<string>();
        foreach (var text in texts)
        {
            var done = IncrementalCheck.Apply(carried.Comp, carried.Binding, carried.De, carried.Types, carried.Module("a"), text, "t");
            Assert.True(done.Done, "fell back: " + done.Fallback);
            carried.Types = done.Types;
            Assert.Equal(Said(Build(new (string, string)[] { ("a", text), basis[1] })), Said(carried));
            said.Add(Said(carried));
        }
        // a name that is private is unknown from outside, as the one that is not there: the messages stay the same through the edits
        Assert.Equal(said[0], said[2]);
    }

    [Fact]
    public void A_declaration_the_resolver_rewrites_keeps_what_is_written_above_it_when_its_module_is_declared_again()
    {
        var basis = new (string, string)[]
        {
            ("a", "//! The module.\n\n/// The type.\npub struct Q :: [Equatable] { pub y: int }\n"),
            ("b", "import app.a { Q };\n/// Reads it.\npub fn f(q: Q): int { return q.y; }\n"),
        };
        var carried = Build(basis);
        var text = basis[0].Item2 + "/// Another.\npub fn g(): int { return 1; }\n";
        var done = IncrementalCheck.Apply(carried.Comp, carried.Binding, carried.De, carried.Types, carried.Module("a"), text, "t");
        Assert.True(done.Done, "fell back: " + done.Fallback);
        carried.Types = done.Types;
        var fresh = Build(new (string, string)[] { ("a", text), basis[1] });
        Assert.Equal(Said(fresh), Said(carried));
        Assert.DoesNotContain("'Q'", Said(carried));      // the documented type is not said to have no documentation
    }
    private const string Job = "pub var job: fn() -> void = () => { },";

    [Fact]
    public void An_edit_of_a_module_of_the_library_does_not_leave_the_rest_of_the_library_as_it_was()
    {
        var basis = new (string, string)[] { ("a", "import std.json { encode };\npub fn f(): int { return 1; }\n") };
        var carried = Build(basis);
        var codec = carried.Comp.Modules.Single(m => m.FullName == "std.codec");
        var text = carried.Sm.GetText(carried.Comp.AstOf(codec).Span.File) + "\npub fn zzNew(): int { return 1; }\n";
        var done = IncrementalCheck.Apply(carried.Comp, carried.Binding, carried.De, carried.Types, codec, text, "t");
        Assert.False(done.Done, "the modules that import the module of the library were not checked again");
    }

    /// <summary>The expansion of a default of the library for a type reads what the fields have: a change deep below a type (not in the interface of
    /// the module between) is the same as a fresh check says of the type's default.</summary>
    [Fact]
    public void The_debug_of_a_type_follows_a_change_two_modules_below_it_as_a_fresh_check_says()
    {
        var plain = "pub struct R { pub x: int }\n";
        var withJob = "pub struct R { pub x: int, " + Job + " }\n";
        var basis = new (string, string)[]
        {
            ("c", plain),
            ("b", "import app.c { R };\npub struct Q { pub r: R }\n"),
            ("a", "import app.b { Q };\npub struct P { pub q: Q }\npub fn show(p: P): string { return p.debug(); }\n"),
        };
        EachInPlaceAsFresh(basis, "c", withJob, plain, withJob, plain);
        // control: the fresh check does refuse the debug of the first, or the equality above proves nothing
        Assert.Contains("SEM0012", Said(Build(basis.Select(m => m.Item1 == "c" ? ("c", withJob) : m).ToArray())));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_bound_that_held_while_a_debug_was_still_to_be_tried_is_said_as_a_fresh_check_says_it_in_both_directions(bool onModuleLevel)
    {
        var plain = "pub class Work { pub n: int }\n";
        var withJob = "pub class Work { pub n: int, " + Job + " }\n";
        var printer = "pub class Printer<T :: [Debug]> { pub var item: ?T = null }\n";
        var holder = onModuleLevel
            ? "import app.w { Work };\nimport app.p { Printer };\nlet held: ?Printer<?Work> = null;\n"
            : "import app.w { Work };\nimport app.p { Printer };\npub class Holder { pub var printer: ?Printer<?Work> = null }\n";
        var basis = new (string, string)[] { ("w", plain), ("p", printer), ("h", holder) };
        EachInPlaceAsFresh(basis, "w", withJob, plain, withJob, plain);
        Assert.Contains("SEM0028", Said(Build(basis.Select(m => m.Item1 == "w" ? ("w", withJob) : m).ToArray())));
    }

    [Fact]
    public void A_debug_that_is_taken_back_is_refused_in_an_initializer_of_another_module_as_a_fresh_check_refuses_it()
    {
        var plain = "pub class Work { pub n: int }\n";
        var withJob = "pub class Work { pub n: int, " + Job + " }\n";
        var basis = new (string, string)[] { ("w", plain), ("h", "import app.w { Work };\npub let held = Work { }.debug();\n") };
        EachInPlaceAsFresh(basis, "w", withJob, plain, withJob, plain);
        Assert.Contains("SEM0012", Said(Build(basis.Select(m => m.Item1 == "w" ? ("w", withJob) : m).ToArray())));
    }
}
