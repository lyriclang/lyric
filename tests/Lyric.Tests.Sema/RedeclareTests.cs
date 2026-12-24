using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Sema;

/// <summary>
/// A module declared again from a text whose declarations differ keeps the symbols of the names it still declares: what holds them holds them still, and
/// the types and signatures that were made of them are not made of anything else.
/// </summary>
public class RedeclareTests
{
    private static readonly (string Name, string Text)[] Program =
    [
        ("a", "pub struct P { pub x: int }\npub fn f(p: P): int { return p.x; }\npub enum E { One, Two { n: int } }\npub interface I { type Out; fn m(): int; }\n"),
        ("b", "import app.a { P, f };\npub fn make(): P { return P { x = 1 }; }\npub fn take(p: P): int { return f(p); }\n"),
        ("c", "import app.b { make, take };\npub fn run(): int { return take(make()); }\n"),
    ];

    private sealed class Built
    {
        public SourceManager Sm = null!;
        public DiagnosticEngine De = null!;
        public Compilation Comp = null!;
        public BindingResult Binding = null!;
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
        return b;
    }

    /// <summary>Every symbol the module's tables hold, by the path of names that leads to it.</summary>
    private static Dictionary<string, Symbol> SymbolsOf(ModuleSymbol module)
    {
        var all = new Dictionary<string, Symbol>();
        void Visit(string path, Symbol s)
        {
            var key = path + "/" + s.GetType().Name + ":" + s.Name;
            for (var k = 2; !all.TryAdd(key, s); k++) key = path + "/" + s.GetType().Name + ":" + s.Name + "#" + k;
            switch (s)
            {
                case TypeSymbol t when t.Declaration is not null:
                    foreach (var g in t.Generics) Visit(key, g);
                    foreach (var m in t.Members.Symbols) Visit(key, m);
                    break;
                case FunctionSymbol f:
                    foreach (var g in f.Generics) Visit(key, g);
                    break;
                case EnumVariantSymbol v:
                    foreach (var field in v.Fields) Visit(key, field);
                    break;
            }
        }
        foreach (var s in module.Members.Symbols) Visit("", s);
        return all;
    }

    private static string Said(Built b) => string.Join("\n", b.De.SortedSnapshot().Select(d => $"{d.Code} {b.Sm.GetPath(d.Span.File)}:{b.Sm.LocateStart(d.Span).Line} {d.Message}"));

    private static void Redeclare(Built b, string module, string text, bool keep = true)
    {
        var file = b.Files[module];
        b.Sm.Update(file, text);
        var parsed = new Parser(b.Sm, file, b.De).ParseModule();
        b.Comp.Redeclare(b.Module(module), parsed, b.Binding, keep);
    }

    private static IEnumerable<string> Kept(Dictionary<string, Symbol> before, Dictionary<string, Symbol> after) =>
        before.Keys.Intersect(after.Keys).Where(k => ReferenceEquals(before[k], after[k]));

    [Fact]
    public void A_module_declared_again_from_the_same_text_has_every_symbol_it_had()
    {
        var b = Build(Program);
        var before = SymbolsOf(b.Module("a"));
        var said = Said(b);
        Assert.NotEmpty(before);
        Redeclare(b, "a", Program[0].Text);
        var after = SymbolsOf(b.Module("a"));
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        Assert.True(before.Keys.All(k => ReferenceEquals(before[k], after[k])));
        Assert.Equal(said, Said(b));
    }

    [Fact]
    public void A_type_whose_fields_changed_is_the_type_it_was()
    {
        var b = Build(Program);
        var before = SymbolsOf(b.Module("a"));
        var p = (TypeSymbol)b.Module("a").Members.LookupLocal("P")!;
        var f = b.Module("a").Members.LookupLocal("f")!;
        Redeclare(b, "a", Program[0].Text.Replace("pub x: int }", "pub x: int, pub y: string }"));
        var after = SymbolsOf(b.Module("a"));
        Assert.Same(p, b.Module("a").Members.LookupLocal("P"));
        Assert.Same(f, b.Module("a").Members.LookupLocal("f"));
        Assert.NotNull(p.Members.LookupLocal("y"));
        Assert.Contains("/TypeSymbol:P/FieldSymbol:x", Kept(before, after));
        Assert.DoesNotContain("/TypeSymbol:P/FieldSymbol:y", before.Keys);
        // the declaration the symbol stands for is the one of the new tree
        Assert.Contains(p.Declaration, b.Comp.AstOf(b.Module("a")).Declarations);
        // the other modules still name that type: their imports hold the same object
        var named = b.Binding.Resolve(b.Comp.AstOf(b.Module("b")).Declarations.OfType<AST.FunctionDecl>().First(d => d.Name == "make").ReturnType!);
        Assert.Same(p, named is ImportBindingSymbol import ? import.Target : named);
    }

    [Fact]
    public void Without_taking_the_symbols_again_the_same_edit_makes_every_symbol_anew()
    {
        var b = Build(Program);
        var p = b.Module("a").Members.LookupLocal("P");
        Redeclare(b, "a", Program[0].Text.Replace("pub x: int }", "pub x: int, pub y: string }"), keep: false);
        Assert.NotSame(p, b.Module("a").Members.LookupLocal("P"));
    }

    [Fact]
    public void A_function_whose_header_changed_is_a_symbol_of_its_own_and_one_whose_header_did_not_is_not()
    {
        var b = Build(Program);
        var f = b.Module("a").Members.LookupLocal("f");
        Redeclare(b, "a", Program[0].Text.Replace("fn f(p: P): int { return p.x; }", "fn f(p: P, k: int): int { return p.x; }"));
        Assert.NotSame(f, b.Module("a").Members.LookupLocal("f"));
        var g = b.Module("a").Members.LookupLocal("f");
        Redeclare(b, "a", Program[0].Text.Replace("fn f(p: P): int { return p.x; }", "fn f(p: P, k: int): int { return p.x + k; }"));
        Assert.Same(g, b.Module("a").Members.LookupLocal("f"));
    }

    // what a module declared again has, as the whole program written with that module has it
    private static void SameAsWhole(string module, string text)
    {
        var again = Build(Program);
        Redeclare(again, module, text);
        var whole = Build([.. Program.Select(m => m.Name == module ? (m.Name, text) : m)]);
        Assert.Equal(whole.Binding.Count, again.Binding.Count);
        Assert.Equal(whole.Comp.Extensions.Blocks.Count, again.Comp.Extensions.Blocks.Count);
        Assert.Equal(Said(whole), Said(again));
        foreach (var m in whole.Comp.Modules.Where(m => m.FullName.StartsWith("app.")))
            Assert.Equal(SymbolsOf(m).Keys.Order(), SymbolsOf(again.Comp.Modules.Single(x => x.FullName == m.FullName)).Keys.Order());
        foreach (var block in whole.Comp.Extensions.Blocks.Where(b => b.Module.FullName.StartsWith("app.")))
        {
            var theirs = again.Comp.Extensions.Blocks.Single(b => b.Module.FullName == block.Module.FullName && NodeText.Of(b.Decl) == NodeText.Of(block.Decl));
            Assert.Equal(block.Target?.Name, theirs.Target?.Name);
        }
    }

    [Fact]
    public void A_module_declared_again_is_resolved_as_the_program_written_with_it_is()
    {
        SameAsWhole("a", Program[0].Text + "extend P { pub fn twice(): int { return this.x * 2; } }\n");
        SameAsWhole("a", Program[0].Text.Replace("pub x: int }", "pub x: int, pub y: string }"));
        SameAsWhole("a", Program[0].Text.Replace("One, Two { n: int }", "One, Two { n: int }, Three").Replace("type Out;", "type Out; type Other;"));
        SameAsWhole("b", Program[1].Text + "extend P { pub fn thrice(): int { return this.x * 3; } }\n");
        SameAsWhole("c", Program[2].Text + "pub fn more(): int { return take(make()) + 1; }\n");
    }

    [Fact]
    public void A_module_declared_again_twice_is_declared_once()
    {
        var b = Build([Program[0], Program[1], Program[2], ("d", "extend app.a.P { pub fn twice(): int { return this.x * 2; } }\n")]);
        var blocks = b.Comp.Extensions.Blocks.Count;
        var count = b.Binding.Count;
        for (var i = 0; i < 3; i++) Redeclare(b, "d", b.Sm.GetText(b.Files["d"]) + "\n");
        Assert.Equal(blocks, b.Comp.Extensions.Blocks.Count);
        Assert.Equal(count, b.Binding.Count);
    }

    [Fact]
    public void A_name_that_is_gone_is_gone_and_a_new_name_is_new()
    {
        var b = Build(Program);
        Redeclare(b, "a", Program[0].Text.Replace("pub fn f(p: P): int { return p.x; }", "pub fn g(p: P): int { return p.x; }"));
        Assert.Null(b.Module("a").Members.LookupLocal("f"));
        Assert.NotNull(b.Module("a").Members.LookupLocal("g"));
    }
}
