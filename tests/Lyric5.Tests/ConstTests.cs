using Lyric.Ir;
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
    [InlineData("struct P {\n    var x: int,\n\n    mut fn bump(): void {\n        this.x += 1;\n    }\n}\n\nconst a = [P { x = 1 }];", "a[0].bump();")]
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

    /// <summary>A length reads its name as an expression at its place does: the constant of the
    /// place the local was declared at, not of the place that uses it, and only one declared
    /// before.</summary>
    [Fact]
    public void A_length_means_the_name_an_expression_would()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };
            import app.other { size as wide };

            const m = 2;
            const n = 4;

            fn main(): void {
                const k = m;
                if (k > 0) {
                    const m = 5;
                    let a: int[k] = [1, 2];
                    let b: int[m] = [1, 2, 3, 4, 5];
                    println(f"{a.length()} {b.length()}");
                }
                let early: int[n] = [1, 2, 3, 4];
                const n = 1;
                let late: int[n] = [1];
                let c: int[wide] = [1, 2, 3];
                println(f"{early.length()} {late.length()} {c.length()}");
            }
            """), ("src/other.lyr", "pub const size = 3;\n"));
        Assert.Equal("2 5\n4 1 3\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    /// <summary>An 'import' in a block is nearer than the module's names, for a length as for an
    /// expression: through a type's constant and through a local constant's initializer.</summary>
    [Fact]
    public void A_length_sees_the_imports_of_its_block()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };
            import app.a { Box };

            const m = 2;

            fn main(): void {
                let outer: int[Box.size] = [1, 2];
                if (outer.length() > 0) {
                    import app.b { Box, m };
                    let inner: int[Box.size] = [1, 2, 3];
                    const k = m;
                    let through: int[k] = [1, 2, 3, 4, 5];
                    println(f"{outer.length()} {inner.length()} {through.length()}");
                }
            }
            """),
            ("src/a.lyr", "pub struct Box {\n    pub const size = 2;\n}\n"),
            ("src/b.lyr", "pub struct Box {\n    pub const size = 3;\n}\n\npub const m = 5;\n"));
        Assert.Equal("2 3 5\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    /// <summary>A round of a 'comptime for' and a default set in place are read again from the
    /// text: a length written by a name there is the same inline array, and no 'T[]'.</summary>
    [Fact]
    public void A_length_keeps_its_value_in_a_body_read_again()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };
            import std.core { fields };
            import app.shape { Walks };

            const m = 2;
            const computed = six();

            fn six(): int {
                return 6;
            }

            struct S :: Walks {
                const t = 4;
                x: int,
                y: int,

                fn loops(): void {
                    const l = 5;
                    comptime for (f in fields<S>()) {
                        let v = this.[f];
                        let a: int[m] = [1, 2];
                        let b: int[2] = a;
                        let c: int[S.t] = [1, 2, 3, 4];
                        let d: int[4] = c;
                        let e: int[l] = [1, 2, 3, 4, 5];
                        let g: int[5] = e;
                        const inner = 1;
                        let h: int[inner] = [7];
                        let i: int[1] = h;
                        let j: int[computed] = [1, 2, 3, 4, 5, 6];
                        let k: int[6] = j;
                        println(f"{f.name} {v} {b.length()} {d.length()} {g.length()} {i.length()} {k.length()}");
                    }
                }
            }

            fn main(): void {
                let s = S { x = 1, y = 2 };
                s.loops();
                s.walk();
            }
            """),
            ("src/shape.lyr", """
            import std.io { println };
            import std.core { fields };

            const outer = 3;

            pub interface Walks {
                fn walk(): void {
                    comptime for (f in fields<Self>()) {
                        let v = this.[f];
                        let a: int[outer] = [1, 2, 3];
                        let b: int[3] = a;
                        println(f"{f.name} {v} {b.length()}");
                    }
                }
            }
            """));
        Assert.Equal("x 1 2 4 5 1 6\ny 2 2 4 5 1 6\nx 1 3\ny 2 3\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    [Fact]
    public void A_length_made_of_the_round_is_refused() =>
        Says("import std.core { fields };\n\nstruct S {\n    x: int,\n\n    fn loops(): void {\n        comptime for (f in fields<S>()) {\n            let v = this.[f];\n            const n = f.name.length();\n            let a: int[n] = [1];\n        }\n    }\n}\n\nfn main(): void {\n    let s = S { x = 1 };\n    s.loops();\n}\n",
            "'n' cannot be a length");

    [Theory]
    [InlineData("fn f(n: int): void {\n    let a: int[n] = [1, 2, 3, 4];\n}")]
    [InlineData("fn f(): void {\n    for (n in 0..1) {\n        let a: int[n] = [1, 2, 3, 4];\n    }\n}")]
    [InlineData("fn f(): void {\n    let n = 4;\n    let a: int[n] = [1, 2, 3, 4];\n}")]
    [InlineData("fn f(x: int): void {\n    match (x) {\n        n => {\n            let a: int[n] = [1, 2, 3, 4];\n        }\n    }\n}")]
    [InlineData("fn f(): void {\n    let g = (n: int) => {\n        let a: int[n] = [1, 2, 3, 4];\n        return 0;\n    };\n}")]
    [InlineData("fn f(pair: (int, int)): void {\n    let (n, other) = pair;\n    let a: int[n] = [1, 2, 3, 4];\n}")]
    [InlineData("fn f<n>(x: n): void {\n    let a: int[n] = [1, 2, 3, 4];\n}")]
    public void A_nearer_name_that_is_no_constant_is_no_length(string declaration) =>
        Says("const n = 4;\n\n" + declaration + Main, "error[LYR-SEM0244]");

    [Fact]
    public void A_length_reads_no_constant_declared_further_down() =>
        Says("fn main(): void {\n    let a: int[n] = [1, 2];\n    const n = 2;\n}\n", "error[LYR-SEM0244]");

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

    /// <summary>A length is folded before anything is checked, and the constant's value is what
    /// the program evaluates: the two are one number.</summary>
    [Theory]
    [InlineData("7 / 2")]
    [InlineData("-7 / 2 + 10")]
    [InlineData("-7 % 3 + 5")]
    [InlineData("(-16 >> 2) + 10")]
    [InlineData("(1 << 62) >> 60")]
    [InlineData("9223372036854775807 - 9223372036854775000")]
    [InlineData("-(3 - 5) * 4")]
    public void A_folded_length_is_the_value_of_the_constant(string written)
    {
        var result = TestCompiler.Lower("main.lyr",
            $"const n = {written};\n\nfn value(): int {{\n    return n;\n}}\n\n"
            + "fn main(): void {\n    let folded: ?int[n] = null;\n    let v = value();\n}\n");
        var rendered = new StringWriter();
        result.Diagnostics.RenderText(rendered);
        Assert.True(result.Ok && result.Ir is not null, rendered.ToString());
        var functions = result.Ir!.Functions;
        var length = functions.Single(f => f.Name.EndsWith("main", StringComparison.Ordinal)).Locals
            .Select(l => l.Type).OfType<IrOptionalType>().Select(o => o.Inner).OfType<IrInlineArrayType>().Single().Length;
        var value = functions.Single(f => f.Name.EndsWith("value", StringComparison.Ordinal))
            .Blocks.SelectMany(block => block.Insts).OfType<Const>().Select(c => c.Value).OfType<IntConst>().Single();
        Assert.Equal((ulong)length, value.Value);
    }

    /// <summary>Where the folding could differ from the evaluation — a narrower type, an overflow,
    /// a division by zero, a number that is no integer — it gives no length.</summary>
    [Theory]
    [InlineData("const a: uint8 = 200;\nconst n: uint8 = a + 100;")]
    [InlineData("const a: int8 = 100;\nconst n = a * 2;")]
    [InlineData("const n = 200u8 + 100u8;")]
    [InlineData("const n: float = 4;")]
    [InlineData("const n = 9223372036854775807 + 1;")]
    [InlineData("const n = 1 / 0;")]
    [InlineData("const n = (-9223372036854775807 - 1) / -1;")]
    public void No_length_is_folded_that_the_evaluation_would_not_give(string declarations)
    {
        var errors = Errors(declarations + "\n\nfn f(x: int[n]): void {\n}\n" + Main);
        Assert.Contains(errors, l => l.Contains("error[LYR-SEM0244]"));
        Assert.DoesNotContain(errors, l => l.Contains("LYR-ICE"));
    }

    /// <summary>A number of a written width is a length as it stands.</summary>
    [Fact]
    public void A_constant_of_a_narrow_integer_type_is_a_length()
    {
        var result = TestCompiler.Lower("main.lyr",
            "const a: uint8 = 4;\nconst n: uint16 = a;\n\nfn f(x: int[n]): void {\n}\n" + Main);
        var rendered = new StringWriter();
        result.Diagnostics.RenderText(rendered);
        Assert.True(result.Ok, rendered.ToString());
    }

    /// <summary>A constant of a written width is a value of that width wherever it is read.</summary>
    [Fact]
    public void A_constant_keeps_its_written_width()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };

            struct S {
                v: int8,
            }

            const a: int8 = -100;
            const b: int = a;
            const c: ?int8 = 5;
            const d: uint16 = 40000 + 1;
            const s = S { v = 7 };

            fn main(): void {
                const local: uint8 = 200;
                println(f"{a} {b} {c ?? 0} {d} {s.v} {local}");
            }
            """));
        Assert.Equal("-100 -100 5 40001 7 200\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    /// <summary>A length whose constant only the program computes: taken in a second compilation,
    /// by a check and by a build, across modules and one through another.</summary>
    [Fact]
    public void A_length_names_a_constant_the_program_computes()
    {
        var dir = Package(("lyric.toml", AppManifest),
            ("src/main.lyr", """
                import std.io { println };
                import app.other { size };

                const n = f();
                const m = g();

                fn f(): int {
                    let a: int[m] = [1, 2];
                    return a.length() + 1;
                }

                fn g(): int {
                    return 2;
                }

                fn element<T>(x: T): int {
                    const k = 2;
                    let a: int[k] = [1, 2];
                    return a[1];
                }

                fn main(): void {
                    let a: int[n] = [1, 2, 3];
                    let b: int[size] = [0] * 4;
                    println(f"{n} {m} {a.length()} {b.length()} {element(1)} {element(true)}");
                }
                """),
            ("src/other.lyr", "pub const size = four();\n\nfn four(): int {\n    return 4;\n}\n"));
        var (exit, _, error) = Run("check", "-C", dir);
        Assert.True(exit == 0, error);
        Assert.Equal("3 2 3 4 2 2\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    /// <summary>A constant that needs a length naming itself is a circle, said once with its way —
    /// no round goes on for ever.</summary>
    [Theory]
    [InlineData("const n = f();\n\nfn f(): int {\n    let a: int[n] = [1];\n    return a.length();\n}",
        "'n' depends on itself: 'n' → 'f' → the length 'n'")]
    [InlineData("const n = f();\nconst m = g();\n\nfn f(): int {\n    let a: int[m] = [1];\n    return 1;\n}\n\nfn g(): int {\n    let a: int[n] = [1];\n    return 1;\n}",
        "the length 'n' → 'f' → the length 'm'")]
    public void A_length_in_a_circle_names_the_circle(string declarations, string expected) =>
        Says(declarations + Main, expected);

    [Theory]
    [InlineData("const n = f();\n\nfn f(): int {\n    return 1 / (1 - 1);\n}", "cannot be computed for a length: the evaluation panicked")]
    [InlineData("const n = f();\n\nfn f(): string {\n    return \"x\";\n}", "the length of an inline array is a number, and 'n' is none")]
    public void A_computed_length_that_is_none_is_said(string declarations, string expected) =>
        Says(declarations + "\n\nfn g(x: ?int[n]): void {\n}\n" + Main, expected);

    /// <summary>An element, a field, the length and a walk read a constant where it lies: its
    /// arrays are static data of the C, and reading them allocates nothing.</summary>
    [Fact]
    public void Reading_a_constant_allocates_nothing()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };

            extern "C" fn lyr_gc_thread_allocations(): int;

            struct Point {
                x: int,
                name: string,
            }

            struct Table {
                values: int[],
                size: int[3],
            }

            enum Shape {
                Empty,
                Circle(float),
                Named(string),
            }

            const primes = [2, 3, 5, 7];
            const points = [Point { x = 1, name = "a" }, Point { x = 2, name = "bb" }];
            const table = Table { values = [10, 20, 30], size = [1, 2, 3] };
            const shapes = [Shape.Empty, Shape.Circle(1.5), Shape.Named("n")];
            const grid = [[1, 2], [3, 4]];
            const fixed: int[3] = [7, 8, 9];
            const many: (?int)[] = [1, 2];

            fn read(): int {
                var sum = 0;
                for (i in 0..primes.length()) {
                    sum += primes[i];
                }
                for (p in primes) {
                    sum += p;
                }
                for (p in points) {
                    sum += p.x + p.name.length();
                }
                sum += points[1].x + points[^1].name.length();
                sum += table.values[1] + table.size[2] + table.values.length();
                for (v in table.values) {
                    sum += v;
                }
                for (s in shapes) {
                    match (s) {
                        .Empty => { sum += 1; },
                        .Circle(r) => { sum += r as int; },
                        .Named(n) => { sum += n.length(); },
                    }
                }
                sum += grid[1][0] + grid[0].length() + fixed[2] + fixed.length();
                if (!primes.isEmpty()) {
                    sum += primes[^1];
                }
                sum += many[1] ?? 0;
                return sum;
            }

            fn main(): void {
                let before = lyr_gc_thread_allocations();
                var total = 0;
                for (_ in 0..100) {
                    total += read();
                }
                let after = lyr_gc_thread_allocations();
                println(f"{total} {after - before}");
            }
            """));
        Assert.Equal("15900 0\n", BuildAndRun(dir, "app", "build", "-C", dir));
        var c = string.Concat(Directory.GetFiles(Path.Combine(dir, "out", "cache", "units"), "*.c").Select(File.ReadAllText));
        Assert.Contains("_Alignas(16) int64_t data[4]; } const", c);
        Assert.Contains("_Alignas(16) lyr_ty_app_main_Point data[2]; } const", c);
    }

    /// <summary>What a binding, a slice or a parameter takes from a constant is its own: writing it
    /// leaves the constant as it was.</summary>
    [Fact]
    public void What_is_taken_from_a_constant_is_written_without_changing_it()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };

            struct Row {
                var x: int,
                var v: int[2],

                mut fn bump(): void {
                    this.x += 100;
                }
            }

            const primes = [2, 3, 5, 7];
            const grid = [[1, 2], [3, 4]];
            const rows = [Row { x = 1, v = [2, 3] }, Row { x = 4, v = [5, 6] }];

            fn change(given: Row): int {
                var r = given;
                r.bump();
                r.v[0] = 50;
                return r.x + r.v[0];
            }

            fn main(): void {
                var mine = primes;
                mine[0] = 99;
                var view = primes[..];
                view[1] = 98;
                var row = grid[0];
                row[0] = 97;
                for (r in grid) {
                    r[1] = 0;
                }
                var a = rows[0];
                a.bump();
                a.v[0] = 96;
                var w = rows[1].v;
                w[0] = 95;
                let changed = change(rows[0]);
                for (r in rows) {
                    var taken = r;
                    taken.bump();
                    taken.v[1] = 0;
                }
                println(f"{mine[0]} {view[1]} {row[0]} {a.x} {a.v[0]} {w[0]} {changed}");
                println(f"{primes[0]} {primes[1]} {grid[0]} {rows[0].x} {rows[0].v[0]} {rows[0].v[1]} {rows[1].v[0]}");
            }
            """));
        Assert.Equal("99 98 97 101 96 95 151\n2 3 [1, 2] 1 2 3 5\n", BuildAndRun(dir, "app", "build", "-C", dir));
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
