using Lyric.AST;
using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;
using Xunit;

namespace Lyric.Tests.Sema;

/// <summary>
/// Generics, the foundation: type parameters resolve (no RES0002 any more), generic instances
/// substitute member types (Stack&lt;int&gt;.value becomes int), members on a type parameter T come
/// exclusively from its constraints, and the arity is checked.
/// </summary>
public class GenericsTests
{
    // Shared definitions; every test appends its own code. The prelude functions have no let bindings, so
    // they do not disturb LastInit.
    private const string Prelude = """
        struct Box<T> { value: T }
        struct Vec<T> { items: T[] }
        interface Show { fn show(): string; }
        interface Ord { fn cmp(o: int): int; }
        struct Num :: [Ord] { n: int, fn cmp(o: int): int { return this.n - o; } }
        struct Plain { x: int }
        struct Sorted<T :: [Ord]> { item: T }
        fn ident<T>(x: T): T { return x; }
        fn firstOf<T>(xs: T[]): T { return xs[0]; }
        fn needOrd<T :: [Ord]>(a: T): T { return a; }
        """;

    private static (TypeResult types, DiagnosticEngine de, Module module) Check(string source)
    {
        var sm = new SourceManager();
        var id = sm.AddVirtual("test.lyr", source);
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de);
        var module = new Parser(sm, id, de).ParseModule();
        comp.AddModule(module);
        var binding = comp.Resolve();
        var types = new TypeChecker(comp, binding, de).Check();
        return (types, de, module);
    }

    // ------------------------------------------------------------------ not a function value

    [Fact]
    public void A_generic_function_is_not_a_value()
    {
        // 'let f = ident;' used to bind f as 'fn(T) -> T' and explode at the USE with a cascade
        // about a 'T' nobody wrote ("cannot assign 'T' to 'int'", and its mirror). §8.1: fn
        // values are monomorphic, so the refusal belongs at the expression, in one sentence.
        var (_, de, _) = Check(Prelude + """

            fn main(): int {
                let f = ident;
                return 0;
            }
            """);

        var error = Assert.Single(de.Diagnostics, d => d.Severity == Severity.Error);
        Assert.Equal("LYR-SEM0052", error.Code);
        Assert.Contains("ident", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_generic_function_as_an_argument_is_refused_too()
    {
        var (_, de, _) = Check(Prelude + """

            fn applyOnce(f: fn(int) -> int, v: int): int { return f(v); }

            fn main(): int {
                return applyOnce(ident, 2);
            }
            """);

        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0052");
    }

    [Fact]
    public void The_callee_position_is_untouched()
    {
        var (_, de, _) = Check(Prelude + """

            fn main(): int {
                return ident(1);
            }
            """);

        Assert.False(de.HasErrors);
    }

    private static DiagnosticEngine CheckWithLibrary(string mainSource)
    {
        var sm = new SourceManager();
        var libId = sm.AddVirtual("m.lyr", "pub fn ident<T>(x: T): T { return x; }\n");
        var mainId = sm.AddVirtual("test.lyr", mainSource);
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de);
        comp.AddModule(new Parser(sm, libId, de).ParseModule(), "m");
        comp.AddModule(new Parser(sm, mainId, de).ParseModule());
        var binding = comp.Resolve();
        new TypeChecker(comp, binding, de).Check();
        return de;
    }

    [Fact]
    public void A_generic_function_reached_through_its_module_is_not_a_value_either()
    {
        // The unqualified refusal landed with 3.6.0; the QUALIFIED path went through
        // MemberOfModule and handed out the unsubstituted type anyway — the same disease, one
        // door further, ending as an IR0001 about a lowering limit that is really a language
        // rule. Found by the 3.6.0 sweep.
        var de = CheckWithLibrary("""
            import m;

            fn main(): int {
                let f = m.ident;
                return 0;
            }
            """);

        var error = Assert.Single(de.Diagnostics, d => d.Severity == Severity.Error);
        Assert.Equal("LYR-SEM0052", error.Code);
        Assert.Contains("ident", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_generic_function_called_through_its_module_is_untouched()
    {
        var de = CheckWithLibrary("""
            import m;

            fn main(): int {
                return m.ident(5);
            }
            """);

        Assert.False(de.HasErrors,
            string.Join("\n", de.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    private static List<BindingStmt> Bindings(IEnumerable<Stmt> stmts)
    {
        var acc = new List<BindingStmt>();
        void Walk(IEnumerable<Stmt> ss)
        {
            foreach (var s in ss)
                switch (s)
                {
                    case BindingStmt b: acc.Add(b); break;
                    case Block bl: Walk(bl.Statements); break;
                    case IfStmt i: Walk(i.Then.Statements); if (i.Else is Block eb) Walk(eb.Statements); break;
                }
        }
        Walk(stmts);
        return acc;
    }

    // The type of the initializer of the LAST binding over all top-level functions.
    private static (LyrType type, DiagnosticEngine de) LastInit(string body)
    {
        var (types, de, module) = Check(Prelude + "\n" + body);
        var init = module.Declarations.OfType<FunctionDecl>()
            .Where(f => f.Body is not null)
            .SelectMany(f => Bindings(f.Body!.Statements))
            .Last().Initializer!;
        return (types.TypeOf(init), de);
    }

    private static DiagnosticEngine Diags(string body) => Check(Prelude + "\n" + body).de;

    private static void AssertType(LyrType expected, LyrType actual) =>
        Assert.True(LyrType.Equal(expected, actual), $"expected '{TypeFacts.Display(expected)}', got '{TypeFacts.Display(actual)}'");

    // --- definitions type cleanly, with no RES0002 or error ---

    [Fact]
    public void Generic_struct_definition_checks_clean()
    {
        var de = Diags("");
        Assert.False(de.HasErrors, string.Join("; ", de.Diagnostics.Select(d => d.Code)));
    }

    [Fact]
    public void Generic_free_function_checks_clean()
    {
        var de = Diags("fn identity<T>(x: T): T { return x; }");
        Assert.False(de.HasErrors);
    }

    [Fact]
    public void Method_returning_type_param_checks_clean()
    {
        var de = Diags("struct Cell<T> { v: T, fn get(): T { return this.v; } }");
        Assert.False(de.HasErrors);
    }

    // --- instance members are substituted ---

    [Fact]
    public void Generic_instance_field_is_substituted()
    {
        var (t, de) = LastInit("fn u(b: Box<int>) { let v = b.value; }");
        Assert.False(de.HasErrors);
        AssertType(LyrType.Int, t); // Box<T>.value: T  →  int
    }

    [Fact]
    public void Substitution_reaches_into_array_fields()
    {
        var (t, de) = LastInit("fn u(v: Vec<int>) { let xs = v.items; }");
        Assert.False(de.HasErrors);
        AssertType(new ArrayOf(LyrType.Int), t); // Vec<T>.items: T[]  →  int[]
    }

    [Fact]
    public void Nested_generic_instance_substitutes_stepwise()
    {
        var (t, de) = LastInit("fn u(bb: Box<Box<int>>) { let inner = bb.value; }");
        Assert.False(de.HasErrors);
        // Box<Box<int>>.value: T  →  Box<int>
        var gi = Assert.IsType<GenericInstance>(t);
        Assert.Equal("Box", gi.Definition.Name);
        Assert.Single(gi.Arguments);
        AssertType(LyrType.Int, gi.Arguments[0]);
    }

    [Fact]
    public void Substituted_field_type_mismatch_is_rejected()
    {
        var de = Diags("fn u(b: Box<int>) { let s: string = b.value; }");
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0001"); // int → string
    }

    // --- generic instances are invariantly equal ---

    [Fact]
    public void Same_generic_instance_is_assignable()
    {
        var de = Diags("fn u(a: Box<int>) { let b: Box<int> = a; }");
        Assert.False(de.HasErrors);
    }

    [Fact]
    public void Different_type_argument_is_not_assignable()
    {
        var de = Diags("fn u(a: Box<int>) { let b: Box<string> = a; }");
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0001"); // Box<int> ≠ Box<string>
    }

    // --- Arity ---

    [Fact]
    public void Wrong_type_argument_count_is_rejected()
    {
        var de = Diags("fn u(b: Box<int, string>) { }");
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0026");
    }

    // --- constraint member access ---

    [Fact]
    public void Member_on_type_param_comes_from_constraint()
    {
        var (t, de) = LastInit("fn render<T :: [Show]>(x: T) { let s = x.show(); }");
        Assert.False(de.HasErrors);
        AssertType(LyrType.String, t); // Show.show(): string
    }

    [Fact]
    public void Member_on_unconstrained_type_param_is_rejected()
    {
        var de = Diags("fn bad<T>(x: T) { let y = x.nope(); }");
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0027");
    }

    [Fact]
    public void Member_not_in_constraint_is_rejected()
    {
        var de = Diags("fn bad<T :: [Show]>(x: T) { let y = x.missing(); }");
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0027");
    }

    // --- Generische Konstruktion: Stack<int> { } (Slice 1b) ---

    [Fact]
    public void Generic_construction_yields_the_instance_type()
    {
        var (t, de) = LastInit("fn u() { let b = Box<int> { value = 42 }; }");
        Assert.False(de.HasErrors, string.Join("; ", de.Diagnostics.Select(d => d.Code)));
        var gi = Assert.IsType<GenericInstance>(t);
        Assert.Equal("Box", gi.Definition.Name);
        AssertType(LyrType.Int, gi.Arguments[0]);
    }

    [Fact]
    public void Generic_construction_checks_substituted_field_types()
    {
        var de = Diags("""fn u() { let b = Box<int> { value = "nope" }; }""");
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0001"); // value: T becomes int, and string does not fit
    }

    [Fact]
    public void Generic_construction_with_wrong_arity_is_rejected()
    {
        var de = Diags("fn u() { let b = Box<int, string> { }; }");
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0026");
    }

    /// <summary>Without a list and without a context the field values choose (03 T8, the
    /// review's M8a-2) — until then this was LYR-SEM0026, "there is no field inference".</summary>
    [Fact]
    public void Generic_construction_without_type_args_takes_them_from_its_values()
    {
        var (t, de) = LastInit("fn u() { let b = Box { value = 1 }; }");
        Assert.False(de.HasErrors, string.Join("; ", de.Diagnostics.Select(d => d.Code)));
        var gi = Assert.IsType<GenericInstance>(t);
        AssertType(LyrType.Int, gi.Arguments[0]);
    }

    [Fact]
    public void Nested_type_args_with_shr_token_parse_in_construction()
    {
        var (t, de) = LastInit("fn u() { let bb = Box<Box<int>> { value = Box<int> { value = 1 } }; }");
        Assert.False(de.HasErrors, string.Join("; ", de.Diagnostics.Select(d => d.Code)));
        var gi = Assert.IsType<GenericInstance>(t); // the '>>' is split
        var inner = Assert.IsType<GenericInstance>(gi.Arguments[0]);
        AssertType(LyrType.Int, inner.Arguments[0]);
    }

    [Fact]
    public void Comparison_is_not_mistaken_for_generic_construction()
    {
        var de = Diags("fn u(a: int, c: int): int { if (a < c) { return 1; } return 0; }");
        Assert.False(de.HasErrors); // 'a < c' stays a comparison rather than an attempted struct initializer
    }

    // --- call inference ---

    [Fact]
    public void Call_infers_type_arg_from_argument()
    {
        var (t, de) = LastInit("fn u() { let x = ident(5); }");
        Assert.False(de.HasErrors);
        AssertType(LyrType.Int, t); // ident(5) gives T = int, so the return is int
    }

    [Fact]
    public void Call_infers_through_array_structure()
    {
        var (t, de) = LastInit("fn u(xs: string[]) { let x = firstOf(xs); }");
        Assert.False(de.HasErrors);
        AssertType(LyrType.String, t); // T[] against string[] gives T = string
    }

    [Fact]
    public void Call_infers_generic_instance_argument()
    {
        var (t, de) = LastInit("fn u(b: Box<int>) { let x = ident(b); }");
        Assert.False(de.HasErrors);
        var gi = Assert.IsType<GenericInstance>(t);
        AssertType(LyrType.Int, gi.Arguments[0]);
    }

    [Fact]
    public void Inferred_return_type_mismatch_is_reported()
    {
        var de = Diags("fn u() { let s: string = ident(5); }");
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0001"); // int → string
    }

    // --- constraint satisfaction ---

    [Fact]
    public void Satisfying_type_passes_constraint_on_call()
    {
        var de = Diags("fn u() { let m = needOrd(Num { n = 1 }); }");
        Assert.False(de.HasErrors, string.Join("; ", de.Diagnostics.Select(d => d.Code)));
    }

    [Fact]
    public void Violating_type_fails_constraint_on_call()
    {
        var de = Diags("fn u() { let m = needOrd(Plain { x = 1 }); }");
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0028");
    }

    [Fact]
    public void Satisfying_type_passes_constraint_on_construction()
    {
        var de = Diags("fn u() { let s = Sorted<Num> { item = Num { n = 1 } }; }");
        Assert.False(de.HasErrors, string.Join("; ", de.Diagnostics.Select(d => d.Code)));
    }

    [Fact]
    public void Violating_type_fails_constraint_on_construction()
    {
        var de = Diags("fn u() { let s = Sorted<Plain> { item = Plain { x = 1 } }; }");
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0028");
    }

    [Fact]
    public void Type_param_with_same_constraint_satisfies_it()
    {
        // T carries Ord itself, so needOrd(x) with x: T satisfies the constraint through T's constraints
        var de = Diags("fn chain<T :: [Ord]>(x: T): T { return needOrd(x); }");
        Assert.False(de.HasErrors, string.Join("; ", de.Diagnostics.Select(d => d.Code)));
    }

    // --- a written instance meets its bounds where it is written: fields, payloads, aliases ---

    private static IReadOnlyList<Diagnostic> Refusals(DiagnosticEngine de) =>
        de.Diagnostics.Where(d => d.Severity == Severity.Error).ToList();

    private static void AssertOneBoundRefusal(DiagnosticEngine de, string where)
    {
        var errors = Refusals(de);
        var one = Assert.Single(errors);
        Assert.Equal("LYR-SEM0028", one.Code);
        Assert.Contains(where, one.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("struct H { f: Sorted<Plain> }")]
    [InlineData("class H { var f: Sorted<Plain>, }")]
    [InlineData("enum H { A(Sorted<Plain>), B }")]
    [InlineData("enum H { A { f: Sorted<Plain> }, B }")]
    [InlineData("struct H { f: Sorted<Plain>[] }")]
    [InlineData("struct H { f: ?Sorted<Plain> }")]
    [InlineData("struct H { f: (int, Sorted<Plain>) }")]
    [InlineData("struct H { f: fn(Sorted<Plain>) -> int }")]
    [InlineData("struct H { f: fn(int) -> Sorted<Plain> }")]
    [InlineData("type H = Sorted<Plain>;")]
    [InlineData("type H = ?Sorted<Plain>;")]
    [InlineData("type H = (int, Sorted<Plain>[]);")]
    public void A_bound_a_written_instance_breaks_is_refused_where_it_is_written(string declaration)
    {
        // Once for the place — whether or not anything uses the type, and whatever is checked first.
        // Comparing an optional of it with null has the compiler read its fields in a probe, which
        // drops what it reports: the refusal must not be lost to that.
        AssertOneBoundRefusal(Diags(declaration), "Plain");
        AssertOneBoundRefusal(Diags(declaration + "\nfn use(h: ?H): bool { return h == null; }"), "Plain");
    }

    [Fact]
    public void A_bound_a_field_breaks_is_said_once_even_when_a_method_reads_the_field_first()
    {
        var de = Diags("""
            struct H { f: Sorted<Plain> }
            fn use(h: ?H): bool {
                if (h == null) { return false; }
                return h.f.item.x == 1;
            }
            """);
        AssertOneBoundRefusal(de, "Plain");
    }

    [Fact]
    public void A_bound_a_field_a_payload_or_an_alias_breaks_is_refused_with_the_library_in_place()
    {
        // With the library the compiler checks synthesized members in probes, which read the fields
        // of 'H' (an optional of it compared with null) before its own check does; what a probe
        // reports is dropped, so the declaration's check must still say it.
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de) { ModuleLoader = Library.Loader(sm, de) };
        comp.AddModule(new Parser(sm, sm.AddVirtual("test.lyr", """
            struct X { v: int }
            struct S<T :: Ordered> {
                a: T,
                fn lt(o: S<T>): bool { return this.a < o.a; }
            }
            struct H { f: S<X> }
            class K { var f: S<X>, }
            enum E { A(S<X>), B }
            struct W<U> { a: S<U> }
            type A = S<X>;

            fn use(h: ?H, a: ?A): bool {
                if (h == null) { return false; }
                return h.f.lt(h.f);
            }

            fn main(): int { return if (use(null, null)) 1 else 0; }
            """), de).ParseModule());
        Semantics.Analyze(comp, comp.Resolve(), de);

        var errors = Refusals(de);
        Assert.Equal(5, errors.Count);
        Assert.All(errors, d => Assert.Equal("LYR-SEM0028", d.Code));
    }

    [Fact]
    public void An_alias_without_parameters_is_refused_once_at_its_declaration_not_at_each_use()
    {
        const string body = """
            type A = Sorted<Plain>;
            fn one(a: A): int { return 0; }
            fn two(a: ?A, b: A[]): int { return 0; }
            struct H { f: A }
            """;
        var de = Diags(body);
        var error = Assert.Single(Refusals(de));
        Assert.Equal("LYR-SEM0028", error.Code);
        Assert.Equal((Prelude + "\n" + body).IndexOf("Plain>;", StringComparison.Ordinal), error.Span.Start);
    }

    [Theory]
    [InlineData("fn(Sorted<T>) -> int")]
    [InlineData("fn() -> Sorted<T>")]
    [InlineData("Sorted<T>[]")]
    [InlineData("Sorted<T>[4]")]
    [InlineData("(int, ?Sorted<T>)")]
    public void An_alias_with_parameters_is_checked_at_the_use_through_every_type_it_wraps(string wrapped)
    {
        AssertOneBoundRefusal(Diags($"type W<T> = {wrapped};\nfn f(w: W<Plain>): int {{ return 0; }}"), "'Plain'");

        var met = Diags($"type W<T> = {wrapped};\nfn f(w: W<Num>): int {{ return 0; }}");
        Assert.False(met.HasErrors, string.Join("; ", met.Diagnostics));
    }

    [Fact]
    public void An_alias_with_parameters_stays_checked_at_the_use()
    {
        var unused = Diags("type P<U> = Sorted<U>;");
        Assert.False(unused.HasErrors, string.Join("; ", unused.Diagnostics));

        var met = Diags("type P<U> = Sorted<U>;\nfn f(p: P<Num>): int { return 0; }");
        Assert.False(met.HasErrors, string.Join("; ", met.Diagnostics));

        var broken = Diags("type P<U> = Sorted<U>;\nfn f(p: P<Plain>): int { return 0; }\nfn g(p: P<Plain>): int { return 1; }");
        // each use is its own place
        Assert.Equal(2, Refusals(broken).Count);
        Assert.All(Refusals(broken), d => Assert.Equal("LYR-SEM0028", d.Code));
    }

    [Fact]
    public void A_type_parameter_without_the_bound_does_not_meet_it_in_a_field()
    {
        AssertOneBoundRefusal(Diags("struct W<U> { a: Sorted<U> }"), "'U'");

        var met = Diags("struct W<U :: [Ord]> { a: Sorted<U> }");
        Assert.False(met.HasErrors, string.Join("; ", met.Diagnostics));
    }

    [Fact]
    public void A_field_whose_bounds_are_met_is_accepted_whatever_the_order_of_declaration()
    {
        var de = Diags("""
            class Holder { var f: Sorted<Num>, var later: Later<Num>, var nodes: ?Node<Num>, }
            class Node<T :: [Ord]> { var v: T, var next: ?Node<T>, var back: Node<T>[], }
            class Later<T :: [Ord]> { var v: T, var home: ?Holder, }
            enum Tree<T :: [Ord]> { Leaf, Branch(Tree<T>[], T), Named { left: Tree<T>[] } }
            type Alias = Sorted<Num>;
            struct Uses { a: Alias, t: Tree<Num> }
            """);
        Assert.False(de.HasErrors, string.Join("; ", de.Diagnostics));
    }

    [Fact]
    public void A_defaulted_type_parameter_and_Self_in_a_field_keep_working()
    {
        var de = Diags("""
            struct Dflt<A, T :: [Ord] = Num> { a: A, v: T }
            struct Mine { a: Dflt<int>, b: Dflt<int, Num> }
            class Chain<T :: [Ord]> { var v: T, var next: ?Self, }
            """);
        Assert.False(de.HasErrors, string.Join("; ", de.Diagnostics));
    }

    [Fact]
    public void A_bound_met_by_an_extend_in_another_module_is_met_in_a_field()
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de);
        comp.AddModule(new Parser(sm, sm.AddVirtual("base.lyr",
            "pub interface Ord { fn cmp(o: int): int; }\npub struct Plain { pub x: int }\npub struct Sorted<T :: [Ord]> { pub item: T }\n"), de).ParseModule(), "base");
        comp.AddModule(new Parser(sm, sm.AddVirtual("ext.lyr",
            "import base;\nextend base.Plain :: [base.Ord] { fn cmp(o: int): int { return this.x - o; } }\n"), de).ParseModule(), "ext");
        comp.AddModule(new Parser(sm, sm.AddVirtual("main.lyr",
            "import base;\nimport ext;\nstruct H { f: base.Sorted<base.Plain> }\ntype A = base.Sorted<base.Plain>;\nenum E { V(base.Sorted<base.Plain>) }\n"), de).ParseModule());
        var binding = comp.Resolve();
        new TypeChecker(comp, binding, de).Check();
        Assert.False(de.HasErrors, string.Join("; ", de.Diagnostics));
    }

    [Fact]
    public void A_field_naming_another_modules_bounded_type_is_checked_whichever_module_is_added_first()
    {
        const string library = "pub interface Ord { fn cmp(o: int): int; }\npub struct N :: [Ord] { pub x: int, pub fn cmp(o: int): int { return 0; } }\n"
            + "pub class A<T :: [Ord]> { pub var v: T, pub var other: ?B<T>, }\npub class B<T :: [Ord]> { pub var v: T, pub var back: ?A<T>, }\n";
        foreach (var libraryFirst in new[] { true, false })
        {
            var sm = new SourceManager();
            var de = new DiagnosticEngine(sm);
            var comp = new Compilation(sm, de);
            var lib = new Parser(sm, sm.AddVirtual("lib.lyr", library), de).ParseModule();
            var main = new Parser(sm, sm.AddVirtual("main.lyr",
                "import lib { A, B, N };\nclass H { var x: A<N>, var y: B<N>, }\nstruct Bad { f: A<Bad2> }\nstruct Bad2 { y: int }\n"), de).ParseModule();
            if (libraryFirst) { comp.AddModule(lib, "lib"); comp.AddModule(main); }
            else { comp.AddModule(main); comp.AddModule(lib, "lib"); }
            var binding = comp.Resolve();
            new TypeChecker(comp, binding, de).Check();
            var error = Assert.Single(Refusals(de));
            Assert.Equal("LYR-SEM0028", error.Code);
            Assert.Contains("Bad2", error.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("extend Sorted<Plain> { fn twice(): int { return 2; } }")]
    [InlineData("extend Sorted<Plain> :: [Show] { fn show(): string { return this.item.x.toString(); } }")]
    [InlineData("extend Sorted<Plain[]> { fn twice(): int { return 2; } }")]
    [InlineData("extend<T> Pair<T, Plain> { fn twice(): int { return 2; } }")]
    public void An_extend_whose_written_argument_misses_a_bound_is_refused_once_at_the_target(string block)
    {
        var de = Diags("struct Pair<A, B :: [Ord]> { a: A, b: B }\n" + block);
        var error = Assert.Single(Refusals(de));
        Assert.Equal("LYR-SEM0028", error.Code);
        Assert.Contains("Plain", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("extend<T :: [Ord]> Sorted<T> { fn twice(): int { return 2; } }")]
    [InlineData("extend<T :: [Ord]> Sorted<T> :: [Show] { fn show(): string { return \"s\"; } }")]
    [InlineData("extend<T> Pair<T, Num> { fn twice(): int { return 2; } }")]
    [InlineData("extend Sorted<Num> { fn twice(): int { return 2; } }")]
    [InlineData("extend Plain :: [Ord] { fn cmp(o: int): int { return this.x - o; } }\nextend Sorted<Plain> { fn twice(): int { return 2; } }")]
    [InlineData("extend Sorted<Plain> { fn twice(): int { return 2; } }\nextend Plain :: [Ord] { fn cmp(o: int): int { return this.x - o; } }")]
    public void An_extend_whose_written_argument_meets_its_bound_is_accepted(string block)
    {
        var de = Diags("struct Pair<A, B :: [Ord]> { a: A, b: B }\n" + block);
        Assert.False(de.HasErrors, string.Join("; ", de.Diagnostics));
    }

    [Fact]
    public void An_extend_argument_met_by_an_extend_in_another_module_is_accepted()
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de);
        comp.AddModule(new Parser(sm, sm.AddVirtual("base.lyr",
            "pub interface Ord { fn cmp(o: int): int; }\npub struct Plain { pub x: int }\npub struct Sorted<T :: [Ord]> { pub item: T }\n"), de).ParseModule(), "base");
        comp.AddModule(new Parser(sm, sm.AddVirtual("ext.lyr",
            "import base;\nextend base.Plain :: [base.Ord] { fn cmp(o: int): int { return this.x - o; } }\n"), de).ParseModule(), "ext");
        comp.AddModule(new Parser(sm, sm.AddVirtual("main.lyr",
            "import base;\nimport ext;\nextend base.Sorted<base.Plain> { fn twice(): int { return 2; } }\n"), de).ParseModule());
        var binding = comp.Resolve();
        new TypeChecker(comp, binding, de).Check();
        Assert.False(de.HasErrors, string.Join("; ", de.Diagnostics));
    }
}
