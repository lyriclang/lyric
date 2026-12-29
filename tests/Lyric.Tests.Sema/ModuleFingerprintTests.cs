using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Sema;

/// <summary>
/// The fingerprint of a module: unchanged by what an importer cannot see (a body, a comment, a private function), changed by
/// every kind of change to what it can. Each kind has a factor of its own, and a test that leaves the factor out of the
/// fingerprint goes red: the property is not true by accident.
/// </summary>
public class ModuleFingerprintTests
{
    private const string Lib = """
        pub struct P { pub x: int, y: int }
        pub enum E { A, B(int) }
        pub interface I { fn m(): int; }
        pub fn f(a: int, b: P): int { return a; }
        pub fn g(): int { return 1; }
        pub let k: int = 1;
        pub type Al = int;
        private fn hidden(): int { return 1; }
        pub fn run(cb: fn(int) -> int): int { return 1; }
        pub fn note(v: int, @callerExpr(v) written: string = ""): int { return 1; }
        pub interface Cmp<Rhs = Self> { fn cmp(o: Rhs): int; }
        pub enum Mode { Read = 4, Write }
        pub enum Shape { Rect { w: int, h: int } }
        private struct Inner { x: int }
        pub struct Holder { private i: Inner }
        private type Hid = int;
        pub struct Sb { static let one: int = 1; }
        pub extend P { pub fn dbl(): int { return this.x * 2; } static let two = helper(); }
        private fn helper(): int { return 1; }
        pub struct Sh { static let one = helper(); }
        pub let one: bool = true;
        private const base = 1;
        pub const size = base * 2;
        pub struct Sc { const half = base; }
        pub inline fn twice(v: int): int { return v + v; }
        pub interface J { fn w(): int { return 1; } }
        pub interface Meta { fn count(): int { var n = 0; comptime for (f in fields<Self>()) { let _ = this.[f]; n += 1; } return n; } }
        """;

    private const string Use = """
        import app.lib { P, E, I, f, g, k, Al };
        fn use(): int {
            let p = P { x = 1, y = 2 };
            let a: Al = 3;
            return f(a, p) + g() + k;
        }
        """;

    /// <summary>What changes, the factor that is the reason, and whether the fingerprint says so.</summary>
    public static readonly (string Name, string From, string To, FingerprintFactors Factor)[] Changes =
    [
        ("a parameter's type", "fn f(a: int, b: P)", "fn f(a: int, b: int)", FingerprintFactors.Functions),
        ("a result type", "fn g(): int", "fn g(): bool", FingerprintFactors.Functions),
        ("a parameter added", "fn g()", "fn g(extra: int)", FingerprintFactors.Functions),
        ("a function's name", "pub fn g()", "pub fn h()", FingerprintFactors.Functions),
        ("a throws set", "fn g(): int {", "fn g(): int throws Error {", FingerprintFactors.Functions),
        ("a default of a parameter", "fn g()", "fn g(d: int = 4)", FingerprintFactors.Functions),
        ("a public field's type", "pub x: int", "pub x: bool", FingerprintFactors.Fields),
        ("a PRIVATE field's type", " y: int }", " y: bool }", FingerprintFactors.Fields),
        ("a private field added", " y: int }", " y: int, z: int }", FingerprintFactors.Fields),
        ("a variant added", "B(int) }", "B(int), C }", FingerprintFactors.Variants),
        ("a variant's payload", "B(int)", "B(bool)", FingerprintFactors.Variants),
        ("an interface member added", "fn m(): int; }", "fn m(): int; fn n(): int; }", FingerprintFactors.Interfaces),
        ("an interface member's type", "fn m(): int;", "fn m(): bool;", FingerprintFactors.Interfaces),
        ("a conformance in the head", "pub struct P {", "pub struct P :: [I] {", FingerprintFactors.Interfaces),
        ("the type of a let", "pub let k: int", "pub let k: bool", FingerprintFactors.Bindings),
        ("the target of an alias", "type Al = int", "type Al = bool", FingerprintFactors.Bindings),
        ("a visibility", "pub fn g()", "internal fn g()", FingerprintFactors.Visibility),
        ("a type parameter", "pub struct P {", "pub struct P<T> {", FingerprintFactors.Generics),
        ("what is passed on", "pub let k", "pub import std.core;\npub let k", FingerprintFactors.Reexports),
        ("a parameter taken as a place", "fn f(a: int, b: P)", "fn f(&a: int, b: P)", FingerprintFactors.Functions),
        ("an attribute of a parameter", "@callerExpr(v) written", "written", FingerprintFactors.Functions),
        ("a place in a function type", "cb: fn(int) -> int", "cb: fn(&int) -> int", FingerprintFactors.Functions),
        ("the ABI of a function type", "cb: fn(int) -> int", "cb: extern \"C\" fn(int) -> int", FingerprintFactors.Functions),
        ("the default of a type parameter", "Rhs = Self", "Rhs = int", FingerprintFactors.Generics),
        ("a type parameter's default taken away", "Rhs = Self", "Rhs", FingerprintFactors.Generics),
        ("the value of a variant", "Read = 4", "Read = 5", FingerprintFactors.Variants),
        ("an attribute of a variant", "Read = 4, Write", "Read = 4, @Deprecated Write", FingerprintFactors.Generics),
        ("a variable field of a struct variant", "Rect { w: int, h: int }", "Rect { var w: int, h: int }", FingerprintFactors.Variants),
        ("the default of a field of a struct variant", "Rect { w: int, h: int }", "Rect { w: int, h: int = 2 }", FingerprintFactors.Variants),
        ("a private type a visible one holds", "private struct Inner { x: int }", "private struct Inner { x: string }", FingerprintFactors.Fields),
        ("a private alias", "private type Hid = int;", "private type Hid = bool;", FingerprintFactors.Bindings),
        ("the type a static let of a struct finds, from a private function", "private fn helper(): int", "private fn helper(): string", FingerprintFactors.Bindings | FingerprintFactors.Extensions),
        ("an attribute of a static let", "static let one: int = 1;", "@Deprecated static let one: int = 1;", FingerprintFactors.Generics),
        ("a method of a block", "pub fn dbl(): int", "pub fn dbl(): bool", FingerprintFactors.Extensions),
        ("a block added", "pub let k", "extend P { fn tri(): int { return 3; } }\npub let k", FingerprintFactors.Extensions),
        ("a conformance block added", "pub let k", "extend P :: [I] { fn m(): int { return 1; } }\npub let k", FingerprintFactors.Extensions),
        ("a block without 'pub' too", "pub extend P {", "extend P {", FingerprintFactors.Extensions | FingerprintFactors.Visibility),
        ("the value of a static let, which is folded where it is read", "pub let k", "extend P { static let two: int = 2; }\npub let k", FingerprintFactors.Extensions),
        ("the body of an inline function", "return v + v;", "return v * 2;", FingerprintFactors.Bodies),
        ("a private constant a public one is made of", "const base = 1;", "const base = 3;", FingerprintFactors.Bindings),
        ("the body of a default that writes comptime code", "n += 1;", "n += 2;", FingerprintFactors.Bodies),
    ];

    /// <summary>What an importer cannot see.</summary>
    public static readonly (string Name, string From, string To)[] Unseen =
    [
        ("a body", "return a; }", "return a + 1; }"),
        ("the body of a method of a block", "this.x * 2", "this.x * 3"),
        ("the body of an ordinary default", "fn w(): int { return 1; }", "fn w(): int { return 2; }"),
        ("a comment", "pub fn g()", "// about g\npub fn g()"),
        ("layout", "pub fn g(): int { return 1; }", "pub  fn  g( ) : int\n{\n    return 1;\n}"),
        ("a private function", "private fn hidden(): int { return 1; }", "private fn hidden(x: bool): int { return 2; }"),
        ("a private function added", "pub let k", "private fn more(): int { return 3; }\npub let k"),
        ("the value of a let", "pub let k: int = 1", "pub let k: int = 2"),
    ];

    public static IEnumerable<object[]> ChangeCases => Changes.Select(c => new object[] { c.Name });
    public static IEnumerable<object[]> UnseenCases => Unseen.Select(c => new object[] { c.Name });

    private static (string Fingerprint, string Text, string[] UseSaid) Check(string lib, FingerprintFactors factors = FingerprintFactors.All)
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de) { ModuleLoader = StdlibLoader.ForRoot(Path.Combine(ScopedCheckTests.RepoRoot(), "stdlib5"), sm, de) };
        comp.AddModule(new Parser(sm, sm.AddVirtual("lib.lyr", lib), de).ParseModule(), "app.lib");
        var useFile = sm.AddVirtual("use.lyr", Use);
        comp.AddModule(new Parser(sm, useFile, de).ParseModule(), "app.use");
        var binding = comp.Resolve();
        var types = new TypeChecker(comp, binding, de).Check();
        var module = comp.Modules.Single(m => m.FullName == "app.lib");
        var said = de.SortedSnapshot().Where(d => d.Span.File == useFile).Select(d => $"{d.Code} {d.Message}").ToArray();
        return (ModuleFingerprint.Of(module, binding, types, "t", factors), ModuleFingerprint.Text(module, binding, types, "t", factors), said);
    }

    private static string Apply(string source, string from, string to)
    {
        Assert.Contains(from, source);
        return source.Replace(from, to);
    }

    [Theory]
    [MemberData(nameof(UnseenCases))]
    public void What_an_importer_cannot_see_leaves_the_fingerprint_as_it_was(string name)
    {
        var (_, from, to) = Unseen.Single(c => c.Name == name);
        Assert.Equal(Check(Lib).Fingerprint, Check(Apply(Lib, from, to)).Fingerprint);
    }

    [Theory]
    [MemberData(nameof(ChangeCases))]
    public void Every_kind_of_change_to_what_an_importer_sees_changes_the_fingerprint(string name)
    {
        var (_, from, to, factor) = Changes.Single(c => c.Name == name);
        var mutated = Apply(Lib, from, to);
        Assert.NotEqual(Check(Lib).Fingerprint, Check(mutated).Fingerprint);
    }

    [Theory]
    [MemberData(nameof(ChangeCases))]
    public void Without_its_factor_the_change_goes_unseen_and_the_test_above_would_be_red(string name)
    {
        // the control: the fingerprint that leaves the factor out says nothing of the change
        var (_, from, to, factor) = Changes.Single(c => c.Name == name);
        var rest = FingerprintFactors.All & ~factor;
        Assert.Equal(Check(Lib, rest).Fingerprint, Check(Apply(Lib, from, to), rest).Fingerprint);
    }

    [Fact]
    public void A_change_the_importer_notices_is_a_change_of_the_fingerprint()
    {
        // whenever the importer's own check says something different, the fingerprint is different — over every change
        var original = Check(Lib);
        var noticed = 0;
        foreach (var (name, from, to, _) in Changes)
        {
            var mutated = Check(Apply(Lib, from, to));
            if (mutated.UseSaid.SequenceEqual(original.UseSaid)) continue;
            noticed++;
            Assert.NotEqual(original.Fingerprint, mutated.Fingerprint);
        }
        foreach (var (name, from, to) in Unseen)
        {
            var mutated = Check(Apply(Lib, from, to));
            if (!mutated.UseSaid.SequenceEqual(original.UseSaid)) Assert.NotEqual(original.Fingerprint, mutated.Fingerprint);
        }
        Assert.True(noticed >= 5, "the importer notices some of the changes: " + noticed);
    }

    [Fact]
    public void A_length_written_by_a_name_is_written_by_it()
    {
        const string value = "\npub struct Ring<const N: int, const M: int> { pub items: int[N] }";
        Assert.Contains("int[N]", Check(Lib + value).Text);
        Assert.NotEqual(Check(Lib + value).Fingerprint, Check(Lib + value.Replace("int[N]", "int[M]")).Fingerprint);
        Assert.NotEqual(Check(Lib + value).Fingerprint, Check(Lib + value.Replace("int[N]", "int[]")).Fingerprint);
    }

    [Fact]
    public void A_static_let_without_a_written_type_has_the_type_the_checker_found_for_it()
    {
        var text = Check(Lib).Text;
        // the struct's and the extend block's constants, of the type 'helper' answers; not the module's 'one', which is a bool
        Assert.Contains("static let one: int", text);
        Assert.Contains("static let two: int", text);
        Assert.Contains("let one: bool", text);
        var changed = Check(Lib.Replace("private fn helper(): int { return 1; }", "private fn helper(): string { return \"\"; }")).Text;
        Assert.Contains("static let one: string", changed);
        Assert.Contains("static let two: string", changed);
        Assert.Contains("let one: bool", changed);
        // a type that could not be found is never left as a question mark
        Assert.DoesNotContain(": ?", text);
        Assert.DoesNotContain("unchecked", text);
    }

    [Fact]
    public void The_fingerprint_names_a_type_by_its_module()
    {
        var a = Check("pub struct P { x: int }\npub fn f(): P { return P { x = 1 }; }").Text;
        Assert.Contains("app.lib.P", a);
        Assert.Contains("toolchain t", a);
    }

    [Fact]
    public void The_toolchain_is_part_of_it()
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de) { ModuleLoader = StdlibLoader.ForRoot(Path.Combine(ScopedCheckTests.RepoRoot(), "stdlib5"), sm, de) };
        comp.AddModule(new Parser(sm, sm.AddVirtual("lib.lyr", Lib), de).ParseModule(), "app.lib");
        var binding = comp.Resolve();
        var types = new TypeChecker(comp, binding, de).Check();
        var module = comp.Modules.Single(m => m.FullName == "app.lib");
        Assert.NotEqual(ModuleFingerprint.Of(module, binding, types, "5.2.0"), ModuleFingerprint.Of(module, binding, types, "5.2.1"));
        Assert.Equal(32, ModuleFingerprint.Of(module, binding, types, "5.2.0").Length);
    }

    [Fact]
    public void What_a_check_named_is_what_its_references_say_not_what_the_module_imports()
    {
        // 'use' imports only 'mid'; 'mid' hands it a type of 'far'. Naming a member of it makes 'far' a thing the check read.
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de) { ModuleLoader = StdlibLoader.ForRoot(Path.Combine(ScopedCheckTests.RepoRoot(), "stdlib5"), sm, de) };
        void Add(string name, string text) => comp.AddModule(new Parser(sm, sm.AddVirtual(name + ".lyr", text), de).ParseModule(), "app." + name);
        Add("far", "pub struct Q { pub v: int }\n");
        Add("mid", "import app.far { Q };\npub fn make(): Q { return Q { v = 1 }; }\n");
        Add("names", "import app.mid { make };\npub fn n(): int { return make().v; }\n");
        Add("passes", "import app.mid { make };\npub fn p() { let q = make(); }\n");
        var types = new TypeChecker(comp, comp.Resolve(), de).Check();
        string[] Read(string name) => types.ReferencedModules(comp.Modules.Single(m => m.FullName == "app." + name)).Select(m => m.FullName).Order().ToArray();
        Assert.Equal(["app.far", "app.mid"], Read("names"));
        Assert.Contains("app.mid", Read("passes"));
        Assert.DoesNotContain("app.far", Read("passes"));     // passing a value on names nothing of its type
        Assert.Equal(["app.far"], Read("mid"));
    }

    [Fact]
    public void The_fingerprints_of_the_standard_library_are_the_same_in_two_runs_and_one_to_a_module()
    {
        string[] Run()
        {
            var sm = new SourceManager();
            var de = new DiagnosticEngine(sm);
            var comp = new Compilation(sm, de) { ModuleLoader = StdlibLoader.ForRoot(Path.Combine(ScopedCheckTests.RepoRoot(), "stdlib5"), sm, de) };
            comp.AddModule(new Parser(sm, sm.AddVirtual("main.lyr", "import std.fmt;\nimport std.collections;\nimport std.codec;\nimport std.io;\nfn main(): void { }"), de).ParseModule(), "main");
            var binding = comp.Resolve();
            var types = new TypeChecker(comp, binding, de).Check();
            return comp.Modules.OrderBy(m => m.FullName, StringComparer.Ordinal)
                .Select(m => m.FullName + " " + ModuleFingerprint.Of(m, binding, types, "t")).ToArray();
        }
        var first = Run();
        Assert.True(first.Length > 10, "the library is loaded: " + first.Length);
        Assert.Equal(first, Run());
        Assert.Equal(first.Length, first.Select(l => l.Split(' ')[1]).Distinct().Count());
    }

    private static (Compilation Comp, BindingResult Binding, TypeResult Types, string[] UseSaid) ThreeModules(string x)
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de) { ModuleLoader = StdlibLoader.ForRoot(Path.Combine(ScopedCheckTests.RepoRoot(), "stdlib5"), sm, de) };
        FileId Add(string name, string text)
        {
            var file = sm.AddVirtual(name + ".lyr", text);
            comp.AddModule(new Parser(sm, file, de).ParseModule(), "app." + name);
            return file;
        }
        Add("x", x);
        Add("far", "import app.x { S };\npub struct T { private s: S }\n");
        var use = Add("use", "import app.far { T };\npub fn u(t: T): int { let both = [t] * 2; return both.len(); }\n");
        var binding = comp.Resolve();
        var types = new TypeChecker(comp, binding, de).Check();
        return (comp, binding, types, de.SortedSnapshot().Where(d => d.Span.File == use).Select(d => d.Code).ToArray());
    }

    [Fact]
    public void A_change_two_modules_away_changes_the_importers_verdict_and_not_the_fingerprint_between()
    {
        // 'use' imports 'far', which holds a private field of a type of 'x'. Whether a copy of 'far.T' holds an object
        // depends on 'x.S', and the fingerprint of 'far' names that type and no more.
        var quiet = ThreeModules("pub struct S { pub a: int[] }\n");
        var loud = ThreeModules("pub struct S { pub a: int[], pub b: int }\n");
        string Far((Compilation Comp, BindingResult Binding, TypeResult Types, string[] UseSaid) r) =>
            ModuleFingerprint.Of(r.Comp.Modules.Single(m => m.FullName == "app.far"), r.Binding, r.Types, "t");
        Assert.Equal(Far(quiet), Far(loud));                  // the fingerprint of the middle one does not move
        // the verdict of the importer does move when x.S changes in a way that matters to it: a field that is no object makes
        // the copy cheap, one that is makes it a clone the check asks about
        var plain = ThreeModules("pub struct S { pub a: int }\n");
        Assert.NotEqual(quiet.UseSaid, plain.UseSaid);
        Assert.Equal(ModuleFingerprint.Of(plain.Comp.Modules.Single(m => m.FullName == "app.far"), plain.Binding, plain.Types, "t"), Far(quiet));

        // so the dependencies of 'use' have to reach 'x': the reference set alone stops at 'far'
        var use = quiet.Comp.Modules.Single(m => m.FullName == "app.use");
        Assert.DoesNotContain("app.x", quiet.Types.ReferencedModules(use).Select(m => m.FullName));
        Assert.Contains("app.x", ModuleFingerprint.Dependencies(use, quiet.Comp, quiet.Binding, quiet.Types));
        Assert.Equal(["app.x"], ModuleFingerprint.Mentions(quiet.Comp.Modules.Single(m => m.FullName == "app.far"), quiet.Binding, quiet.Types));
    }

    private static (Compilation Comp, BindingResult Binding, TypeResult Types) Program(params (string Name, string Text)[] modules)
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de) { ModuleLoader = StdlibLoader.ForRoot(Path.Combine(ScopedCheckTests.RepoRoot(), "stdlib5"), sm, de) };
        foreach (var (name, text) in modules)
            comp.AddModule(new Parser(sm, sm.AddVirtual(name + ".lyr", text), de).ParseModule(), "app." + name);
        var binding = comp.Resolve();
        return (comp, binding, new TypeChecker(comp, binding, de).Check());
    }

    private static string Of((Compilation Comp, BindingResult Binding, TypeResult Types) r, string module) =>
        ModuleFingerprint.Of(r.Comp.Modules.Single(m => m.FullName == "app." + module), r.Binding, r.Types, "t");

    private static string RegistryOf((Compilation Comp, BindingResult Binding, TypeResult Types) r) =>
        ModuleFingerprint.Registry(r.Comp, r.Binding, r.Types, "t");

    [Fact]
    public void The_value_of_a_let_is_read_by_the_check_only_through_a_macro_of_its_module()
    {
        // the check reads no value of a let: the evaluation of 'comptime' runs when the program is lowered. A macro is run when its importer is read,
        // by the interpreter, which fills the globals of the macro's module and runs what the macro calls: a module with a macro is hashed whole
        const string macro = "import std.syntax { Expr };\npub macro twice(e: Expr): Expr { return quote { #{e} + #{e} }; }\n";
        string Fp(string text) => Of(Program(("m", text)), "m");
        Assert.NotEqual(Fp(macro + "let seed: int = 1;\npub fn helper(): int { return seed; }\n"), Fp(macro + "let seed: int = 2;\npub fn helper(): int { return seed; }\n"));
        Assert.NotEqual(Fp(macro + "pub fn helper(): int { return 1; }\n"), Fp(macro + "pub fn helper(): int { return 2; }\n"));
        Assert.Equal(Fp("let seed: int = 1;\npub fn helper(): int { return seed; }\n"), Fp("let seed: int = 2;\npub fn helper(): int { return seed; }\n"));
        Assert.Equal(Fp("pub let seed: int = 1;\n"), Fp("pub let seed: int = 2;\n"));       // even a pub let: the check does not read it
        Assert.Equal(Fp(macro + "// c\nlet seed: int = 1;\n"), Fp(macro + "let   seed : int =  1 ;\n"));     // layout and comments are not text of the tree
    }

    [Fact]
    public void The_registry_changes_with_a_block_wherever_it_stands_and_not_with_a_body()
    {
        var a = ("a", "pub struct P { pub x: int }\n");
        var c = ("c", "pub fn c(): int { return 1; }\n");
        string b(string text) => "import app.a { P };\nextend P { fn t(): int { " + text + " } }\n";
        var baseline = Program(a, ("b", b("return 1;")), c);
        Assert.Equal(RegistryOf(baseline), RegistryOf(Program(a, ("b", b("return 2;")), c)));          // a body
        Assert.NotEqual(RegistryOf(baseline), RegistryOf(Program(a, ("b", b("return 1;").Replace("fn t(): int", "fn t(): bool")), c)));
        var withBlock = Program(a, ("b", b("return 1;")), ("c", "import app.a { P };\nextend P { fn u(): int { return 1; } }\n"));
        Assert.NotEqual(RegistryOf(baseline), RegistryOf(withBlock));    // a block in a module that does not import 'b'
        Assert.Equal(Of(baseline, "a"), Of(withBlock, "a"));              // ... which the fingerprint of 'a' does not see: the registry's is the one that does
        Assert.Equal(RegistryOf(baseline), RegistryOf(Program(a, c, ("b", b("return 1;")))));       // in no order
    }

    [Fact]
    public void A_module_with_a_macro_depends_on_the_whole_of_what_the_macro_calls()
    {
        const string macro = "import std.syntax { Expr };\nimport app.helper { f };\npub macro twice(e: Expr): Expr { let n = f(); return quote { #{e} + #{e} }; }\n";
        const string user = "import app.mac { twice };\npub fn u(): int { return twice!(1); }\n";
        (string Mac, string User) Fps(string deepBody, FingerprintFactors factors = FingerprintFactors.All)
        {
            var r = Program(("deep", "pub fn g(): int { " + deepBody + " }\n"), ("helper", "import app.deep { g };\npub fn f(): int { return g(); }\n"), ("mac", macro), ("use", user));
            return (ModuleFingerprint.Of(r.Comp.Modules.Single(m => m.FullName == "app.mac"), r.Binding, r.Types, "t", factors),
                    ModuleFingerprint.Of(r.Comp.Modules.Single(m => m.FullName == "app.use"), r.Binding, r.Types, "t", factors));
        }
        var (macA, useA) = Fps("return 1;");
        var (macB, useB) = Fps("return 2;");
        Assert.NotEqual(macA, macB);                 // a body two modules away, called by the macro
        Assert.Equal(useA, useB);                    // the user of the macro does not carry it: its own dependencies do (the macro module's)
        // the control: without the factor the macro module does not see it, and the test above would be red
        var rest = FingerprintFactors.All & ~FingerprintFactors.MacroClosure;
        Assert.Equal(Fps("return 1;", rest).Mac, Fps("return 2;", rest).Mac);
    }

    [Fact]
    public void The_value_of_a_static_let_is_part_of_the_interface()
    {
        string Fp(int value) => Of(Program(("a", "pub struct P { pub x: int }\nextend P { static let two: int = " + value + "; }\n")), "a");
        Assert.NotEqual(Fp(2), Fp(3));        // folded where it is read, and read by the check of the constants that name it
    }
}
