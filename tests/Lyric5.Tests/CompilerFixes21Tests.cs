using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

[Collection("console")]
public class CompilerFixes21Tests
{
    [Fact]
    public void Macro_expansion_runs_during_lyric5_test()
    {
        var macros = """
            import std.syntax { Expr };

            pub macro twice(e: Expr): Expr {
                return quote { #{e} + #{e} };
            }
            """;
        var main = """
            fn main(): void { }
            """;
        var test = """
            import std.test { assertEq };
            import app.macros { twice };

            @Test
            fn macrosExpandInTestCommand(): void {
                assertEq(twice!(21), 42);
            }
            """;
        var dir = Package(
            ("lyric.toml", AppManifest),
            ("src/macros.lyr", macros),
            ("src/main.lyr", main),
            ("tests/macro_test.lyr", test));

        var (exit, output, error) = Run("test", "-C", dir);
        Assert.True(exit == 0, $"exit {exit}\nstdout:\n{output}\nstderr:\n{error}");
        Assert.Contains("1 passed", output);
    }

    [Fact]
    public void Syntax_span_populates_end_line_and_end_column()
    {
        var macros = """
            import std.syntax { Expr, Literal, Span, error };

            pub macro spanText(e: Expr): Expr {
                let sp = e.span();
                let s = f"{sp.line}:{sp.column}..{sp.endLine}:{sp.endColumn}";
                return Expr.Literal(Literal.Str(s), Span.none());
            }

            pub macro rejectSpan(e: Expr): Expr {
                error(e.span(), "multi-char span check");
                return e;
            }
            """;
        var main = """
            import std.io { println };
            import app.macros { spanText };

            fn main(): void {
                println(spanText!(12345 + 67890));
            }
            """;
        var dir = Package(("lyric.toml", AppManifest), ("src/macros.lyr", macros), ("src/main.lyr", main));
        Assert.Equal("5:23..5:36\n", BuildAndRun(dir, "app", "build", "-C", dir));

        var badMain = """
            import app.macros { rejectSpan };

            fn main(): int {
                return rejectSpan!(12345 + 67890);
            }
            """;
        var badDir = Package(("lyric.toml", AppManifest), ("src/macros.lyr", macros), ("src/main.lyr", badMain));
        var (exit, _, error) = Run("build", "-C", badDir);
        Assert.Equal(1, exit);
        Assert.Contains("multi-char span check", error);
        Assert.Contains("^^^^^", error);
    }

    [Fact]
    public void Attribute_macro_error_without_call_node_reports_cleanly()
    {
        var macros = """
            import std.syntax { Decl, FnDecl, error };

            pub macro RejectAttr(target: FnDecl): Decl {
                error(target.span, "attribute rejected target");
                return Decl.Fn(target);
            }
            """;
        var main = """
            import app.macros { RejectAttr };

            @RejectAttr
            fn broken(): int {
                return 1;
            }

            fn main(): void { }
            """;
        var dir = Package(("lyric.toml", AppManifest), ("src/macros.lyr", macros), ("src/main.lyr", main));
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.Equal(1, exit);
        Assert.Contains("attribute rejected target", error);
        Assert.DoesNotContain("NullReferenceException", error);
    }

    [Fact]
    public void Attribute_macro_with_capturing_lambda_and_comptime_local_runs()
    {
        var macros = """
            import std.syntax { Decl, FnDecl, Block, Stmt };

            pub macro WithLambda(target: FnDecl): Decl {
                let stmts: Stmt[] = quote {
                    let offset = 10;
                    let apply = (x: int): int => {
                        let bump = comptime (2);
                        return x + offset + bump;
                    };
                    return apply(5);
                };
                return Decl.Fn(target with { body = Block { stmts = stmts, span = target.span } });
            }
            """;
        var main = """
            import std.io { println };
            import app.macros { WithLambda };

            @WithLambda
            fn compute(): int {
                return 0;
            }

            fn main(): void {
                println(compute());
            }
            """;
        var dir = Package(("lyric.toml", AppManifest), ("src/macros.lyr", macros), ("src/main.lyr", main));
        Assert.Equal("17\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    [Fact]
    public void Cross_module_default_type_arguments_compile_and_run()
    {
        var helper = """
            pub struct DefaultPayload {
                pub x: int,
            }

            pub struct Carrier<T = DefaultPayload> {
                pub item: T,
            }
            """;
        var main = """
            import std.collections { Map };
            import std.io { println };
            import app.helper { Carrier, DefaultPayload };

            struct Holder {
                carrier: Carrier,
                var counts: Map<string, int>,
            }

            fn main(): void {
                var h = Holder {
                    carrier = Carrier { item = DefaultPayload { x = 19 } },
                    counts = Map<string, int>.new(),
                };
                let _ = h.counts.insert("ok", 23);
                let c = h.counts.get("ok") ?? 0;
                println(h.carrier.item.x + c);
            }
            """;
        var dir = Package(("lyric.toml", AppManifest), ("src/helper.lyr", helper), ("src/main.lyr", main));
        Assert.Equal("42\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    [Fact]
    public void Lowering_fixes_runtime_behavior()
    {
        var main = """
            import std.core { sizeOf, alignOf };
            import std.io { println };

            interface Tag<T = int> {
                static fn baseVal(): int { return 4; }
                fn passthrough(v: T): T { return v; }
            }

            struct Tagger :: [Tag] { }

            fn bumpCounter(&c: Counter): int {
                c.n += 3;
                return c.n;
            }

            struct Counter {
                var n: int,

                pub mut fn makeBumper(): fn() -> int {
                    return (): int => bumpCounter(&this);
                }
            }

            fn blockNull(): ?int {
                return match (0) {
                    0 => { null },
                    _ => 1,
                };
            }

            fn ifNull(flag: bool): ?int {
                return if (flag) { null } else { 9 };
            }

            fn main(): void {
                var a = true;
                var b = false;
                var c: ?int = null;
                let update = (): void => {
                    a &&= false;
                    b ||= true;
                    c ??= 15;
                };
                update();

                var ctr = Counter { n = 1 };
                let bump = ctr.makeBumper();
                let bumped = bump();

                let tagger = Tagger { };
                let szFn: fn() -> int = sizeOf<int>;
                let alFn: fn() -> int = alignOf<int>;

                let nullsOk = (blockNull() ?? -1) + (ifNull(true) ?? 0) + (ifNull(false) ?? 0);
                let boolScore = if (!a && b) { 1 } else { 0 };
                println(nullsOk + boolScore + (c ?? 0) + bumped + Tagger.baseVal() + tagger.passthrough(2) + if (szFn() > 0 && alFn() > 0) { 1 } else { 0 });
            }
            """;
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", main));
        Assert.Equal("35\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }
}
