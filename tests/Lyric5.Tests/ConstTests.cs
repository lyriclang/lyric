using Lyric5.Compiler;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary><c>const</c>: a value of the translation, without an order, without a variable in C.</summary>
[Collection("console")]
public class ConstTests
{
    private static string[] Errors(string main)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", main));
        var (exit, _, error) = Run("check", "-C", dir);
        Assert.True(exit == 1, $"exit {exit}\n{error}");
        return error.Split('\n');
    }

    private static void Says(string main, string expected)
    {
        var errors = Errors(main);
        Assert.Contains(errors, l => l.Contains(expected));
        Assert.DoesNotContain(errors, l => l.Contains("LYR-ICE"));
    }

    private const string Main = "\nfn main(): void {\n}\n";

    [Fact]
    public void Constants_in_a_circle_name_the_circle()
    {
        Says("const a = b;\nconst b = c + 1;\nconst c = a;" + Main, "'a' depends on itself: 'a' → 'b' → 'c' → 'a'");
        Says("const a: int = a;" + Main, "'a' depends on itself: 'a' → 'a'");
    }

    /// <summary>The circle runs through a function, where no name in an initializer shows it: the
    /// evaluation finds it, and says it once.</summary>
    [Fact]
    public void A_circle_through_a_function_is_said_once()
    {
        var errors = Errors("const a = f();\nconst b = a;\n\nfn f(): int {\n    return b;\n}\n" + Main);
        Assert.Single(errors, l => l.Contains("error[LYR-SEM0242]"));
        Assert.Contains(errors, l => l.Contains("depends on itself"));
    }

    /// <summary>A constant that stops is said at its own line, once, however many read it.</summary>
    [Fact]
    public void A_panic_is_said_at_the_constant_that_stops()
    {
        var errors = Errors("const a = c + 1;\nconst c = 10 / (3 - 3);" + Main);
        Assert.Single(errors, l => l.Contains("error[LYR-CT0001]"));
        Assert.Contains(errors, l => l.Contains("main.lyr:2:"));
        Assert.DoesNotContain(errors, l => l.Contains("main.lyr:1:"));
    }

    [Fact]
    public void A_call_into_the_world_is_refused()
    {
        Says("import std.io { println };\n\nconst a = f();\n\nfn f(): int {\n    println(\"x\");\n    return 1;\n}\n" + Main,
            "error[LYR-CT0003]");
    }

    [Theory]
    [InlineData("let x = 1;\nconst a = x;", "a 'const' reads no 'let' — 'x'")]
    [InlineData("var x = 1;\nconst a = x;", "a 'const' reads no 'let' — 'x'")]
    [InlineData("struct S {\n    static let x = 1;\n}\n\nconst a = S.x;", "a 'const' reads no 'static let' — 'x'")]
    [InlineData("const a = f();\n\nfn f(): int {\n    return 1;\n}\n\nfn g(): void {\n    let x = 1;\n    const b = x;\n}", "'x' is a local of the enclosing function")]
    public void A_constant_reads_no_binding_of_the_program(string declarations, string expected) =>
        Says(declarations + Main, expected);

    [Theory]
    [InlineData("const a = [1, 2];", "a[0] = 9;")]
    [InlineData("const a = 3;", "a = 4;")]
    [InlineData("struct P {\n    var x: int,\n}\n\nconst a = P { x = 1 };", "a.x = 2;")]
    [InlineData("struct P {\n    const a = [1];\n}", "P.a[0] = 2;")]
    [InlineData("", "const a = [1];\n    a[0] = 2;")]
    public void A_constant_is_not_written(string declarations, string write) =>
        Says(declarations + "\n\nfn main(): void {\n    " + write + "\n}\n", "is a 'const', a value of the translation");

    [Fact]
    public void A_constant_has_a_value() => Says("const a: int;" + Main, "the constant 'a' has no value");

    [Fact]
    public void A_class_object_is_no_constant() =>
        Says("class C {\n    var x: int = 0,\n}\n\nconst a = C {};" + Main, "the constant 'a' has to be a value");

    /// <summary>One module's constant read by another, declared after it there, and only a
    /// <c>pub</c> one from another package's module.</summary>
    [Theory]
    [InlineData("struct A :: Sized {\n    static let size = 1;\n}", "the interface declares a 'const' — declare 'const size'")]
    [InlineData("struct A :: Sized {\n}", "declare 'const size' on it")]
    public void A_constant_of_an_interface_is_answered_by_a_constant(string answer, string expected) =>
        Says("interface Sized {\n    const size: int;\n}\n\n" + answer + Main, expected);

    [Fact]
    public void A_constant_of_an_interface_has_no_value_there() =>
        Says("interface Sized {\n    const size: int = 1;\n}" + Main, "answers it with a 'const' of its own");

    [Theory]
    [InlineData("const name = \"a\";", "constant pattern of type 'string' cannot match 'int'")]
    [InlineData("const name = [1];", "a constant pattern compares a number, a char, a bool or a string")]
    public void A_constant_pattern_compares_a_value_of_the_matched_type(string constant, string expected) =>
        Says("struct S {\n    " + constant + "\n}\n\nfn main(): void {\n    let x = 1;\n    match (x) {\n        S.name => {},\n        _ => {},\n    }\n}\n", expected);

    /// <summary>A constant pattern tests one value the check does not know: it covers nothing,
    /// and two of them are never taken for one.</summary>
    [Fact]
    public void A_constant_pattern_covers_nothing_and_shadows_nothing()
    {
        var errors = Errors("struct A {\n    const yes = true;\n}\nstruct B {\n    const yes = false;\n}\n\nfn main(): void {\n    let x = true;\n    match (x) {\n        A.yes => {},\n        B.yes => {},\n    }\n}\n");
        Assert.Contains(errors, l => l.Contains("LYR-SEM0050"));
        Assert.DoesNotContain(errors, l => l.Contains("LYR-SEM0112") || l.Contains("LYR-ICE"));
    }

    /// <summary>A length is folded before the check: a number, arithmetic over such constants.</summary>
    [Theory]
    [InlineData("let n = 2;", "the length of an inline array is a number or a 'const', and 'n' is none")]
    [InlineData("", "the length of an inline array is a number or a 'const', and 'n' is none")]
    [InlineData("const n = 1 - 1;", "the length of an inline array is a positive number, and 'n' is 0")]
    [InlineData("const n = two();\n\nfn two(): int {\n    return 2;\n}", "'n' cannot be a length yet")]
    [InlineData("const n = m;\nconst m = n;", "'n' depends on itself")]
    public void A_length_is_a_positive_constant(string declarations, string expected) =>
        Says(declarations + "\n\nfn f(a: int[n]): void {\n}\n" + Main, expected);

    /// <summary>The names of a length are looked up where it stands: a block's constant before
    /// the module's, a type's, and one of another module.</summary>
    [Fact]
    public void A_length_names_a_constant_of_a_block_a_type_or_a_module()
    {
        var dir = Package(("lyric.toml", AppManifest),
            ("src/main.lyr", "import app.other { side };\nimport app.other as other;\n\nconst n = 1;\n\nstruct S {\n    const size = side * 2;\n}\n\n"
                + "fn main(): void {\n    const n = S.size + other.side;\n    let a: int[n] = [1, 2, 3, 4, 5, 6];\n    let b: int[S.size] = [1, 2, 3, 4];\n    let _ = a.length() + b.length();\n}\n"),
            ("src/other.lyr", "pub const side = 2;\n"));
        var (exit, _, error) = Run("check", "-C", dir);
        Assert.True(exit == 0, error);
        Assert.DoesNotContain("warning", error);
    }

    private const string Sizes = "interface Sized {\n    const size: int;\n}\n\nstruct A :: Sized {\n    var x: int,\n    const size = 4;\n}\n\nstruct B :: Sized {\n    var x: int,\n    const size = 7;\n}\n\n";

    /// <summary>A block's constant that names a type parameter is evaluated for each instance,
    /// also where it reaches the parameter through an earlier constant or a call.</summary>
    [Fact]
    public void A_constant_of_a_generic_function_is_one_per_instance()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", "import std.io { println };\n\n" + Sizes
            + "fn twice<T :: Sized>(): int {\n    const n = T.size * 2;\n    const m = n + 1;\n    return m;\n}\n\n"
            + "fn size<T :: Sized>(): int {\n    return T.size;\n}\n\n"
            + "fn called<T :: Sized>(): int {\n    const s = size<T>() + 100;\n    return s;\n}\n\n"
            + "fn main(): void {\n    println(f\"{twice<A>()} {twice<B>()} {twice<A>()} {called<A>()} {called<B>()}\");\n}\n"));
        Assert.Equal("9 15 9 104 107\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    [Fact]
    public void A_constant_that_stops_for_one_instance_is_said_at_its_line()
    {
        var errors = Errors(Sizes + "fn f<T :: Sized>(): int {\n    const n = 10 / (T.size - 4);\n    return n;\n}\n\nfn main(): void {\n    let _ = f<A>() + f<B>();\n}\n");
        Assert.Single(errors, l => l.Contains("error[LYR-CT0001]"));
        Assert.DoesNotContain(errors, l => l.Contains("LYR-ICE"));
    }

    /// <summary>A member constant of a generic type is not one per instance yet.</summary>
    [Fact]
    public void A_member_constant_names_no_type_parameter() =>
        Says(Sizes + "struct Box<T :: Sized> {\n    var x: int,\n    const n = T.size;\n}\n" + Main, "is a type known only per instance");

    [Fact]
    public void A_constant_of_another_module_is_read_before_it_is_declared()
    {
        var dir = Package(("lyric.toml", AppManifest),
            ("src/main.lyr", "import std.io { println };\nimport app.other { total };\n\nconst twice = total * 2;\n\nfn main(): void {\n    println(f\"{twice}\");\n}\n"),
            ("src/other.lyr", "pub const total = part + 1;\nconst part = 20;\n"));
        Assert.Equal("42\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    /// <summary>No variable stands for a constant, so nothing is set at the program's start.</summary>
    [Fact]
    public void The_C_holds_no_variable_for_a_constant()
    {
        var result = TestCompiler.Lower("programs/consts.lyr",
            File.ReadAllText(Path.Combine(CEmitterTests.Programs, "consts.lyr")));
        var rendered = new StringWriter();
        result.Diagnostics.RenderText(rendered);
        Assert.True(result.Ok && result.Ir is not null, rendered.ToString());
        Assert.DoesNotContain(result.Ir!.Globals, g => g.Module.Length > 0 && !g.Module.StartsWith("std.", StringComparison.Ordinal));
        var c = CEmitter.Join(CEmitterTests.EmitC("consts"));
        Assert.DoesNotContain("lyr_g_consts", c);
        Assert.DoesNotMatch(@"lyr_g_\w*(top|base|names|greeting|limit|squares)\b", c);
    }

    /// <summary><c>std.syntax</c> has no form for a constant yet: a macro that writes one is told
    /// so, and does not make a <c>let</c>.</summary>
    [Fact]
    public void A_macro_does_not_write_a_constant_as_a_let()
    {
        var dir = Package(("lyric.toml", AppManifest),
            ("src/macros.lyr", """
                import std.syntax { Expr, Stmt };

                pub macro one(e: Expr): Expr {
                    let body: Stmt[] = quote { const a = 1; };
                    return e;
                }
                """),
            ("src/main.lyr", """
                import app.macros { one };

                fn main(): void {
                    let n = one!(2);
                }
                """));
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.True(exit == 1, error);
        Assert.Contains("std.syntax has no form for a 'const' yet", error);
    }
}
