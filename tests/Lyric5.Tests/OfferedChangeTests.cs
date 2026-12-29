using Lyric.Core;

namespace Lyric5.Tests;

/// <summary>
/// A change a diagnostic offers leaves a program that compiles: one program for every place that
/// offers one, the change applied and the result compiled again. The catalogue's own programs go
/// through <c>lyric fix</c> in <see cref="CatalogTests"/>; they reach few of these places, and none
/// of the changes that wait for a reader.
/// </summary>
public class OfferedChangeTests
{
    private const string Errors = """
        struct A :: [Error] { fn message(): string { return "a"; } }
        struct B :: [Error] { fn message(): string { return "b"; } }

        fn fail(): void throws [A, B] { }

        """;

    private const string Fails = Errors + "fn g(): void throws [A, B] { fail(); }\nfn main(): void { }\n";

    private const string Each = """
        fn each(f: fn(&int) -> void): void {
            var total = 0;
            f(&total);
        }

        """;

    private const string Take = """
        fn take(a: int[]): void { let _ = a; }


        """;

    public static TheoryData<string, string> Changes => new()
    {
        // ------------------------------------------------------------------ the place mark (#72)
        { "bare lambda", Each + "fn main(): void { each(p => { p += 1; }); }\n" },
        { "parenthesized lambda", Each + "fn main(): void { each((p) => { p += 1; }); }\n" },
        { "trailing block", Each + "fn main(): void { each { p => p += 1; }; }\n" },

        // ------------------------------------------------------------------ a copy into an array
        { "view as argument", Take + "fn run(s: Slice<int>): void { take(s); }\nfn main(): void { run([1, 2][..]); }\n" },
        { "view expression", Take + "fn main(): void { let a = [1, 2, 3]; take(a[1..]); }\n" },
        { "view of a type parameter", "fn keep<T>(s: Slice<T>): T[] { return s; }\nfn main(): void { let _ = keep([1][..]); }\n" },
        { "inline array as argument", Take + "fn main(): void { let i: int[2] = [1, 2]; take(i); }\n" },
        { "view added to an array", "fn main(): void { let a = [1, 2, 3]; let both: int[] = [0] + a[1..]; let _ = both; }\n" },
        { "inline array added to an array", "fn main(): void { let i: int[2] = [1, 2]; let both: int[] = [0] + i; let _ = both; }\n" },
        { "a member of a view on an inline array in a frame",
            "fn main(): void { let i: int[2] = [2, 1]; let _ = i.iter(); }\n" },

        // ------------------------------------------------------------------ casts and conversions
        { "narrowing", "fn take(a: int32): void { let _ = a; }\nfn main(): void { let a = 5; take(a); }\n" },
        { "narrowing a sum", "fn take(a: int32): void { let _ = a; }\nfn main(): void { let a = 5; take(a + 1); }\n" },
        { "a difference as a comparison",
            "fn take(a: Ordering): void { let _ = a; }\nfn main(): void { let a = 5; take(a - 1); }\n" },
        { "walking a string", "fn main(): void { for (c in \"ab\") { let _ = c; } }\n" },

        // ------------------------------------------------------------------ the lexer and the parser
        { "float without a fraction", "fn main(): void { let x = 1.; let _ = x; }\n" },
        { "float without a whole part", "fn main(): void { let x = .5; let _ = x; }\n" },
        { "a cast before '<'", "fn main(): void { let a = 1; let b = a as int < 2; let _ = b; }\n" },
        { "':' for '=' in an initializer", "struct P { x: int, }\nfn main(): void { let p = P { x: 1 }; let _ = p; }\n" },
        { "'return' where a value stands", "fn f(x: ?int): int { let y = x ?? return 0; return y; }\nfn main(): void { let _ = f(1); }\n" },
        { "an inline array written '[T; N]'", "fn main(): void { let a: [int; 3] = [1, 2, 3]; let _ = a; }\n" },
        { "extern without an ABI", "extern fn abs(x: int32): int32;\nfn main(): void { let _ = abs(1i32); }\n" },
        { "'inline static'", "struct S { inline static fn f(): int { return 1; } }\nfn main(): void { let _ = S.f(); }\n" },
        { "thrown types without brackets", Errors + "fn g(): void throws A, B { try fail(); }\nfn main(): void { }\n" },
        { "a field ending with ';'", "struct P { x: int; y: int; }\nfn main(): void { let _ = P { x = 1, y = 2 }; }\n" },
        { "';' in an initializer", "struct P { x: int, y: int, }\nfn main(): void { let p = P { x = 1; y = 2 }; let _ = p; }\n" },
        { "';' after the last field", "struct P { x: int, }\nfn main(): void { let p = P { x = 1; }; let _ = p; }\n" },
        { "interfaces as a list",
            "interface I { } interface J { }\nstruct S :: [I, J] { }\nfn main(): void { let _ = S { }; }\n" },
        { "a body without braces", "fn main(): void { var n = 0; if (n == 0) n = 1; let _ = n; }\n" },
        { "caught types without brackets",
            Errors + "fn main(): void { try { try fail(); } catch (e in A, B) { let _ = e; } }\n" },
        { "caught types after ':'",
            Errors + "fn main(): void { try { try fail(); } catch (e: A, B) { let _ = e; } catch (_) { } }\n" },
        { "a missing ';'", "fn main(): void {\n    let a = 1\n    let _ = a;\n}\n" },

        // ------------------------------------------------------------------ another language's spelling
        { "'->' for a return type", "fn f(a: int) -> int { return a; }\nfn main(): void { let _ = f(1); }\n" },
        { "a function type without 'fn'", "fn g(f: (int) -> int): int { return f(1); }\nfn main(): void { let _ = g(x => x); }\n" },
        { "a function type of no parameter", "fn g(f: () -> int): int { return f(); }\nfn main(): void { let _ = g(() => 1); }\n" },
        { "'and'", "fn main(): void { let a = true; let _ = a and a; }\n" },
        { "'or' and 'not'", "fn main(): void { let a = true; if (a or not a) { } }\n" },
        { "'::' for a member", "struct C { static fn r(): int { return 1; } }\nfn main(): void { let _ = C::r(); }\n" },
        { "'::' in a pattern",
            "enum E { R, S, }\nfn f(e: E): int { return match (e) { E::R => 1, E.S => 2 }; }\nfn main(): void { let _ = f(E.R); }\n" },
        { "a print function without its import", "fn main(): void { println(\"a\"); }\n" },

        // ------------------------------------------------------------------ the type checker
        { "a mark missing", Fails },
        { "a second 'try'", Errors + "fn main(): void { try { try try fail(); } catch (_) { } }\n" },
        { "a variant's fields where a block is read",
            "enum E { V { x: int }, W, }\nfn main(): void { let e: E = if (1 > 0) { E.V { x = 1 } } else { E.W }; let _ = e; }\n" },
        { "a type argument left out",
            "fn pair<X, Y>(x: X, y: Y): void { let _ = x; let _ = y; }\nfn main(): void { pair<int>(1, \"a\"); }\n" },
        { "a '!' on a value", "fn main(): void { let a = 1; let b = a!; let _ = b; }\n" },

        // ------------------------------------------------------------------ warnings
        { "'var' never written again", "fn main(): void { var x = 1; let _ = x; }\n" },
        { "a deprecated function",
            "@Deprecated { message = \"old\", replacement = \"twice\" }\nfn double(x: int): int { return x * 2; }\n"
            + "fn twice(x: int): int { return x * 2; }\nfn main(): void { let _ = double(1); }\n" },
        { "an import nothing uses", "import std.io { print };\n\nfn main(): void { }\n" },
        { "a name of an import nothing uses",
            "import std.io { println, print };\n\nfn main(): void { println(\"a\"); }\n" },
        { "the first name of an import nothing uses",
            "import std.io { print, println };\n\nfn main(): void { println(\"a\"); }\n" },
        { "'while (true)'",
            "@Warn(\"loop-instead-of-while-true\")\nfn main(): void { var n = 0; while (true) { n += 1; if (n > 2) { break; } } }\n" },
        { "a 'return' that ends a body", "@Warn(\"needless-return\")\nfn main(): void { return; }\n" },
        { "'x = x++'", "fn main(): void { var x = 0; x = x++; let _ = x; }\n" },
        { "'x = x'", "fn main(): void { var x = 0; x += 1; x = x; let _ = x; }\n" },
    };

    [Theory]
    [MemberData(nameof(Changes))]
    public void An_offered_change_leaves_a_program_that_compiles(string what, string program)
    {
        var found = TestCompiler.Lower("src/main.lyr", program);
        // per finding its first change, and of those that cross each other the first
        var changes = new List<(string Code, Replacement Change)>();
        foreach (var (code, change) in found.Diagnostics.Diagnostics
                     .Select(d => (d.Code, Change: (d.Notes ?? []).Select(n => n.Fix).FirstOrDefault(f => f is not null)))
                     .Where(d => d.Change is not null)
                     .Select(d => (d.Code, d.Change!.Value))
                     .OrderBy(d => d.Item2.Span.Start))
            if (changes.Count == 0 || changes[^1].Change.Span.End <= change.Span.Start)
                changes.Add((code, change));
        Assert.True(changes.Count > 0, $"{what}: nothing offers a change: {Said(found.Diagnostics)}");

        var changed = SourceEdits.Apply(program, changes.Select(c => c.Change));
        var after = TestCompiler.Lower("src/main.lyr", changed).Diagnostics;

        Assert.False(after.Diagnostics.Any(d => d.Severity == Severity.Error || changes.Any(c => c.Code == d.Code)),
            $"{what}: after the change\n{changed}\n{Said(after)}");
    }

    /// <summary>A ';' that recovery asks for on a line that is broken already repairs nothing, so
    /// no change is offered there: <c>lyric fix</c> would write one before the '}'.</summary>
    [Fact]
    public void A_broken_line_offers_no_safe_semicolon()
    {
        var found = TestCompiler.Lower("src/main.lyr",
            "struct P { x: int, }\nfn main(): void { let p = P { x 1 }; let _ = p; }\n").Diagnostics;

        Assert.Contains(found.Diagnostics, d => d.Code == "LYR-PAR0016");
        Assert.DoesNotContain(found.Diagnostics.SelectMany(d => d.Notes ?? []),
            n => n.Fix is { Applicability: Applicability.Safe });
    }

    private static string Said(DiagnosticEngine diagnostics)
    {
        var text = new StringWriter();
        diagnostics.RenderText(text);
        return text.ToString();
    }
}
