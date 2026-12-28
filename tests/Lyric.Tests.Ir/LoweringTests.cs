using System.Runtime.CompilerServices;
using System.Text;
using Lyric.Core;
using Lyric.Ir;
using Lyric.Ir.Lowering;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Ir;

/// <summary>
/// Tests for the AST to IR lowering.
///
/// <para>GOLDEN TESTS ARE THE BACKBONE: source in, IR dump out, compared against a snapshot. Source
/// and expectation lie as a pair in <c>golden/lowering/&lt;name&gt;.lyr</c> and <c>.ir</c>, the same
/// pattern as the lexer goldens.</para>
///
/// <para>THE VERIFIER RUNS IN EVERY ONE OF THESE TESTS. <see cref="ModuleLowerer.Lower"/> calls
/// <see cref="IrVerifier.VerifyOrThrow"/>, so a finding throws before anything is compared. The
/// verifier test cases are therefore sharp against real lowering rather than only against hand-built
/// fixtures.</para>
///
/// <para>The unit tests below pin down the invariants one can see in the dump but easily overlook:
/// block density, the parameter convention, discarded dead code.</para>
/// </summary>
public class LoweringTests
{
    // ------------------------------------------------------------------ helpers

    /// <summary>Source to IR. Stops when the sema complains: on a faulty AST every lowering result would
    /// be guesswork.</summary>
    private static IrModule Lower(string source, bool verify = true)
    {
        var (ir, de) = TryLower(source, verify);
        Assert.True(ir is not null, "lowering reported diagnostics:\n" + Render(de));
        return ir!;
    }

    /// <summary>Like <see cref="Lower"/>, but accepts reported scope boundaries. Still stops on sema
    /// errors: on a faulty AST every lowering result would be guesswork.</summary>
    private static (IrModule? Ir, DiagnosticEngine De) TryLower(string source, bool verify = true)
    {
        var sm = new SourceManager();
        var id = sm.AddVirtual("test.lyr", source);
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de);
        comp.AddModule(new Parser(sm, id, de).ParseModule());
        var binding = comp.Resolve();
        var types = Semantics.Analyze(comp, binding, de);

        Assert.False(de.HasErrors, "source did not type-check:\n" + Render(de));
        // optimize:false — these tests pin the SHAPE of lowered code. The inliner would fold the
        // very call or instance a test asserts; it has tests of its own.
        return (ModuleLowerer.Lower(comp, binding, types, de, verify, optimize: false), de);
    }

    private static string Render(DiagnosticEngine de)
    {
        var writer = new StringWriter();
        de.RenderText(writer);
        return writer.ToString();
    }

    private static IrFunction Single(string source) => Assert.Single(Lower(source).Functions);

    private static string Normalize(string s) => s.Replace("\r\n", "\n").Replace("\r", "\n");

    private static string GoldenDir([CallerFilePath] string thisFile = "")
        => Path.Combine(Path.GetDirectoryName(thisFile)!, "golden", "lowering");

    // ------------------------------------------------------------------ 1) Golden

    private static bool UpdateMode =>
        Environment.GetEnvironmentVariable("LYRIC_UPDATE_SNAPSHOTS") is "1" or "true";

    [Theory]
    [InlineData("arith")]           // parameters, binop, ret — the scaffolding
    [InlineData("if_else")]         // both branches fall through, so there is a merge block
    [InlineData("if_both_return")]  // both branches return, so there is NO merge block
    [InlineData("if_no_else")]      // without an else the false branch is the merge block
    [InlineData("while_loop")]      // a back edge, break, continue, nested ifs
    [InlineData("do_while")]        // continue jumps to the condition, not to the start of the body
    [InlineData("if_expr")]         // if as an expression through a synthetic local
    [InlineData("short_circuit")]   // && and || as control flow
    [InlineData("calls")]           // a void call, a forward call, recursion
    [InlineData("cast")]            // convert plus an elided identity
    [InlineData("incdec")]          // ++ and -- in prefix and postfix, compound assignment
    [InlineData("objects")]         // newobj, reading and writing a field, reference semantics
    [InlineData("objects_nested")]  // a class as a field type, plus a recursive type
    [InlineData("methods")]         // the receiver as parameter 0, a static factory, 'this'
    [InlineData("arrays")]          // Literal, [x]*n, xs+ys, Index lesend/schreibend, .length
    [InlineData("optionals")]       // null, ??, !, flow narrowing
    [InlineData("enums")]           // variants, match, tag dispatch, pattern decomposition
    [InlineData("interfaces")]      // mkiface, callvirt, vtable rows, default against override
    [InlineData("structs")]         // structcopy at the binding points, a nested value type
    [InlineData("coroutines")]      // factory and body, next with its error branch, a generic instance
    public void Golden_lowering_matches_snapshot(string name)
    {
        var dir = GoldenDir();
        var sourcePath = Path.Combine(dir, name + ".lyr");
        var snapshotPath = Path.Combine(dir, name + ".ir");

        Assert.True(File.Exists(sourcePath), $"missing source fixture: {sourcePath}");
        var actual = Normalize(IrPrinter.Dump(Lower(File.ReadAllText(sourcePath, Encoding.UTF8))));

        if (UpdateMode)
        {
            File.WriteAllText(snapshotPath, actual, new UTF8Encoding(false));
            return;
        }

        Assert.True(File.Exists(snapshotPath),
            $"missing snapshot: {snapshotPath}\n" +
            "Run once with LYRIC_UPDATE_SNAPSHOTS=1 to generate it, then review and commit.");

        Assert.Equal(Normalize(File.ReadAllText(snapshotPath, Encoding.UTF8)), actual);
    }

    [Fact]
    public void Every_fixture_lowers_to_verifier_clean_ir()
    {
        // Lowered explicitly with verify:false and checked afterwards; otherwise the test would only
        // repeat that ModuleLowerer calls the verifier rather than show its result.
        foreach (var path in Directory.GetFiles(GoldenDir(), "*.lyr"))
        {
            var module = Lower(File.ReadAllText(path, Encoding.UTF8), verify: false);
            var findings = IrVerifier.Verify(module);
            Assert.True(findings.Count == 0,
                $"{Path.GetFileName(path)} produced malformed IR:\n  " + string.Join("\n  ", findings));
        }
    }

    [Fact]
    public void Gate_program_lowers_end_to_end()
    {
        // examples/arith.lyr imports nothing, so it compiles from the core alone.
        var path = Path.Combine(RepoRoot(), "examples", "arith.lyr");
        Assert.True(File.Exists(path), $"missing gate program: {path}");

        var module = Lower(File.ReadAllText(path, Encoding.UTF8));

        Assert.Equal(6, module.Functions.Count);
        Assert.Contains(module.Functions, f => f.Name == "main.main");
        Assert.Empty(IrVerifier.Verify(module));
    }

    private static string RepoRoot([CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    // ------------------------------------------------------------- 1b) Source-first Stdlib

    /// <summary>Like <see cref="TryLower"/>, but with the real stdlib on the module path: it is ordinary
    /// Lyric source and is loaded while resolving.</summary>
    private static IrModule LowerWithStdlib(string source)
    {
        var sm = new SourceManager();
        var id = sm.AddVirtual("test.lyr", source);
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de)
        {
            ModuleLoader = StdlibLoader.ForRoot(Path.Combine(RepoRoot(), "stdlib5"), sm, de),
        };
        comp.AddModule(new Parser(sm, id, de).ParseModule());
        var binding = comp.Resolve();
        var types = Semantics.Analyze(comp, binding, de);

        var writer = new StringWriter();
        de.RenderText(writer);
        Assert.False(de.HasErrors, "source did not compile:\n" + writer.ToString());

        var ir = ModuleLowerer.Lower(comp, binding, types, de, verify: true, optimize: false);
        Assert.NotNull(ir);
        return ir!;
    }

    [Fact]
    public void Stdlib_is_loaded_from_source_when_imported()
    {
        // The core of source-first: std.io is an ordinary Lyric module, loaded and type-checked
        // while resolving, with no special case in the compiler. 'println' is a Lyric body.
        var module = LowerWithStdlib("""
            import std.io { println };
            fn main(): int { println("hi"); return 0; }
            """);

        var println = Assert.Single(module.Functions, f => f.Name.StartsWith("std.io.println", StringComparison.Ordinal));
        Assert.NotEmpty(println.Blocks);
    }

    /// <summary>
    /// A program carries ONLY what it really needs.
    ///
    /// <para>Measured on this hello world: from 420 bytes with four imports and four functions down to
    /// 230 bytes with one import and one function — 9 bytes of code, exactly <c>main</c>. Since v1.14
    /// the hello world carries THREE functions: <c>main</c>, the monomorphized
    /// <c>println&lt;string&gt;</c> wrapper over the private native, and the
    /// <c>extend string</c> <c>show</c> it dispatches through. That is the print family's
    /// generality as two small Lyric bodies (this test lowers UNOPTIMIZED; the inliner exists
    /// for exactly this shape), not a return of the old bloat.</para>
    /// </summary>
    [Fact]
    public void A_program_carries_only_what_it_reaches()
    {
        var module = LowerWithStdlib("""
            import std.io { println };
            fn main(): int { println("hi"); return 0; }
            """);
        var namen = module.Functions.Select(f => f.Name).ToArray();
        Assert.Contains(namen, n => n.StartsWith("std.io.println", StringComparison.Ordinal));
        Assert.DoesNotContain("std.io.stdin", namen);

        // The control: what the first program leaves behind is there when a program reaches it.
        var reaching = LowerWithStdlib("""
            import std.io { stdin };
            fn main(): int { let _ = stdin(); return 0; }
            """);
        Assert.Contains("std.io.stdin", reaching.Functions.Select(f => f.Name));
    }

    /// <summary>
    /// The canonical <c>@Deprecated</c> emits no attribute row and roots nothing: the promise is
    /// that it changes diagnostics and NOTHING else. With a row, the pruner would keep every
    /// deprecated declaration alive in every importing program — dead code carried around exactly
    /// because it was marked for removal.
    /// </summary>
    [Fact]
    public void A_deprecated_declaration_is_neither_a_row_nor_a_root()
    {
        // Since 2.0 the stdlib carries no @Deprecated itself, so the fixture brings its own:
        // an uncalled deprecated function must not survive into the module, and no attribute
        // row may exist at all.
        var module = LowerWithStdlib("""
            import std.core { Deprecated };

            @Deprecated { message = "old" }
            fn veraltet(): int { return 1; }

            fn main(): int {
                return 0;
            }
            """);

        Assert.DoesNotContain(module.Functions, f => f.Name.Contains("veraltet"));
        Assert.Empty(module.Attributes);
    }

    [Fact]
    public void Stdlib_signatures_are_enforced()
    {
        // The proof that the signature really arrives: with every stdlib symbol opaque, a wrong
        // argument type would pass silently. `writeText` has two fixed text parameters, so a number
        // in the second slot is the proof.
        var sm = new SourceManager();
        var id = sm.AddVirtual("test.lyr",
            "import std.fs { writeText };\nfn main(): int { let _ = writeText(\"p\", 42); return 0; }");
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de)
        {
            ModuleLoader = StdlibLoader.ForRoot(Path.Combine(RepoRoot(), "stdlib5"), sm, de),
        };
        comp.AddModule(new Parser(sm, id, de).ParseModule());
        Semantics.Analyze(comp, comp.Resolve(), de);

        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0001");
    }

    [Fact]
    public void Interpolation_lowers_to_puts_on_a_buffer()
    {
        var module = LowerWithStdlib("""
            fn main(): int { let n = 7; let s = f"n={n}!"; return 0; }
            """);

        // The text and the number go onto one buffer, and a string comes of it at the end.
        var namen = module.Imports.Select(i => i.Name).ToArray();
        Assert.Contains("C:lyr_bytes_put", namen);
        Assert.Contains("C:lyr_bytes_put_int", namen);
        Assert.Contains("C:lyr_str_from_byte_array", namen);
    }

    [Fact]
    public void Adjacent_text_segments_collapse_into_one_constant()
    {
        // f"ab" has no hole: the result is a plain constant rather than a concat.
        //
        // What the test really says is: NO converter and NO concat.
        var module = LowerWithStdlib("fn main(): int { let s = f\"ab\"; return 0; }");
        var namen = module.Imports.Select(i => i.Name).ToArray();
        Assert.DoesNotContain("std.string.concat", namen);
        Assert.DoesNotContain("std.string.fromInt", namen);
    }

    [Fact]
    public void A_bodyless_function_outside_the_stdlib_is_an_error()
    {
        // Exactly the mechanism the stdlib uses; in user code it has to be closed, or anyone could
        // declare arbitrary natives.
        var sm = new SourceManager();
        var id = sm.AddVirtual("test.lyr", "fn native(x: int): int;\nfn main(): int { return 0; }");
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de);
        comp.AddModule(new Parser(sm, id, de).ParseModule());
        Semantics.Analyze(comp, comp.Resolve(), de);

        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0051");
    }

    // ------------------------------------------------------------------ 2) Invarianten

    [Fact]
    public void Block_ids_are_dense_and_entry_is_the_first_block()
    {
        var fn = Single("""
            fn f(limit: int): int {
                var acc = 0;
                var n = limit;
                while (n > 0) {
                    if (n % 2 == 0) { acc += n; } else { acc -= n; }
                    n -= 1;
                }
                return acc;
            }
            """);

        for (var i = 0; i < fn.Blocks.Count; i++)
            Assert.Equal(i, fn.Blocks[i].Id.Value);
        Assert.Equal(fn.Blocks[0].Id, fn.Entry);
        Assert.True(fn.Blocks.Count > 4, "fixture should produce a non-trivial CFG");
    }

    [Fact]
    public void First_locals_are_the_parameters_in_order()
    {
        var fn = Single("fn f(alpha: int, beta: bool): int { let gamma = 1; return alpha + gamma; }");

        Assert.Equal(2, fn.ParamCount);
        Assert.Equal("alpha", fn.Locals[0].Name);
        Assert.Equal("beta", fn.Locals[1].Name);
        Assert.Equal("gamma", fn.Locals[2].Name);
    }

    [Fact]
    public void Statements_after_a_return_are_dropped()
    {
        // A block for the dead code would be unreachable, and the verifier rejects unreachable blocks.
        // The lowering has to stop the statement list rather than clean up afterwards.
        var fn = Single("fn f(): int { return 1; let dead = 2; }");

        Assert.Single(fn.Blocks);
        Assert.DoesNotContain(fn.Locals, l => l.Name == "dead");
    }

    [Fact]
    public void If_with_both_arms_returning_creates_no_merge_block()
    {
        var fn = Single("fn f(n: int): int { if (n > 0) { return 1; } else { return 0; } }");

        // bb0 is the condition, bb1 the then, bb2 the else. A fourth block would be the unreachable merge.
        Assert.Equal(3, fn.Blocks.Count);
    }

    [Fact]
    public void Void_function_gets_an_implicit_return()
    {
        var fn = Single("fn f(n: int) { var x = n; x += 1; }");

        var terminator = Assert.IsType<Return>(fn.Blocks[^1].Terminator);
        Assert.Null(terminator.Value);
    }

    [Fact]
    public void Identity_cast_is_elided()
    {
        var fn = Single("fn f(x: int): int { return x as int; }");

        Assert.DoesNotContain(fn.Blocks.SelectMany(b => b.Insts), op => op is Lyric.Ir.Convert);
    }

    [Fact]
    public void Widening_cast_emits_a_convert()
    {
        var fn = Single("fn f(x: int32): int64 { return x as int64; }");

        var convert = Assert.Single(fn.Blocks.SelectMany(b => b.Insts).OfType<Lyric.Ir.Convert>());
        Assert.Equal(new IrScalarType(IrScalar.I32), convert.From);
        Assert.Equal(new IrScalarType(IrScalar.I64), convert.To);
    }

    [Fact]
    public void Float32_literal_is_narrowed_by_the_lowering()
    {
        // An f32 const whose value is no f32 value would be malformed. The narrowing belongs in the
        // lowering, so the value in the bytecode is deterministically the same.
        var fn = Single("fn f(): float32 { return 0.1f32; }");

        var constant = Assert.Single(fn.Blocks.SelectMany(b => b.Insts).OfType<Const>());
        var value = Assert.IsType<FloatConst>(constant.Value);
        Assert.Equal((double)(float)0.1, value.Value);
    }

    /// <summary>A constant the checker folded is the value the program would have computed: rounded to
    /// float32, and at each step, not once at the end.</summary>
    [Theory]
    [InlineData("1.0 / 60.0", (double)(1.0f / 60.0f))]
    [InlineData("16777216.0 + 1.0 + 1.0", 16777216.0)]
    [InlineData("-(1.0 / 3.0)", (double)(-(1.0f / 3.0f)))]
    [InlineData("0.1 + 0.2 + 0.3", (double)(0.1f + 0.2f + 0.3f))]
    public void A_folded_float32_constant_is_rounded_where_it_arises(string written, double expected)
    {
        var fn = Single("fn f(): float32 { return " + written + "; }");

        var constant = Assert.Single(fn.Blocks.SelectMany(b => b.Insts).OfType<Const>());
        Assert.Equal(expected, Assert.IsType<FloatConst>(constant.Value).Value);
    }

    [Fact]
    public void A_folded_float_constant_keeps_its_precision()
    {
        var fn = Single("fn f(): float { return 16777216.0 + 1.0 + 1.0; }");

        var constant = Assert.Single(fn.Blocks.SelectMany(b => b.Insts).OfType<Const>());
        Assert.Equal(16777218.0, Assert.IsType<FloatConst>(constant.Value).Value);
    }

    [Fact]
    public void Short_circuit_routes_the_value_through_a_synthetic_local()
    {
        // A temp may be defined only once and therefore cannot carry the value from two branches. That is
        // exactly why this IR needs no phi.
        var fn = Single("fn f(a: bool, b: bool): bool { return a && b; }");

        Assert.Contains(fn.Locals, l => l.Name.StartsWith("$and", StringComparison.Ordinal));
    }

    [Fact]
    public void Recursion_and_forward_calls_resolve()
    {
        var module = Lower("""
            fn fact(n: int): int {
                if (n <= 1) { return 1; }
                return n * fact(n - 1);
            }
            fn main(): int { return helper(); }
            fn helper(): int { return fact(3); }
            """);

        var calls = module.Functions.SelectMany(f => f.Blocks).SelectMany(b => b.Insts)
            .OfType<Call>().ToList();
        Assert.Equal(3, calls.Count);
        Assert.All(calls, c => Assert.InRange(c.Target.Value, 0, module.Functions.Count - 1));
    }

    [Fact]
    public void Short_circuit_inside_a_loop_condition_seals_the_right_block()
    {
        // '&&' produces blocks itself, so after the condition the cursor no longer stands on the cond
        // block. Sealing the cond block rather than the current one builds a jump into nothing.
        var fn = Single("""
            fn f(a: int, b: int): int {
                var x = a;
                var y = b;
                while (x > 0 && y > 0) {
                    x -= 1;
                    y -= 1;
                }
                return x;
            }
            """);

        Assert.All(fn.Blocks, b => Assert.NotNull(b.Terminator));
    }

    [Fact]
    public void Continue_in_a_do_while_jumps_to_the_condition()
    {
        // Not to the start of the body: 'do' checks at the end, and a continue has to land there, or the
        // condition is skipped.
        var fn = Single("""
            fn f(n: int): int {
                var i = n;
                var seen = 0;
                do {
                    i -= 1;
                    if (i % 2 == 0) { continue; }
                    seen += 1;
                } while (i > 0);
                return seen;
            }
            """);

        // Exactly one block is targeted by two branches: the regular end of the body and the continue.
        // That is the condition of the do-while, recognisable by its CondBranch.
        var shared = fn.Blocks.Select(b => b.Terminator).OfType<Branch>()
            .GroupBy(br => br.Target)
            .Where(g => g.Count() >= 2)
            .Select(g => g.Key)
            .ToList();

        var target = Assert.Single(shared);
        Assert.IsType<CondBranch>(fn.Blocks[target.Value].Terminator);
    }

    [Fact]
    public void Lowering_is_deterministic()
    {
        const string source = """
            fn f(a: int, b: int): int {
                var acc = 0;
                if (a > b && a > 0) { acc = a; } else { acc = b; }
                while (acc > 0) { acc -= 1; }
                return if (acc == 0) 1 else 0;
            }
            """;

        Assert.Equal(IrPrinter.Dump(Lower(source)), IrPrinter.Dump(Lower(source)));
    }

    // ------------------------------------------------------------------ 3) scope boundaries

    // The rule still holds: a type boundary is reported at the TYPE rather than at the expression using
    // it. There is no type left that the sema accepts and the lowering rejects.

    // Constructs whose type is scalar: here the boundary applies at the expression or statement.
    [Theory]
    // Without the standard library on the module path an f-string's helper is missing, and the message
    // names the missing one rather than claiming "f-strings do not work": it says WHERE and WHAT.
    [InlineData("pub fn f(): string { return f\"n={1}\"; }", "an f-string's builder")]
    public void Out_of_scope_constructs_report_where_and_what(string source, string expected) =>
        AssertNotSupported(source, expected);

    /// <summary>
    /// <c>for (i in a..b)</c> over a range literal is a counted loop on the element type (M2 of
    /// the Lyric 5 plan): no iterator object, no optional, no std.iter — it lowers without any
    /// standard library, and the inclusive form ends on equality with its last value instead of
    /// computing one past it.
    /// </summary>
    [Theory]
    [InlineData("fn f(): int { var s = 0; for (i in 0..3) { s += i; } return s; }", false)]
    [InlineData("fn f(): int { var s = 0; for (i in 0..=3) { s += i; } return s; }", true)]
    public void A_range_literal_loops_by_counting(string source, bool inclusive)
    {
        var module = Lower(source);
        var f = Assert.Single(module.Functions);
        var ops = f.Blocks.SelectMany(b => b.Insts).ToList();
        Assert.DoesNotContain(ops, op => op is CallVirt or NewObject or OptIsSome or OptGet);
        Assert.Contains(ops, op => op is BinOp { Kind: IrBinKind.Add });
        Assert.Contains(ops, op => op is BinOp { Kind: var k } && k == (inclusive ? IrBinKind.Le : IrBinKind.Lt));
        Assert.Equal(inclusive, ops.Any(op => op is BinOp { Kind: IrBinKind.Eq }));
    }

    /// <summary>What SURVIVES of the struct-destructuring refusal: a field pattern whose
    /// sub-pattern can fail.
    ///
    /// <para>4.3.2 refused the whole form by name, because the sema supported it and the lowering
    /// half had never been built. 4.4 builds that half, so those pins retired WITH their rule —
    /// the shape 4.0 used when SEM0038 lost its outside-a-body half. This is the piece that stays,
    /// and §7.6 records it as an implementation limit: a field pattern only binds, so a
    /// sub-pattern that could FAIL would be a test inside a pattern that performs none.</para>
    ///
    /// <para>The message names the FIELD it sits on, so it points at what was written rather than
    /// at the pattern as a whole.</para>
    ///
    /// <para>Since the pattern compiler (4.5) the limit is gone: a field pattern with a test is
    /// compiled like any other sub-pattern, and the arm's failure path takes the miss. Both
    /// shapes lower and verify — the VM tests pin the answers.</para></summary>
    [Theory]
    [InlineData("struct P { n: int, m: int } fn f(p: P): int { match (p) { P { n = 3, m } => { return m; }, _ => { return 0; } } }")]
    [InlineData("struct P { n: int, m: int } fn f(p: P): int { match (p) { P { n, m = 4 } => { return n; }, _ => { return 0; } } }")]
    public void A_field_pattern_that_can_fail_is_lowered(string source)
    {
        var (ir, de) = TryLower(source);
        Assert.NotNull(ir);
        Assert.DoesNotContain(de.Diagnostics, d => d.Severity == Severity.Error);
    }

    /// <summary>An or-pattern that BINDS is refused by name.
    ///
    /// <para>Each alternative is a branch of its own, while the binding step runs once for the
    /// whole pattern — so nothing was emitted and the first USE of a bound name failed as
    /// "reference to 'x'", a message about a name that only looks undeclared. The sema half is
    /// complete: LYR-SEM0032 already checks that every alternative binds the same names at the
    /// same types. This is the third member of the family 4.3.2 and 4.3.3 found and M36 closed
    /// twice, named rather than left silent.</para>
    ///
    /// <para>An or-pattern that binds NOTHING is the common case and keeps working; the second
    /// row pins that the refusal did not swallow it.</para></summary>
    /// <para>4.5 closes it: the sema points every alternative's binding at the first
    /// alternative's symbol, so all of them store into one slot, and the spurious SEM0071 for
    /// the later alternatives is gone with it — no diagnostic at all remains.</para>
    [Fact]
    public void An_or_pattern_that_binds_is_lowered_without_diagnostics()
    {
        var (ir, de) = TryLower(
            "enum E { A(int), B(int) } fn f(e: E): int { match (e) { E.A(x) | E.B(x) => { return x; } } }");

        Assert.NotNull(ir);
        Assert.False(de.HasErrors, Render(de));
    }

    [Fact]
    public void An_or_pattern_that_binds_nothing_still_lowers()
    {
        var (ir, de) = TryLower(
            "enum E { A, B, C } fn f(e: E): int { match (e) { E.A | E.B => { return 1; }, E.C => { return 2; } } }");

        Assert.NotNull(ir);
        Assert.Empty(de.Diagnostics.Where(d => d.Severity == Severity.Error));
    }

    /// <summary>The neighbour that had to keep working while the optional enum gained its own
    /// lowering: an optional matched with a BINDING arm.
    ///
    /// <para>4.3.3 pinned the refusal of a variant pattern over a `?E` and made its message name
    /// the optional. 4.4 builds that lowering, so those rows retired with their rule; this one
    /// stays, because it is the form that always worked and the one a two-subject match could
    /// most easily break — the binding takes the unwrapped value while a `null` arm takes the
    /// optional itself.</para></summary>
    [Fact]
    public void An_optional_with_a_binding_arm_still_lowers()
    {
        var (ir, de) = TryLower(
            "enum E { A, B } fn f(e: ?E): int { match (e) { null => { return -1; }, x => { return 0; } } }");

        Assert.NotNull(ir);
        Assert.Empty(de.Diagnostics.Where(d => d.Severity == Severity.Error));
    }

    /// <summary>
    /// The M24 probe result, turned around by M33: a GENERIC default method on an interface is
    /// sema-legal AND lowerable since 2.17. It is monomorphized like any generic function and
    /// gets no vtable slot — a slot holds one function, and a method with type parameters of its
    /// own is one per instantiation.
    ///
    /// <para>This case pinned the refusal for three releases and was right to: it made the
    /// refusal a visible decision instead of an accident, and it is what said where to start.
    /// </para>
    /// </summary>
    [Fact]
    public void A_generic_interface_default_is_lowered_by_monomorphization()
    {
        var (ir, de) = TryLower("""
            interface Producer {
                mut fn next(): ?int;

                mut fn firstMapped<U>(f: fn(int) -> U): ?U {
                    let v = this.next();
                    if (v == null) {
                        return null;
                    }
                    return f(v);
                }
            }

            class Counter :: [Producer] {
                var current: int,

                pub mut fn next(): ?int {
                    this.current = this.current + 1;
                    return this.current;
                }
            }

            fn f(): int {
                let c = Counter { current = 0 };
                return c.firstMapped<int>((n: int) => n * 10) ?? -1;
            }
            """);

        Assert.False(de.HasErrors);
        Assert.NotNull(ir);

        // One function per instantiation, named after it — and no slot: the interface's table
        // holds 'next' alone.
        Assert.Contains(ir!.Functions, f => f.Name.Contains("firstMapped", StringComparison.Ordinal));
    }

    /// <summary>What the lowering refuses is a DIAGNOSTIC with file, line and column rather than a
    /// crash, under the code of its reason (design/v5/spec/11 G4; <c>LYR-IR0001</c>, one code for every
    /// refusal, is retired) — here <c>LYR-SEM0195</c>, a part of the standard library the construct is
    /// lowered through is not on the module path — and the construct stands in the message.</summary>
    private static void AssertNotSupported(string source, string expected)
    {
        var (ir, de) = TryLower(source);

        Assert.Null(ir); // no partial result: the FunctionIds would be shifted
        var diagnostic = Assert.Single(de.Diagnostics, d => d.Severity == Severity.Error);
        Assert.Equal("LYR-SEM0195", diagnostic.Code);
        Assert.Contains(expected, diagnostic.Message, StringComparison.Ordinal);

        // The span points into the source file.
        Assert.True(diagnostic.Span.File.IsValid, "diagnostic has no source position");
        Assert.Contains("test.lyr:", Render(de), StringComparison.Ordinal);
    }

    // An optional-shaped operation on an instantiated type parameter stood here through 4.6:
    // the checker let 'x == null', 'x ?? y' and 'x ??= y' pass on a 'T', and the lowering
    // refused them with LYR-IR0001 (LYR-ICE0002 since M12a: the checker refuses it first) and the note "a value of this type is never null". Lyric 5
    // makes a bare 'T' opaque (design/v5/spec/03 T4 O2) and the checker refuses the three at the
    // declaration — OptionalOperatorsOnPlainValuesTests in the sema suite pins that. The
    // backstop in the lowering stays and has nothing left to catch.

    /// <summary>
    /// A type whose layout fails at a scope boundary must not corrupt the type table.
    ///
    /// <para>That was a compiler crash rather than a blemish: <c>Intern</c> records the placeholder
    /// BEFORE it lowers the field types. If it threw afterwards, the placeholder stayed and the next
    /// function using the same type read a layout with <c>FieldNames == null</c>.</para>
    ///
    /// <para>Two functions are required: with only one the second access never happens.</para>
    /// </summary>
    // What it secured stays right and untested: a failed layout is reported ONCE rather than per
    // function, and the placeholder in the type table is not read. Should such a type ever appear again,
    // the test belongs back.

    [Fact]
    public void A_generic_call_becomes_an_instance_of_its_own()
    {
        // Monomorphization: one function per concrete type argument tuple. The declaration itself gets
        // NONE — it is a template, not code.
        var (ir, de) = TryLower("""
            fn id<T>(x: T): T { return x; }
            fn main(): int { return id(1); }
            """);

        Assert.False(de.HasErrors);
        Assert.NotNull(ir);

        // The name carries the MODULE PATH and the type arguments: together they are the key the
        // instance is found again by, and they are readable in a disassembly. Without the module
        // path two modules declaring 'id<T>' would share one instance.
        Assert.Contains(ir!.Functions, f => f.Name == "main.id<int>");
        Assert.DoesNotContain(ir.Functions, f => f.Name == "main.id");
    }

    [Fact]
    public void Two_modules_declaring_one_generic_name_get_two_instances()
    {
        // The instance key is the NAME, so an unqualified one made two declarations into one
        // function: 'alpha.twice<int>' and 'beta.twice<int>' both asked for 'twice<int>', the
        // second request found the first one's id, and 'beta.twice(2)' ran alpha's body. Nothing
        // downstream could see it — the table deduplicated before any function was built, so the
        // verifier's duplicate-name check never had two names to compare.
        var root = Path.Combine(Path.GetTempPath(), "lyric-instance-key");
        var overlay = new Dictionary<string, string>
        {
            [Path.GetFullPath(Path.Combine(root, "alpha.lyr"))] = """
                pub fn twice<T>(x: T): T { return x; }
                """,
            [Path.GetFullPath(Path.Combine(root, "beta.lyr"))] = """
                pub fn twice<T>(x: T): T { return x; }
                """,
        };

        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de)
        {
            ModuleLoader = StdlibLoader.ForProject(root, sm, de, overlay),
        };
        comp.AddModule(new Parser(sm, sm.AddVirtual("test.lyr", """
            import alpha;
            import beta;
            fn main(): int { return alpha.twice(1) + beta.twice(2); }
            """), de).ParseModule());
        var binding = comp.Resolve();
        var types = Semantics.Analyze(comp, binding, de);
        Assert.False(de.HasErrors, Render(de));

        var ir = ModuleLowerer.Lower(comp, binding, types, de, verify: true, optimize: false);
        Assert.NotNull(ir);
        Assert.Contains(ir!.Functions, f => f.Name == "alpha.twice<int>");
        Assert.Contains(ir.Functions, f => f.Name == "beta.twice<int>");
    }

    [Fact]
    public void Two_type_arguments_produce_two_instances()
    {
        // The counter-check: without it the test above would only prove that SOME instance arises, not
        // that they are separate per type.
        var (ir, de) = TryLower("""
            fn id<T>(x: T): T { return x; }
            fn main(): int { let s = id("x"); return id(1); }
            """);

        Assert.False(de.HasErrors);
        Assert.Contains(ir!.Functions, f => f.Name == "main.id<int>");
        Assert.Contains(ir.Functions, f => f.Name == "main.id<string>");
    }

    [Fact]
    public void The_same_type_argument_is_instantiated_once()
    {
        // Two calls with the same type share one instance; otherwise the bytecode would grow with the
        // number of CALLS rather than with the number of types.
        var (ir, de) = TryLower("""
            fn id<T>(x: T): T { return x; }
            fn main(): int { return id(1) + id(2); }
            """);

        Assert.False(de.HasErrors);
        Assert.Single(ir!.Functions, f => f.Name == "main.id<int>");
    }

    /// <summary>
    /// The message names the construct and stops there; the category hangs beneath it as a note.
    ///
    /// <para>It used to be appended as a clause, and where the message ended in a subordinate one
    /// the two grew together: "initializer omits field 'wood', which has no default is not
    /// supported by this compiler version yet" is one sentence made of two, and a reader takes it
    /// apart before answering it.</para>
    ///
    /// <para>THE EXAMPLE IN THAT PARAGRAPH IS HISTORY as of 4.6: an initializer that omits a field
    /// is <c>LYR-SEM0106</c> now and never reaches the lowering. The FORMATTING rule it found is
    /// what this test is about, so it moved to a construct that is still a genuine limit — a
    /// generic method value, which the language will one day lower and today does not.</para>
    /// </summary>
    [Fact]
    public void The_lowering_limit_says_the_construct_and_its_code_the_reason()
    {
        // An f-string without the standard library on the module path: the reason is the code's
        // (LYR-SEM0195, design/v5/spec/11 G4), the construct the message's, and no note repeats
        // the category the code already is.
        var (ir, de) = TryLower("""
            pub fn f(): string { return f"n={1}"; }
            """);

        Assert.Null(ir);
        var diagnostic = Assert.Single(de.Diagnostics.Where(d => d.Code == "LYR-SEM0195"));
        Assert.Contains("an f-string's builder", diagnostic.Message);
        Assert.DoesNotContain("cannot lower it yet", diagnostic.Message);
        Assert.True(diagnostic.Notes is null or { Count: 0 });
    }

    [Fact]
    public void All_scope_limits_of_a_program_are_reported_in_one_run()
    {
        // One message per call would be harassment: whoever uses three unsupported constructs should see
        // them in one run, so the lowering keeps collecting per function. The test measures at whichever
        // boundary still stands; it counts messages, it does not claim which constructs are missing.
        var (ir, de) = TryLower("""
            pub fn a(): string { return f"a={1}"; }
            pub fn b(): string { return f"b={1}"; }
            pub fn c(): string { return f"c={1}"; }
            """);

        Assert.Null(ir);
        var errors = de.Diagnostics.Where(d => d.Severity == Severity.Error).ToArray();
        Assert.Equal(3, errors.Length);
        Assert.All(errors, d => Assert.Equal("LYR-SEM0195", d.Code));
    }

    [Fact]
    public void Generic_function_alone_lowers_to_an_empty_module()
    {
        Assert.Empty(Lower("fn id<T>(x: T): T { return x; }").Functions);
    }

    /// <summary>
    /// <c>fn main(args: string[])</c> is specified and has to say so.
    ///
    /// <para>Falling through the entry condition leaves the module without a Start section and the
    /// compiler reporting nothing. A program that compiles cleanly and then does not start, as a
    /// "library", is the worst of all answers.</para>
    /// </summary>
    [Fact]
    public void Main_with_arguments_is_an_entry_point()
    {
        // The second entry form of the specification.
        var (ir, de) = TryLower("fn main(args: string[]): int { return args.length(); }");

        Assert.False(de.HasErrors);
        Assert.NotNull(ir!.EntryFunction);
        Assert.Equal(1, ir.Functions[ir.EntryFunction!.Value.Value].ParamCount);
    }

    // The counter-check — 'fn main(n: int)' — lives in the sema suite: it catches this with LYR-SEM0021
    // and the lowering never sees it. The fallback there is defence in depth and stays untested, because
    // it is unreachable.

    [Fact]
    public void A_module_without_a_main_is_a_library()
    {
        // No error: embedded code has no 'main'; the host calls individual functions.
        var (ir, de) = TryLower("pub fn onStart(): int { return 0; }");

        Assert.False(de.HasErrors);
        Assert.NotNull(ir);
        Assert.Null(ir!.EntryFunction);
    }

    /// <summary>
    /// An argument whose parameter type only BECOMES optional through the instance's
    /// substitution is widened at the call.
    ///
    /// <para><c>or(fallback: T)</c> on a <c>Holder&lt;?int&gt;</c> takes a <c>?int</c>, but the
    /// declaration says <c>T</c>, and an <c>int</c> literal lowers to a bare scalar. Without the
    /// owner's substitution at the call site the store into the optional slot is malformed, which
    /// the verifier catches one step later — the parameter reads as a plain name until the
    /// instance says otherwise.</para>
    ///
    /// <para>All four ways to reach a method OF an instance are pinned, because they take
    /// different paths through the lowering and each needed the mapping of its own: an instance
    /// method on a class and on an enum, a static method, and a call through a constraint whose
    /// receiver is a type parameter. Neutralizing the mapping produces exactly four findings,
    /// one per path, which is how this case earns its length.</para>
    ///
    /// <para><b>Every argument here is a LITERAL, and it has to be.</b> Passing a value that is
    /// already a <c>?int</c> needs no widening, so it travels through the gap without touching
    /// it — a probe written that way stays green while the paths are broken.</para>
    ///
    /// <para><b>It also matters that this lowers UNOPTIMIZED</b>, which is what
    /// <c>TryLower</c> does. With the optimizer on, the inliner embeds a body as small as
    /// <c>or</c>'s and the faulty call disappears with it, so the same source runs clean
    /// through <c>lyric run</c> while the IR that was built for it is malformed. The enum
    /// breaks either way, its <c>match</c> body being too big to embed — which is exactly how
    /// two people measuring the same defect can disagree about whether a class shows it.</para>
    /// </summary>
    [Fact]
    public void An_argument_widens_to_what_the_instance_makes_of_its_parameter_type()
    {
        var (ir, de) = TryLower("""
            interface Keeper<T> {
                fn or(fallback: T): T;
            }

            class Box<T> :: [Keeper<T>] {
                value: T,

                pub static fn of(v: T): Box<T> {
                    return Box<T> { value = v };
                }

                pub fn or(fallback: T): T {
                    return this.value;
                }
            }

            enum Holder<T> {
                Full(T),
                Empty;

                pub fn or(fallback: T): T {
                    return match (this) {
                        Full(v) => v,
                        .Empty => fallback,
                    };
                }
            }

            fn viaConstraint<K :: [Keeper<?int>]>(k: K): ?int {
                return k.or(3);
            }

            fn f(): int {
                let slot: ?int = 7;
                let boxed = Box<?int> { value = slot };
                let held = Holder<?int>.Full(slot);
                let made = Box<?int>.of(3);
                return (boxed.or(3) ?? 0)
                    + (held.or(3) ?? 0)
                    + (made.or(3) ?? 0)
                    + (viaConstraint(boxed) ?? 0);
            }
            """);

        Assert.False(de.HasErrors);
        Assert.NotNull(ir);
    }

    [Fact]
    public void Null_type_block_and_if_branches_lower_with_expected_optional_type()
    {
        var (ir, de) = TryLower("""
            fn blockNull(): ?int {
                return match (0) {
                    0 => { null },
                    _ => { null },
                };
            }

            fn ifNull(flag: bool): ?int {
                return if (flag) { null } else { 1 };
            }

            fn bothNull(flag: bool): ?int {
                return if (flag) { null } else { null };
            }

            fn matchNull(x: int): ?int {
                return match (x) {
                    0 => { null },
                    _ => x,
                };
            }
            """);

        Assert.False(de.HasErrors, string.Join("\n", de.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.NotNull(ir);
    }

    [Fact]
    public void Bare_generic_with_default_type_arg_and_generic_interface_default_lower_cleanly()
    {
        var (ir, de) = TryLower("""
            struct Bag<T = int> {
                value: T,
            }

            enum Opt<T = int> {
                Some(T),
                None,
            }

            interface Boxed<T = int> {
                static fn zero(): int { return 0; }
                fn identity(x: T): T { return x; }
            }

            struct IntBox :: [Boxed] { }

            fn f(): int {
                let b = Bag { value = 3 };
                let o: Opt = Opt.Some(4);
                let box = IntBox { };
                let v = match (o) {
                    Opt.Some(n) => n,
                    Opt.None => 0,
                };
                return b.value + v + IntBox.zero() + box.identity(5);
            }
            """);

        Assert.False(de.HasErrors, string.Join("\n", de.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.NotNull(ir);
    }

    [Fact]
    public void Captured_short_circuit_compound_assigns_and_lambda_addr_this_lower_cleanly()
    {
        var (ir, de) = TryLower("""
            fn bumpCounter(&c: Counter): int {
                c.n += 1;
                return c.n;
            }

            struct Counter {
                var n: int,

                pub mut fn makeBumper(): fn() -> int {
                    return (): int => bumpCounter(&this);
                }
            }

            fn f(): int {
                var a = true;
                var b = false;
                var c: ?int = null;
                let g = (): void => {
                    a &&= false;
                    b ||= true;
                    c ??= 42;
                };
                g();
                return c ?? 0;
            }
            """);

        Assert.False(de.HasErrors, string.Join("\n", de.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.NotNull(ir);
    }

    [Fact]
    public void Blanket_into_multi_interface_extend_owner_bounds_and_aliases_lower_cleanly()
    {
        var (ir, de) = TryLower("""
            interface From<T> {
                static fn from(v: T): Self;
            }

            interface Into<U> {
                fn into(): U;
            }

            extend<T, U :: [From<T>]> T :: [Into<U>] {
                fn into(): U {
                    return U.from(this);
                }
            }

            struct Seed {
                n: int,
            }

            struct Target :: [From<Seed>] {
                v: int,
                static fn from(s: Seed): Target {
                    return Target { v = s.n + 1 };
                }
            }

            interface Maker<T> {
                static fn make(v: T): int;
            }

            struct Own<T> {
                seed: T,
                fn run<U :: [Maker<T>]>(): int {
                    return U.make(this.seed);
                }
            }

            struct IntMaker :: [Maker<int>] {
                static fn make(v: int): int { return v * 2; }
            }

            struct Cell<T> {
                value: T,
            }

            extend Cell<int> :: From<int> & From<bool> {
                static fn from(x: int): Cell<int> { return Cell<int> { value = x }; }
                static fn from(b: bool): Cell<int> { return Cell<int> { value = if (b) 1 else 0 }; }
            }

            type IntCell = Cell<int>;

            fn takeInto(i: Into<Target>): int {
                return i.into().v;
            }

            fn viaConstraint<U, T :: [From<U>]>(u: U): T {
                return T.from(u);
            }

            fn main(): int {
                let boxed: Into<Target> = Seed { n = 3 };
                let own = Own<int> { seed = 4 };
                let c1 = IntCell { value = 5 };
                let c2 = Cell<int>.from(true);
                let c3: Cell<int> = viaConstraint(6);
                return boxed.into().v + takeInto(Seed { n = 2 }) + own.run<IntMaker>() + c1.value + c2.value + c3.value;
            }
            """);

        Assert.False(de.HasErrors, string.Join("\n", de.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.NotNull(ir);
    }

    [Fact]
    public void Qualified_module_var_write_and_place_lower_cleanly()
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de);
        comp.AddModule(new Parser(sm, sm.AddVirtual("store.lyr", "pub var count: int = 10;"), de).ParseModule(), "store");
        comp.AddModule(new Parser(sm, sm.AddVirtual("main.lyr", """
            import store;

            fn addTen(&v: int): void {
                v += 10;
            }

            fn main(): int {
                store.count = 20;
                store.count += 5;
                store.count++;
                addTen(&store.count);
                return store.count;
            }
            """), de).ParseModule());
        var binding = comp.Resolve();
        var types = Semantics.Analyze(comp, binding, de);
        Assert.False(de.HasErrors, string.Join("\n", de.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var ir = ModuleLowerer.Lower(comp, binding, types, de, verify: true, optimize: false);
        Assert.NotNull(ir);
    }

    [Fact]
    public void Comptime_failure_stack_trace_demangles_extension_and_overload_tags()
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de);
        comp.AddModule(new Parser(sm, sm.AddVirtual("main.lyr", """
            extend int {
                fn divBy(d: int): int {
                    return this / d;
                }
            }
            fn pick(x: int): int { return 10.divBy(x); }
            fn pick(x: int, y: int): int { return x + y; }
            fn main(): int { return comptime { pick(0) }; }
            """), de).ParseModule());
        var binding = comp.Resolve();
        var types = Semantics.Analyze(comp, binding, de);
        var hoisted = ModuleLowerer.Lower(comp, binding, types, de, verify: true, optimize: false, comptime: new ComptimeTable { Hoist = true });
        Assert.NotNull(hoisted);
        _ = Lyric.Ir.Interp.ComptimeEvaluator.Evaluate(hoisted!, types, de, Lyric.Ir.Interp.ComptimeEvaluator.DefaultBudget, overflowChecks: true);
        var ct = Assert.Single(de.Diagnostics, d => d.Code == "LYR-CT0001");
        Assert.NotEmpty(ct.Notes ?? []);
        foreach (var note in ct.Notes ?? [])
        {
            Assert.DoesNotContain("<extend>", note.Message);
            Assert.DoesNotContain("/1", note.Message);
        }
    }

    [Fact]
    public void Ffi_ergonomics_and_symmetric_literals_lower_and_verify_cleanly()
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var stdlib = Path.GetFullPath(Path.Combine(GoldenDir(), "..", "..", "..", "..", "stdlib5"));
        var comp = new Compilation(sm, de)
        {
            ModuleLoader = StdlibLoader.ForRoot(stdlib, sm, de),
        };
        comp.AddModule(new Parser(sm, sm.AddVirtual("main.lyr", """
            import std.ffi { CStr, Ptr, copyBytes };

            @Layout(C)
            struct Callbacks {
                onDone: ?extern "C" fn(Ptr<void>) -> void,
                measure: ?extern "C" fn(CStr) -> int,
                optMeasure: ?extern "C" fn(?CStr) -> int,
            }

            fn helper(s: CStr): int {
                return s.length();
            }

            fn main(): int {
                let cb = Callbacks { onDone = null, measure = helper, optMeasure = null };
                var x: uint32 = 42;
                unsafe {
                    let p = Ptr.of(&x);
                    p.write(99);
                    let p2 = Ptr<uint32>.fromAddress(p.address());
                    let b1 = p.cast<uint8>();
                    let b2 = p2.cast<uint8>();
                    copyBytes(b1, b2, 4);
                }
                let size: uint64 = 64 * 1024;
                let diff: int8 = 200 - 100;
                let picked = if (cb.measure != null) x else 0;
                var total = 0;
                if (let f = cb.measure) {
                    total = f("hello");
                }
                let _ = size + (diff as uint64) + (picked as uint64);
                return total;
            }
            """), de).ParseModule());
        var binding = comp.Resolve();
        var types = Semantics.Analyze(comp, binding, de);
        Assert.False(de.HasErrors, Render(de));
        var ir = ModuleLowerer.Lower(comp, binding, types, de, verify: true, optimize: false);
        Assert.NotNull(ir);
        var mainFn = ir!.Functions.First(f => f.Name.EndsWith("main", StringComparison.Ordinal));
        var ops = mainFn.Blocks.SelectMany(b => b.Insts).ToList();
        Assert.Contains(ops, op => op is PlaceAddress);
        Assert.Contains(ops, op => op is CallCPointer);
    }

    [Fact]
    public void Lowers_if_let_expression_variants_and_verifies()
    {
        var ir = Lower("""
            enum Res { Ok(int), Err(string) }

            fn f(opt: ?int, r: Res, flag: bool): int {
                let a = if (let v = opt) v else 0;
                let b = if (let .Ok(x) = r) { x + 1 } else { 0 };
                let c: ?int = if (let v = opt) v else null;
                let d = if (let v = opt) v else { return -1; };
                let e = if (let x = 42) x else 0;
                let g = if (flag) 1 else if (let v = opt) v else 2;
                return a + b + (c ?? 0) + d + e + g;
            }
            """);
        Assert.NotNull(ir);
    }

    [Fact]
    public void A_bang_that_does_nothing_lowers_to_the_value_without_a_test()
    {
        var f = Single("fn f(x: ?int, n: int): int { if (x == null) { return n!; } return x!; }");
        var ops = f.Blocks.SelectMany(b => b.Insts).ToList();

        // no unwrap is checked: the one 'OptGet' reads the narrowed name
        Assert.DoesNotContain(ops, op => op is OptGet { Checked: true });
    }

    /// <summary>A statement match whose arms each leave — by 'return', by 'throw' — ends the
    /// function: no path falls off it, and the verifier agrees.</summary>
    [Fact]
    public void A_match_that_returns_or_throws_in_every_arm_ends_the_function()
    {
        var module = LowerWithStdlib("""
            class Bad :: [Error] { pub fn message(): string { return "b"; } }
            enum Value { Number(int), Other }
            fn bare(v: Value): int throws Bad { match (v) { .Number(n) => { return n; } _ => throw Bad {}, } }
            fn main(): void { let _ = try! bare(Value.Number(1)); }
            """);

        Assert.Single(module.Functions, f => f.Name.EndsWith(".bare", StringComparison.Ordinal));
    }
}
