using Lyric.AST;
using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Xunit;

namespace Lyric.Tests.Resolver;

/// <summary>
/// Direct assertions against the resolver contract: the symbol structure, cross-module imports, cycles
/// and type name bindings in the <see cref="BindingResult"/>.
/// </summary>
public class ResolverTests
{
    private static (Compilation comp, DiagnosticEngine de, BindingResult binding) Resolve(
        params (string name, string source)[] files)
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de);
        foreach (var (name, source) in files)
        {
            var id = sm.AddVirtual(name + ".lyr", source);
            comp.AddModule(new Parser(sm, id, de).ParseModule(), name);
        }
        return (comp, de, comp.Resolve());
    }

    // --- declarations ---

    [Fact]
    public void Top_level_symbols_are_declared()
    {
        var (comp, de, _) = Resolve(("m", "struct Point { x: int, } fn f(): int { return 0; } let g = 1;"));
        Assert.False(de.HasErrors);
        var m = comp.Modules[0];
        Assert.IsType<TypeSymbol>(m.Members.LookupLocal("Point"));
        Assert.IsType<FunctionSymbol>(m.Members.LookupLocal("f"));
        Assert.IsType<GlobalSymbol>(m.Members.LookupLocal("g"));
    }

    [Fact]
    public void Type_members_live_in_the_type_scope()
    {
        var (comp, _, _) = Resolve(("m", "struct P { x: int, fn go(): int { return this.x; } }"));
        var p = Assert.IsType<TypeSymbol>(comp.Modules[0].Members.LookupLocal("P"));
        Assert.IsType<FieldSymbol>(p.Members.LookupLocal("x"));
        Assert.IsType<FunctionSymbol>(p.Members.LookupLocal("go"));
    }

    [Fact]
    public void Duplicate_top_level_declaration_reports()
    {
        // A function beside a TYPE of the same name: one module scope, one name, and nothing to
        // tell them apart — a call site could not choose, because only one of them is callable.
        var (_, de, _) = Resolve(("m", "fn f(): int { return 0; } struct f { x: int, }"));
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-RES0001");
    }

    [Fact]
    public void Two_functions_of_one_name_are_an_overload_set()
    {
        // Since 3.0 the resolver keeps both and the name answers with a SET. Whether the two can
        // actually be told apart is a question about their parameter TYPES, which this pass does
        // not know — the sema asks it (LYR-SEM0085).
        var (comp, de, _) = Resolve(("m", "fn f(): int { return 0; } fn f(n: int): int { return n; }"));

        Assert.DoesNotContain(de.Diagnostics, d => d.Code == "LYR-RES0001");
        Assert.Equal(2, comp.Modules[0].Members.OverloadsLocal("f").Count);
    }

    /// <summary>The word as written; no word is the module's for the 4.x tools this compilation
    /// stands for (Lyric 5 reads it as 'internal', design/v5/spec/07 V2).</summary>
    [Fact]
    public void Visibility_is_captured()
    {
        var (comp, _, _) = Resolve(("m", "pub fn a(): int { return 0; } fn b(): int { return 0; } "
                                         + "internal fn c(): int { return 0; } private fn d(): int { return 0; }"));
        var m = comp.Modules[0];
        Assert.Equal(Visibility.Public, ((FunctionSymbol)m.Members.LookupLocal("a")!).Visibility);
        Assert.Equal(Visibility.Internal, ((FunctionSymbol)m.Members.LookupLocal("b")!).Visibility);
        Assert.Equal(Visibility.Internal, ((FunctionSymbol)m.Members.LookupLocal("c")!).Visibility);
        Assert.Equal(Visibility.Private, ((FunctionSymbol)m.Members.LookupLocal("d")!).Visibility);
    }

    // --- type name binding through the BindingResult ---

    [Fact]
    public void Builtin_and_local_type_names_bind()
    {
        var (comp, de, binding) = Resolve(("m", "struct S { x: int, y: S, }"));
        Assert.False(de.HasErrors);
        var s = (TypeSymbol)comp.Modules[0].Members.LookupLocal("S")!;
        var decl = (StructDecl)s.Declaration!;
        var xType = ((FieldDecl)decl.Members[0]).Type; // int
        var yType = ((FieldDecl)decl.Members[1]).Type; // S

        var xSym = Assert.IsType<TypeSymbol>(binding.Resolve(xType));
        Assert.Equal(TypeSymbolKind.Builtin, xSym.Kind);
        Assert.Equal("int", xSym.Name);
        Assert.Same(s, binding.Resolve(yType)); // 'y: S' binds to the S symbol
    }

    [Fact]
    public void Unknown_type_reports_and_binds_error()
    {
        var (comp, de, binding) = Resolve(("m", "struct W { thing: Nope, }"));
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-RES0002");
        var w = (TypeSymbol)comp.Modules[0].Members.LookupLocal("W")!;
        var t = ((FieldDecl)((StructDecl)w.Declaration!).Members[0]).Type;
        Assert.IsType<ErrorSymbol>(binding.Resolve(t));
    }

    // --- imports: cross-module and external ---

    [Fact]
    public void Selective_import_binds_to_real_symbol_across_modules()
    {
        var (comp, de, _) = Resolve(
            ("lib", "pub fn greet(): int { return 0; }"),
            ("app", "import lib { greet }; fn main(): int { return 0; }"));
        Assert.False(de.HasErrors);
        var app = comp.Modules.First(m => m.FullName == "app");
        var ib = Assert.IsType<ImportBindingSymbol>(app.Members.LookupLocal("greet"));
        Assert.IsType<FunctionSymbol>(ib.Target);
    }

    [Fact]
    public void Namespace_import_of_external_module_is_opaque()
    {
        var (comp, _, _) = Resolve(("m", "import std.io; fn main(): int { return 0; }"));
        Assert.IsType<ExternalSymbol>(comp.Modules[0].Members.LookupLocal("io")); // std.io is not in the compilation
    }

    [Fact]
    public void Import_of_missing_or_private_symbol_reports()
    {
        var (_, missing, _) = Resolve(
            ("lib", "pub fn a(): int { return 0; }"),
            ("app", "import lib { nope };"));
        Assert.Contains(missing.Diagnostics, d => d.Code == "LYR-RES0004");

        var (_, priv, _) = Resolve(
            ("lib", "fn secret(): int { return 0; }"),
            ("app", "import lib { secret };"));
        Assert.Contains(priv.Diagnostics, d => d.Code == "LYR-RES0009");
    }

    [Fact]
    public void Import_cycle_is_detected()
    {
        var (_, de, _) = Resolve(("a", "import b;"), ("b", "import a;"));
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-RES0005");
    }

    [Fact]
    public void Duplicate_type_parameters_emit_RES0001()
    {
        var (_, sErr, _) = Resolve(("m", "struct Pair<T, T> { a: T }"));
        Assert.Contains(sErr.Diagnostics, d => d.Code == "LYR-RES0001" && d.Message.Contains("T"));

        var (_, fErr, _) = Resolve(("m", "fn id<T, T>(x: T): T { return x; }"));
        Assert.Contains(fErr.Diagnostics, d => d.Code == "LYR-RES0001" && d.Message.Contains("T"));
    }

    [Fact]
    public void Grouped_import_tree_resolves_members_submodules_and_self_leaves()
    {
        var (comp, de, _) = Resolve(
            ("app.helpers", "pub fn greet(): int { return 1; }"),
            ("app.helpers.math", "pub fn add(a: int, b: int): int { return a + b; }"),
            ("app.sub", "pub fn ping(): int { return 7; }"),
            ("app.main", """
                import self { helpers { self, greet, math { add, self as m } }, sub };
                fn main(): int { return 0; }
                """));
        Assert.False(de.HasErrors, string.Join("\n", de.Diagnostics.Select(d => d.Message)));
        var main = comp.Modules.First(m => m.FullName == "app.main");
        Assert.IsType<ModuleSymbol>(Assert.IsType<ImportBindingSymbol>(main.Members.LookupLocal("helpers")).Target);
        Assert.IsType<FunctionSymbol>(Assert.IsType<ImportBindingSymbol>(main.Members.LookupLocal("greet")).Target);
        Assert.IsType<FunctionSymbol>(Assert.IsType<ImportBindingSymbol>(main.Members.LookupLocal("add")).Target);
        Assert.IsType<ModuleSymbol>(Assert.IsType<ImportBindingSymbol>(main.Members.LookupLocal("m")).Target);
        Assert.IsType<ModuleSymbol>(Assert.IsType<ImportBindingSymbol>(main.Members.LookupLocal("sub")).Target);
    }

    [Fact]
    public void Self_prefix_without_package_root_reports_RES0003()
    {
        var (_, de, _) = Resolve(("main", "import self.util { greet };"));
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-RES0003");
    }

    [Fact]
    public void Grouped_import_pub_reexport_and_cycle_detection()
    {
        var (comp, de, _) = Resolve(
            ("app.inner", "pub fn val(): int { return 9; } fn hidden(): int { return 0; }"),
            ("app.facade", "pub import self { inner { val, self as innerMod } };"),
            ("app.main", "import app.facade { val, innerMod };"));
        Assert.False(de.HasErrors, string.Join("\n", de.Diagnostics.Select(d => d.Message)));
        var main = comp.Modules.First(m => m.FullName == "app.main");
        Assert.IsType<FunctionSymbol>(Assert.IsType<ImportBindingSymbol>(main.Members.LookupLocal("val")).Target);
        Assert.IsType<ModuleSymbol>(Assert.IsType<ImportBindingSymbol>(main.Members.LookupLocal("innerMod")).Target);

        var (_, privDe, _) = Resolve(
            ("app.inner", "fn hidden(): int { return 0; }"),
            ("app.facade", "pub import self { inner { hidden } };"));
        Assert.Contains(privDe.Diagnostics, d => d.Code == "LYR-RES0010");

        var (_, cycDe, _) = Resolve(
            ("app.a", "import self { b { x } }; pub fn y(): int { return 1; }"),
            ("app.b", "import self { a { y } }; pub fn x(): int { return 2; }"));
        Assert.Contains(cycDe.Diagnostics, d => d.Code == "LYR-RES0005");
    }

    [Fact]
    public void Local_block_imports_load_target_modules_and_detect_cycles()
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de)
        {
            ModuleLoader = path =>
            {
                var name = string.Join('.', path);
                if (name == "app.helper")
                {
                    var hid = sm.AddVirtual("helper.lyr", "pub fn val(): int { return 7; }");
                    return new LoadedModule(new Parser(sm, hid, de).ParseModule(), false, new DocumentationTable());
                }
                if (name == "app.sub")
                {
                    var sid = sm.AddVirtual("sub.lyr", "import app.leaf;\npub fn get(): int { return leaf.n(); }");
                    return new LoadedModule(new Parser(sm, sid, de).ParseModule(), false, new DocumentationTable());
                }
                if (name == "app.leaf")
                {
                    var lid = sm.AddVirtual("leaf.lyr", "pub fn n(): int { return 9; }");
                    return new LoadedModule(new Parser(sm, lid, de).ParseModule(), false, new DocumentationTable());
                }
                return null;
            },
        };
        var mainId = sm.AddVirtual("main.lyr", """
            let fnFromGlobal: fn() -> int = () => {
                import self.helper { val };
                return val();
            };

            fn main(): int {
                import self.sub { get };
                return get();
            }
            """);
        comp.AddModule(new Parser(sm, mainId, de).ParseModule(), "app.main");
        comp.Resolve();
        Assert.False(de.HasErrors, string.Join("\n", de.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.NotNull(comp.FindModule(["app", "helper"]));
        Assert.NotNull(comp.FindModule(["app", "sub"]));
        Assert.NotNull(comp.FindModule(["app", "leaf"]));

        var (_, cycDe, _) = Resolve(
            ("a", "fn f(): void { import b; }"),
            ("b", "import a;"));
        Assert.Contains(cycDe.Diagnostics, d => d.Code == "LYR-RES0005");
    }

    // --- robustness ---

    [Theory]
    [InlineData("")]
    [InlineData("import ;")]
    [InlineData("struct { }")]
    [InlineData("fn (): int")]
    public void Resolver_never_throws_on_garbage(string source)
    {
        Assert.Null(Record.Exception(() => Resolve(("m", source))));
    }
}
