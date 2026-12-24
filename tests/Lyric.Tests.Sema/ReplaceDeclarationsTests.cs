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
            b.Comp.AddModule(new Parser(b.Sm, file, b.De).ParseModule(), "app." + name);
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
}
