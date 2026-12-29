using System.Text.Json;

namespace Lyric.Tests.Lsp;

/// <summary>
/// Extract variable and inline variable, through the protocol: each applied case is a program with
/// its selection marked, the program it must become, and a check that the result still compiles
/// with nothing the original did not already say; each refusal is a program in which the
/// refactoring would change what the program does, and the word its reason must contain.
///
/// <para>Marks: <c>‹…›</c> is the selection, <c>§</c> the cursor. The expected texts were written
/// before the first run.</para>
/// </summary>
public sealed class RefactorVariableTests : IAsyncLifetime
{
    private RefactorHarness _h = null!;

    public async Task InitializeAsync()
    {
        _h = new RefactorHarness();
        await _h.StartAsync();
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    internal const string Extract = "refactor.extract";
    internal const string Inline = "refactor.inline";

    private const string Head = "import std.io { println };\n\n";

    internal sealed record Applied(string Name, string Marked, string After, string TitleHas = "");

    internal sealed record Refused(string Name, string Marked, string ReasonHas);

    // ------------------------------------------------------------------ extract: applied

    private static readonly Applied[] ExtractApplied =
    [
        new("a sum on the left of a plus gets the plain name",
            Head + "fn main(): void {\n    let a = 3;\n    let b = 4;\n    let c = ‹a * b› + 1;\n    println(f\"{c}\");\n}\n",
            Head + "fn main(): void {\n    let a = 3;\n    let b = 4;\n    let value = a * b;\n    let c = value + 1;\n    println(f\"{c}\");\n}\n"),

        new("a method call is named after the method",
            Head + "struct P {\n    x: int,\n    fn twice(): int { return this.x * 2; }\n}\n\nfn main(): void {\n    let p = P { x = 4 };\n    println(f\"{‹p.twice()› + 1}\");\n}\n",
            Head + "struct P {\n    x: int,\n    fn twice(): int { return this.x * 2; }\n}\n\nfn main(): void {\n    let p = P { x = 4 };\n    let twice = p.twice();\n    println(f\"{twice + 1}\");\n}\n"),

        new("a field read in an if condition goes before the if",
            Head + "struct P { x: int }\n\nfn main(): void {\n    let p = P { x = 4 };\n    if (‹p.x› > 3) {\n        println(\"big\");\n    }\n}\n",
            Head + "struct P { x: int }\n\nfn main(): void {\n    let p = P { x = 4 };\n    let x = p.x;\n    if (x > 3) {\n        println(\"big\");\n    }\n}\n"),

        new("inside a loop body the binding stays in the body",
            Head + "fn main(): void {\n    var i = 0;\n    while (i < 3) {\n        println(f\"{‹i * 2›}\");\n        i += 1;\n    }\n}\n",
            Head + "fn main(): void {\n    var i = 0;\n    while (i < 3) {\n        let value = i * 2;\n        println(f\"{value}\");\n        i += 1;\n    }\n}\n"),

        new("parentheses around the selection stay",
            "fn calc(a: int, b: int): int {\n    return (‹a + b›) * 2;\n}\n\nfn main(): int {\n    return calc(1, 2);\n}\n",
            "fn calc(a: int, b: int): int {\n    let value = a + b;\n    return (value) * 2;\n}\n\nfn main(): int {\n    return calc(1, 2);\n}\n"),

        new("the tail of a value block is bound before the tail",
            "fn pick(a: int): int {\n    let r = if (a > 0) {\n        let t = a * 3;\n        ‹t + 1›\n    } else {\n        0\n    };\n    return r;\n}\n\nfn main(): int {\n    return pick(1);\n}\n",
            "fn pick(a: int): int {\n    let r = if (a > 0) {\n        let t = a * 3;\n        let value = t + 1;\n        value\n    } else {\n        0\n    };\n    return r;\n}\n\nfn main(): int {\n    return pick(1);\n}\n"),

        new("the iterable of a for is evaluated once, before the loop",
            Head + "fn make(n: int): int[] { return [n, n + 1]; }\n\nfn main(): void {\n    for (x in ‹make(3)›) {\n        println(f\"{x}\");\n    }\n}\n",
            Head + "fn make(n: int): int[] { return [n, n + 1]; }\n\nfn main(): void {\n    let value = make(3);\n    for (x in value) {\n        println(f\"{x}\");\n    }\n}\n"),

        new("an argument after pure arguments",
            Head + "fn add(a: int, b: int): int { return a + b; }\n\nfn main(): void {\n    let a = 1;\n    let b = 2;\n    println(f\"{add(a, ‹b * 2›)}\");\n}\n",
            Head + "fn add(a: int, b: int): int { return a + b; }\n\nfn main(): void {\n    let a = 1;\n    let b = 2;\n    let value = b * 2;\n    println(f\"{add(a, value)}\");\n}\n"),

        new("a var read after a call that cannot change it",
            Head + "fn bump(): int { return 1; }\nfn two(a: int, b: int): int { return a + b; }\n\nfn main(): void {\n    var v = 5;\n    println(f\"{two(bump(), ‹v›)}\");\n}\n",
            Head + "fn bump(): int { return 1; }\nfn two(a: int, b: int): int { return a + b; }\n\nfn main(): void {\n    var v = 5;\n    let value = v;\n    println(f\"{two(bump(), value)}\");\n}\n"),

        new("an implicit member is bound with the type it had",
            Head + "enum Color { Red, Green }\n\nfn paint(c: Color): int {\n    return match (c) {\n        .Red => 1,\n        .Green => 2,\n    };\n}\n\nfn main(): void {\n    println(f\"{paint(‹.Red›)}\");\n}\n",
            Head + "enum Color { Red, Green }\n\nfn paint(c: Color): int {\n    return match (c) {\n        .Red => 1,\n        .Green => 2,\n    };\n}\n\nfn main(): void {\n    let value: Color = .Red;\n    println(f\"{paint(value)}\");\n}\n"),

        new("a literal that took the type of the parameter keeps it",
            Head + "fn take(n: int8): int8 { return n; }\n\nfn main(): void {\n    println(f\"{take(‹5›)}\");\n}\n",
            Head + "fn take(n: int8): int8 { return n; }\n\nfn main(): void {\n    let value: int8 = 5;\n    println(f\"{take(value)}\");\n}\n"),

        new("an empty array literal is written with its type",
            Head + "fn count(xs: int[]): int { return xs.length(); }\n\nfn main(): void {\n    println(f\"{count(‹[]›)}\");\n}\n",
            Head + "fn count(xs: int[]): int { return xs.length(); }\n\nfn main(): void {\n    let value: int[] = [];\n    println(f\"{count(value)}\");\n}\n"),

        new("a lambda without parameter types is written with its function type",
            Head + "fn apply(f: fn(int) -> int, v: int): int { return f(v); }\n\nfn main(): void {\n    println(f\"{apply(‹x => x + 1›, 3)}\");\n}\n",
            Head + "fn apply(f: fn(int) -> int, v: int): int { return f(v); }\n\nfn main(): void {\n    let value: fn(int) -> int = x => x + 1;\n    println(f\"{apply(value, 3)}\");\n}\n"),

        new("a struct value read is copied to the name",
            Head + "struct V { x: int }\nstruct B { v: V }\n\nfn show(v: V): void { println(f\"{v.x}\"); }\n\nfn main(): void {\n    let b = B { v = V { x = 7 } };\n    show(‹b.v›);\n}\n",
            Head + "struct V { x: int }\nstruct B { v: V }\n\nfn show(v: V): void { println(f\"{v.x}\"); }\n\nfn main(): void {\n    let b = B { v = V { x = 7 } };\n    let v = b.v;\n    show(v);\n}\n"),

        new("a try travels with the expression it marks",
            Head + "fn risky(n: int): int throws { return n; }\n\nfn main(): void throws {\n    let r = ‹try risky(2) + 1›;\n    println(f\"{r}\");\n}\n",
            Head + "fn risky(n: int): int throws { return n; }\n\nfn main(): void throws {\n    let value = try risky(2) + 1;\n    let r = value;\n    println(f\"{r}\");\n}\n"),

        new("a shorthand field is written out around the name",
            Head + "struct P { x: int }\n\nfn main(): void {\n    let x = 4;\n    let p = P { ‹x› };\n    println(f\"{p.x}\");\n}\n",
            Head + "struct P { x: int }\n\nfn main(): void {\n    let x = 4;\n    let value = x;\n    let p = P { x = value };\n    println(f\"{p.x}\");\n}\n"),

        new("the second action replaces every occurrence",
            Head + "fn main(): void {\n    let a = 3;\n    let b = 4;\n    println(f\"{‹a * b›}\");\n    println(f\"{a * b + 1}\");\n}\n",
            Head + "fn main(): void {\n    let a = 3;\n    let b = 4;\n    let value = a * b;\n    println(f\"{value}\");\n    println(f\"{value + 1}\");\n}\n", "occurrences"),

        new("an occurrence inside a branch is replaced too",
            Head + "fn main(): void {\n    let a = 3;\n    let b = 4;\n    let c = ‹a * b›;\n    if (c > 0) {\n        println(f\"{a * b}\");\n    }\n}\n",
            Head + "fn main(): void {\n    let a = 3;\n    let b = 4;\n    let value = a * b;\n    let c = value;\n    if (c > 0) {\n        println(f\"{value}\");\n    }\n}\n", "occurrences"),

        new("a non-ASCII text before the selection does not move it",
            Head + "fn main(): void {\n    let s = \"héllo 😀 wörld\";\n    let n = 2;\n    let m = ‹n * 3› + 1;\n    println(f\"{s} {m}\");\n}\n",
            Head + "fn main(): void {\n    let s = \"héllo 😀 wörld\";\n    let n = 2;\n    let value = n * 3;\n    let m = value + 1;\n    println(f\"{s} {m}\");\n}\n"),

        new("a statement that shares its line gets the binding on the same line",
            Head + "fn main(): void {\n    let a = 2;\n    if (a > 1) { println(f\"{‹a * 5›}\"); }\n}\n",
            Head + "fn main(): void {\n    let a = 2;\n    if (a > 1) { let value = a * 5; println(f\"{value}\"); }\n}\n"),
    ];

    [Fact]
    public async Task Each_extraction_gives_the_program_it_was_written_to_give()
    {
        var failures = new List<string>();
        foreach (var c in ExtractApplied)
        {
            var (after, problem) = await ApplyAsync(c.Marked, Extract, c.TitleHas);
            if (problem is not null) failures.Add($"{c.Name}: {problem}");
            else if (after != c.After) failures.Add($"{c.Name}:\n--- got\n{after}--- wanted\n{c.After}");
        }

        Assert.True(failures.Count == 0, string.Join("\n\n", failures));
    }

    // ------------------------------------------------------------------ extract: refused

    private static readonly Refused[] ExtractRefused =
    [
        new("right of &&",
            Head + "fn main(): void {\n    let a = 3;\n    if (a > 0 && ‹a * 2 > 3›) { println(\"x\"); }\n}\n", "&&"),
        new("right of ||",
            Head + "fn main(): void {\n    let a = 3;\n    if (a > 0 || ‹a * 2 > 3›) { println(\"x\"); }\n}\n", "||"),
        new("right of ??",
            Head + "fn main(): void {\n    let x: ?int = null;\n    let y = 2;\n    let r = x ?? ‹y + 1›;\n    println(f\"{r}\");\n}\n", "??"),
        new("a branch of an if expression",
            Head + "fn main(): void {\n    let a = 3;\n    let r = if (a > 0) ‹a + 1› else 0;\n    println(f\"{r}\");\n}\n", "branch"),
        new("a match arm",
            Head + "fn main(): void {\n    let a = 3;\n    let r = match (a) {\n        1 => ‹a + 1›,\n        _ => 0,\n    };\n    println(f\"{r}\");\n}\n", "arm"),
        new("a match guard",
            Head + "fn main(): void {\n    let a = 3;\n    let r = match (a) {\n        n if ‹n > 2› => 1,\n        _ => 0,\n    };\n    println(f\"{r}\");\n}\n", "arm"),
        new("a while condition",
            Head + "fn main(): void {\n    var i = 0;\n    while (‹i < 3›) {\n        i += 1;\n    }\n    println(f\"{i}\");\n}\n", "loop"),
        new("an expression lambda body",
            Head + "fn main(): void {\n    let f = (x: int) => ‹x + 1›;\n    println(f\"{f(1)}\");\n}\n", "function value"),
        new("a defer",
            Head + "fn main(): void {\n    let a = 3;\n    defer println(f\"{‹a + 1›}\");\n    println(\"x\");\n}\n", "defer"),
        new("an else-if condition",
            Head + "fn main(): void {\n    let a = 3;\n    if (a > 5) {\n        println(\"x\");\n    } else if (‹a > 2›) {\n        println(\"y\");\n    }\n}\n", "else if"),
        new("after a call that acts",
            Head + "fn bump(): int { println(\"bump\"); return 1; }\nfn two(a: int, b: int): int { return a + b; }\n\nfn main(): void {\n    let a = 3;\n    println(f\"{two(bump(), ‹a + 1›)}\");\n}\n", "before"),
        new("a call that acts after another that acts",
            Head + "fn bump(): int { println(\"bump\"); return 1; }\nfn two(a: int, b: int): int { return a + b; }\n\nfn main(): void {\n    println(f\"{two(bump(), ‹bump()›)}\");\n}\n", "before"),
        new("an assignment target",
            Head + "struct P { var x: int }\n\nfn main(): void {\n    var p = P { x = 1 };\n    ‹p.x› = 5;\n    println(f\"{p.x}\");\n}\n", "written"),
        new("the root of an assignment target",
            Head + "fn main(): void {\n    var xs = [1, 2];\n    ‹xs›[0] = 5;\n    println(f\"{xs[0]}\");\n}\n", "written"),
        new("a receiver of a mutating method",
            Head + "struct C {\n    var n: int,\n    mut fn inc(): void { this.n += 1; }\n}\n\nfn main(): void {\n    var c = C { n = 0 };\n    ‹c›.inc();\n    println(f\"{c.n}\");\n}\n", "changes"),
        new("a place argument",
            Head + "fn bump(&n: int): void { n += 1; }\n\nfn main(): void {\n    var v = 1;\n    bump(&‹v›);\n    println(f\"{v}\");\n}\n", "&"),
        new("a callee name",
            Head + "fn double(n: int): int { return n * 2; }\n\nfn main(): void {\n    println(f\"{‹double›(2)}\");\n}\n", "called"),
        new("a type name",
            Head + "enum Color { Red, Green }\n\nfn code(c: Color): int {\n    return match (c) {\n        .Red => 1,\n        .Green => 2,\n    };\n}\n\nfn main(): void {\n    let c = ‹Color›.Red;\n    println(f\"{code(c)}\");\n}\n", "type"),
        new("a pattern",
            Head + "fn main(): void {\n    let a = 3;\n    let r = match (a) {\n        ‹1› => 1,\n        _ => 0,\n    };\n    println(f\"{r}\");\n}\n", "pattern"),
        new("a void call",
            Head + "fn main(): void {\n    ‹println(\"x\")›;\n}\n", "void"),
        new("a never expression",
            Head + "fn main(): int {\n    return ‹panic(\"boom\")›;\n}\n", "never"),
        new("a null that has no type of its own",
            Head + "fn use(n: ?int): int { return n ?? 0; }\n\nfn main(): void {\n    println(f\"{use(‹null›)}\");\n}\n", "cannot be written"),
        new("a call inside a try",
            Head + "fn risky(n: int): int throws { return n; }\n\nfn main(): void throws {\n    let r = try ‹risky(2)› + 1;\n    println(f\"{r}\");\n}\n", "try"),
        new("not exactly one expression",
            Head + "fn main(): void {\n    let a = 3;\n    let r = ‹a + 1› * 2;\n    println(f\"{r}\");\n}\n", "exactly one expression"),
        new("the initializer of a const",
            Head + "fn main(): void {\n    const a = ‹2 * 3› + 1;\n    println(f\"{a}\");\n}\n", "const"),
        new("the condition of a comptime assert",
            Head + "const size = 4;\n\nfn main(): void {\n    comptime assert(‹size > 0›, \"some\");\n    println(f\"{size}\");\n}\n", "kind of expression"),
        new("a part of that condition",
            Head + "const size = 4;\n\nfn main(): void {\n    comptime assert(‹size * 2› > 0, \"some\");\n    println(f\"{size}\");\n}\n", "compiled"),
        new("the text of a comptime assert",
            Head + "fn main(): void {\n    comptime assert(true, ‹\"some\"›);\n    println(\"x\");\n}\n", "compiled"),
        new("a global initializer",
            Head + "let base = ‹2 * 3›;\n\nfn main(): void {\n    println(f\"{base}\");\n}\n", "statement"),
    ];

    [Fact]
    public async Task Each_refused_extraction_says_why()
    {
        var failures = new List<string>();
        foreach (var c in ExtractRefused)
        {
            var (_, problem) = await RefuseAsync(c.Marked, Extract, c.ReasonHas);
            if (problem is not null) failures.Add($"{c.Name}: {problem}");
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    // ------------------------------------------------------------------ inline: applied

    private static readonly Applied[] InlineApplied =
    [
        new("one use is replaced and the declaration goes",
            Head + "fn main(): void {\n    let a = 3;\n    let §b = a * 2;\n    println(f\"{b}\");\n}\n",
            Head + "fn main(): void {\n    let a = 3;\n    println(f\"{a * 2}\");\n}\n"),

        new("an operand that binds looser gets parentheses",
            Head + "fn main(): void {\n    let a = 1;\n    let b = 2;\n    let §s = a + b;\n    let r = s * 2;\n    println(f\"{r}\");\n}\n",
            Head + "fn main(): void {\n    let a = 1;\n    let b = 2;\n    let r = (a + b) * 2;\n    println(f\"{r}\");\n}\n"),

        new("an operand of a prefix operator gets parentheses",
            Head + "fn main(): void {\n    let a = 1;\n    let §s = a + 2;\n    let r = -s;\n    println(f\"{r}\");\n}\n",
            Head + "fn main(): void {\n    let a = 1;\n    let r = -(a + 2);\n    println(f\"{r}\");\n}\n"),

        new("a cast operand gets parentheses",
            Head + "fn main(): void {\n    let a = 1;\n    let §s = a + 2;\n    let r = s as float;\n    println(f\"{r}\");\n}\n",
            Head + "fn main(): void {\n    let a = 1;\n    let r = (a + 2) as float;\n    println(f\"{r}\");\n}\n"),

        new("an equal-precedence right operand gets parentheses",
            Head + "fn main(): void {\n    let a = 10;\n    let b = 3;\n    let §s = a - b;\n    let r = 20 - s;\n    println(f\"{r}\");\n}\n",
            Head + "fn main(): void {\n    let a = 10;\n    let b = 3;\n    let r = 20 - (a - b);\n    println(f\"{r}\");\n}\n"),

        new("an equal-precedence left operand does not",
            Head + "fn main(): void {\n    let a = 10;\n    let b = 3;\n    let §s = a - b;\n    let r = s - 1;\n    println(f\"{r}\");\n}\n",
            Head + "fn main(): void {\n    let a = 10;\n    let b = 3;\n    let r = a - b - 1;\n    println(f\"{r}\");\n}\n"),

        new("a pure value used twice is written twice",
            Head + "fn main(): void {\n    let a = 1;\n    let §t = a + 1;\n    println(f\"{t} {t}\");\n}\n",
            Head + "fn main(): void {\n    let a = 1;\n    println(f\"{a + 1} {a + 1}\");\n}\n"),

        new("the comment above the declaration stays",
            Head + "fn main(): void {\n    let a = 1;\n    // the doubled value\n    let §d = a * 2;\n    println(f\"{d}\");\n}\n",
            Head + "fn main(): void {\n    let a = 1;\n    // the doubled value\n    println(f\"{a * 2}\");\n}\n"),

        new("a comment at the end of the declaration's line goes with it",
            Head + "fn main(): void {\n    let a = 1;\n    let §d = a * 2; // doubled\n    println(f\"{d}\");\n}\n",
            Head + "fn main(): void {\n    let a = 1;\n    println(f\"{a * 2}\");\n}\n"),

        new("a shorthand field is written out",
            Head + "struct P { x: int }\n\nfn main(): void {\n    let a = 1;\n    let §x = a + 1;\n    let p = P { x };\n    println(f\"{p.x}\");\n}\n",
            Head + "struct P { x: int }\n\nfn main(): void {\n    let a = 1;\n    let p = P { x = a + 1 };\n    println(f\"{p.x}\");\n}\n"),

        new("a struct value used as a receiver is grouped",
            Head + "struct P { x: int }\n\nfn main(): void {\n    let §q = P { x = 1 };\n    println(f\"{q.x}\");\n}\n",
            Head + "struct P { x: int }\n\nfn main(): void {\n    println(f\"{(P { x = 1 }).x}\");\n}\n"),

        new("an if expression in a hole is grouped",
            Head + "fn main(): void {\n    let c = true;\n    let §m = if (c) 1 else 2;\n    println(f\"{m}\");\n}\n",
            Head + "fn main(): void {\n    let c = true;\n    println(f\"{(if (c) 1 else 2)}\");\n}\n"),

        new("a lambda that is called is grouped",
            Head + "fn main(): void {\n    let §f = (x: int) => x + 1;\n    println(f\"{f(2)}\");\n}\n",
            Head + "fn main(): void {\n    println(f\"{((x: int) => x + 1)(2)}\");\n}\n"),

        new("a value that reads nothing goes into a function value",
            Head + "fn main(): void {\n    let §k = 3;\n    let f = (x: int) => x + k;\n    println(f\"{f(1)}\");\n}\n",
            Head + "fn main(): void {\n    let f = (x: int) => x + 3;\n    println(f\"{f(1)}\");\n}\n"),

        new("an initializer that acts goes to the next statement that uses it",
            Head + "fn next(): int { println(\"next\"); return 1; }\n\nfn main(): void {\n    let §r = next();\n    println(f\"{r}\");\n}\n",
            Head + "fn next(): int { println(\"next\"); return 1; }\n\nfn main(): void {\n    println(f\"{next()}\");\n}\n"),

        new("what comes between may be a quiet binding",
            Head + "fn next(): int { println(\"next\"); return 1; }\n\nfn main(): void {\n    let §r = next();\n    let z = 5;\n    println(f\"{r} {z}\");\n}\n",
            Head + "fn next(): int { println(\"next\"); return 1; }\n\nfn main(): void {\n    let z = 5;\n    println(f\"{next()} {z}\");\n}\n"),

        new("the cursor may stand on a use",
            Head + "fn main(): void {\n    let a = 3;\n    let b = a * 2;\n    println(f\"{§b}\");\n}\n",
            Head + "fn main(): void {\n    let a = 3;\n    println(f\"{a * 2}\");\n}\n"),

        new("a declared type that adds nothing is dropped with the declaration",
            Head + "fn main(): void {\n    let a = 3;\n    let §b: int = a * 2;\n    println(f\"{b}\");\n}\n",
            Head + "fn main(): void {\n    let a = 3;\n    println(f\"{a * 2}\");\n}\n"),

        new("a use in a branch of a value that reads nothing that changes",
            Head + "fn main(): void {\n    let a = 1.5;\n    let §s = a * 2.0;\n    if (a > 1.0) {\n        println(f\"{s}\");\n    }\n}\n",
            Head + "fn main(): void {\n    let a = 1.5;\n    if (a > 1.0) {\n        println(f\"{a * 2.0}\");\n    }\n}\n"),
    ];

    [Fact]
    public async Task Each_inlining_gives_the_program_it_was_written_to_give()
    {
        var failures = new List<string>();
        foreach (var c in InlineApplied)
        {
            var (after, problem) = await ApplyAsync(c.Marked, Inline, c.TitleHas);
            if (problem is not null) failures.Add($"{c.Name}: {problem}");
            else if (after != c.After) failures.Add($"{c.Name}:\n--- got\n{after}--- wanted\n{c.After}");
        }

        Assert.True(failures.Count == 0, string.Join("\n\n", failures));
    }

    // ------------------------------------------------------------------ inline: refused

    private static readonly Refused[] InlineRefused =
    [
        new("a var", Head + "fn main(): void {\n    var §n = 1;\n    println(f\"{n}\");\n}\n", "var"),
        new("a const", Head + "fn main(): void {\n    const §n = 1;\n    println(f\"{n}\");\n}\n", "const"),
        new("never used", Head + "fn main(): void {\n    let §n = 1;\n}\n", "never used"),
        new("destructured",
            Head + "fn main(): void {\n    let (§a, b) = (1, 2);\n    println(f\"{a} {b}\");\n}\n", "pattern"),
        new("a loop variable", Head + "fn main(): void {\n    for (§x in [1, 2]) {\n        println(f\"{x}\");\n    }\n}\n", "pattern"),
        new("an initializer that acts, used twice",
            Head + "fn next(): int { println(\"n\"); return 1; }\n\nfn main(): void {\n    let §r = next();\n    println(f\"{r} {r}\");\n}\n", "again"),
        new("an initializer that acts, not used right after",
            Head + "fn next(): int { println(\"n\"); return 1; }\nfn other(): void { println(\"o\"); }\n\nfn main(): void {\n    let §r = next();\n    other();\n    println(f\"{r}\");\n}\n", "comes between"),
        new("an initializer that acts, used in a function value",
            Head + "fn next(): int { println(\"n\"); return 1; }\n\nfn main(): void {\n    let §r = next();\n    let f = () => r + 1;\n    println(f\"{f()}\");\n}\n", "later"),
        new("an initializer that acts, used in a branch",
            Head + "fn next(): int { println(\"n\"); return 1; }\n\nfn main(): void {\n    let §r = next();\n    if (true) {\n        println(f\"{r}\");\n    }\n}\n", "sometimes"),
        new("an initializer that acts, used in a loop",
            Head + "fn next(): int { println(\"n\"); return 1; }\n\nfn main(): void {\n    let §r = next();\n    var i = 0;\n    while (i < 2) {\n        println(f\"{r}\");\n        i += 1;\n    }\n}\n", "more than once"),
        new("what the initializer reads is written in between",
            Head + "fn main(): void {\n    var n = 1;\n    let §m = n + 1;\n    n = 5;\n    println(f\"{m} {n}\");\n}\n", "comes between"),
        new("a name that means something else at the use",
            Head + "fn main(): void {\n    let a = 1.5;\n    let §s = a * 2.0;\n    if (true) {\n        let a = 100.0;\n        println(f\"{s} {a}\");\n    }\n}\n", "something else"),
        new("a name captured by a parameter at the use",
            Head + "fn main(): void {\n    let a = 1.5;\n    let §s = a * 2.0;\n    let f = (a: float) => s + a;\n    println(f\"{f(1.0)}\");\n}\n", "something else"),
        new("a declared type that changes the value",
            Head + "fn main(): void {\n    let §x: float = 1;\n    println(f\"{x}\");\n}\n", "declared type"),
        new("an object used twice",
            Head + "fn main(): void {\n    let §xs = [1, 2];\n    println(f\"{xs.length()} {xs.length()}\");\n}\n", "another"),
    ];

    [Fact]
    public async Task Each_refused_inlining_says_why()
    {
        var failures = new List<string>();
        foreach (var c in InlineRefused)
        {
            var (_, problem) = await RefuseAsync(c.Marked, Inline, c.ReasonHas);
            if (problem is not null) failures.Add($"{c.Name}: {problem}");
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    // ------------------------------------------------------------------ the program still prints the same

    /// <summary>The cases whose programs are built and run before and after: the ones that move
    /// evaluation (a binding before a statement, a value written where a name stood), which is where
    /// a refactoring that changes meaning would show.</summary>
    private static readonly string[] RunNames =
    [
        "a sum on the left of a plus gets the plain name",
        "a method call is named after the method",
        "inside a loop body the binding stays in the body",
        "the iterable of a for is evaluated once, before the loop",
        "an implicit member is bound with the type it had",
        "a literal that took the type of the parameter keeps it",
        "a lambda without parameter types is written with its function type",
        "a struct value read is copied to the name",
        "a try travels with the expression it marks",
        "the second action replaces every occurrence",
        "a shorthand field is written out around the name",
        "an operand that binds looser gets parentheses",
        "an equal-precedence right operand gets parentheses",
        "a shorthand field is written out",
        "a struct value used as a receiver is grouped",
        "an initializer that acts goes to the next statement that uses it",
        "what comes between may be a quiet binding",
        "a lambda that is called is grouped",
    ];

    /// <summary>Builds a package whose modules are the programs (each with its <c>main</c> renamed
    /// <c>run</c>) and whose own <c>main</c> calls them in turn under a label, runs the binary, and
    /// returns what it printed and its exit code. The directory is reused, so the runtime is compiled
    /// once for both directions.</summary>
    internal static (int Exit, string Out) Execute(string dir, IReadOnlyList<string> programs)
    {
        if (Directory.Exists(Path.Combine(dir, "src"))) Directory.Delete(Path.Combine(dir, "src"), recursive: true);
        Directory.CreateDirectory(Path.Combine(dir, "src"));
        File.WriteAllText(Path.Combine(dir, "lyric.toml"), "[package]\nname = \"app\"\nversion = \"0.1.0\"\n");

        var main = new System.Text.StringBuilder("import std.io { println };\n");
        var calls = new System.Text.StringBuilder();
        for (var i = 0; i < programs.Count; i++)
        {
            var throws = programs[i].Contains("main(): void throws", StringComparison.Ordinal);
            var renamed = programs[i].Replace("fn main(): void", "pub fn run(): void");
            File.WriteAllText(Path.Combine(dir, "src", $"c{i}.lyr"), renamed);
            main.Append($"import app.c{i} {{ run as run{i} }};\n");
            calls.Append($"    println(\"== {i}\");\n    {(throws ? "try " : "")}run{i}();\n");
        }

        File.WriteAllText(Path.Combine(dir, "src", "main.lyr"), main + "\nfn main(): void throws {\n" + calls + "}\n");

        var host = Lyric5.Toolchain.Target.Host;
        var exe = Path.Combine(dir, "out", "debug", host.Triple, "app" + host.ExecutableSuffix);
        if (File.Exists(exe)) File.Delete(exe);

        var build = Start("dotnet", [Path.Combine(AppContext.BaseDirectory, "lyric.dll"), "build", "-C", dir]);
        Assert.True(build.Exit == 0 && File.Exists(exe), "the programs do not build:\n" + build.Out);

        return Start(exe, []);
    }

    private static (int Exit, string Out) Start(string file, string[] arguments) =>
        ChildProcess.Run(file, arguments, TimeSpan.FromMinutes(5));

    /// <summary>A fact that builds native programs: skipped, and said so, where there is no C compiler.</summary>
    public sealed class NativeFactAttribute : FactAttribute
    {
        public NativeFactAttribute()
        {
            if (Lyric5.Toolchain.CCompiler.Locate() is null) Skip = "no C compiler (zig) is installed to build the programs with";
        }
    }

    [NativeFact]
    public async Task A_program_prints_the_same_after_a_refactoring()
    {
        var cases = ExtractApplied.Select(c => (c, Extract)).Concat(InlineApplied.Select(c => (c, Inline)))
            .Where(c => RunNames.Contains(c.c.Name)).ToArray();
        Assert.Equal(RunNames.Length, cases.Length);

        var before = new List<string>();
        var after = new List<string>();
        var failures = new List<string>();

        // The same edits where a sibling that only computes comes first: applied, and the output kept.
        var controls = new List<(string Name, string Marked, string Kind)>();
        foreach (var (kind, statement) in Sites)
        {
            controls.Add(("extract, " + kind, Program(statement, "k - 2", "‹b.n›"), Extract));
            controls.Add(("inline, " + kind, Program("let §c = b.n;\n    " + statement, "k - 2", "c"), Inline));
        }

        foreach (var (name, marked, kind) in controls)
        {
            var (result, problem) = await ApplyAsync(marked, kind, "");
            if (problem is not null) { failures.Add($"{name}: {problem}"); continue; }
            before.Add(RefactorHarness.Unmarked(marked).Text);
            after.Add(result!);
        }
        foreach (var (c, kind) in cases)
        {
            var (result, problem) = await ApplyAsync(c.Marked, kind, c.TitleHas);
            if (problem is not null) { failures.Add($"{c.Name}: {problem}"); continue; }
            before.Add(RefactorHarness.Unmarked(c.Marked).Text);
            after.Add(result!);
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));

        var dir = Path.Combine(_h.Directory, "run");
        var was = Execute(dir, before);
        var now = Execute(dir, after);

        Assert.True(was.Exit == 0, was.Out);
        Assert.Contains("== " + (before.Count - 1), was.Out, StringComparison.Ordinal);
        Assert.Equal(was, now);
    }


    // ------------------------------------------------------------------ a package, a CRLF file, text that is not ASCII

    [Fact]
    public async Task A_package_of_two_modules_with_CRLF_and_wide_text_is_refactored_where_it_stands()
    {
        var root = Path.Combine(_h.Directory, "pkg");
        Directory.CreateDirectory(Path.Combine(root, "src"));
        File.WriteAllText(Path.Combine(root, "lyric.toml"), "[package]\nname = \"pkg\"\nversion = \"0.1.0\"\n");

        var geo = "pub fn area(w: int, h: int): int {\n    let sq = w * h;\n    return sq;\n}\n";
        var main = ("import std.io { println };\nimport pkg.geo { area };\n\nfn main(): void {\n"
            + "    let label = \"größe 😀\";\n    let w = 3;\n    let h = 4;\n"
            + "    println(f\"{label} {‹area(w, h)› + 1}\");\n}\n").Replace("\n", "\r\n");
        var geoPath = Path.Combine(root, "src", "geo.lyr");
        var mainPath = Path.Combine(root, "src", "main.lyr");
        File.WriteAllText(geoPath, geo);
        File.WriteAllText(mainPath, main.Replace("‹", "").Replace("›", ""));

        // The call is bound before the statement, under a plain name, since the call's own name is taken by the import,
        // and every line ending the edit writes is the file's own.
        var (text, start, end) = RefactorHarness.Unmarked(main);
        var (uri, before) = await _h.OpenAsync(text, mainPath);
        Assert.Empty(RefactorHarness.Errors(before));
        var offered = await _h.ActionsAsync(uri, text, start, end, Extract);
        var action = Assert.Single(offered, a => RefactorHarness.Reason(a) is null && RefactorHarness.Title(a) != "Extract function");
        var after = RefactorHarness.Apply(text, action, uri);

        Assert.Equal(("import std.io { println };\nimport pkg.geo { area };\n\nfn main(): void {\n"
            + "    let label = \"größe 😀\";\n    let w = 3;\n    let h = 4;\n"
            + "    let value = area(w, h);\n    println(f\"{label} {value + 1}\");\n}\n").Replace("\n", "\r\n"), after);
        Assert.DoesNotContain("\n", after.Replace("\r\n", ""));
        var (_, later) = await _h.OpenAsync(after, mainPath);
        Assert.Empty(RefactorHarness.Errors(later));

        // The other module is refactored in its own file: the local goes, its one use takes the value.
        var geoMarked = geo.Replace("let sq", "let §sq");
        var (geoText, at, _) = RefactorHarness.Unmarked(geoMarked);
        var (geoUri, geoBefore) = await _h.OpenAsync(geoText, geoPath);
        Assert.Empty(RefactorHarness.Errors(geoBefore));
        var inline = Assert.Single(await _h.ActionsAsync(geoUri, geoText, at, at, Inline), a => RefactorHarness.Reason(a) is null);
        Assert.Equal("pub fn area(w: int, h: int): int {\n    return w * h;\n}\n", RefactorHarness.Apply(geoText, inline, geoUri));
    }

    // ------------------------------------------------------------------ the protocol

    private const string Plain = Head + "fn main(): void {\n    let a = 3;\n    let b = a * 2;\n    println(f\"{b}\");\n}\n";

    [Fact]
    public async Task Both_kinds_are_advertised()
    {
        await using var h = new RefactorHarness();
        var capabilities = await h.StartAsync();
        var kinds = capabilities.GetProperty("codeActionProvider").GetProperty("codeActionKinds")
            .EnumerateArray().Select(k => k.GetString()).ToArray();

        Assert.Contains("refactor.extract", kinds);
        Assert.Contains("refactor.inline", kinds);
    }

    [Fact]
    public async Task Only_decides_which_refactoring_is_asked_for()
    {
        var (text, start, end) = RefactorHarness.Unmarked(Plain.Replace("a * 2", "‹a * 2›"));
        var cursor = text.IndexOf("let b", StringComparison.Ordinal) + 4;
        var (uri, _) = await _h.OpenAsync(text);

        string[] KindsOf(JsonElement[] actions) =>
            [.. actions.Select(a => a.GetProperty("kind").GetString()!).Where(k => k.StartsWith("refactor", StringComparison.Ordinal)).Distinct()];

        Assert.Equal(["refactor.extract", "refactor.extract.function"], KindsOf(await _h.ActionsAsync(uri, text, start, end, Extract)));
        Assert.Equal(["refactor.extract.function"], KindsOf(await _h.ActionsAsync(uri, text, start, end, "refactor.extract.function")));
        Assert.Equal(["refactor.inline"], KindsOf(await _h.ActionsAsync(uri, text, cursor, cursor, Inline)));
        Assert.Equal(["refactor.inline"], KindsOf(await _h.ActionsAsync(uri, text, cursor, cursor, "refactor")));
        Assert.Empty(KindsOf(await _h.ActionsAsync(uri, text, start, end, "quickfix")));
        Assert.Empty(KindsOf(await _h.ActionsAsync(uri, text, start, end, "source.organizeImports")));
    }

    [Fact]
    public async Task Fix_all_never_holds_a_refactoring()
    {
        var (text, start, end) = RefactorHarness.Unmarked(Plain.Replace("a * 2", "‹a * 2›"));
        var (uri, _) = await _h.OpenAsync(text);

        var actions = await _h.ActionsAsync(uri, text, start, end, "source.fixAll");

        Assert.DoesNotContain(actions, a => a.GetProperty("kind").GetString()!.StartsWith("refactor", StringComparison.Ordinal));
        foreach (var action in actions.Where(a => a.TryGetProperty("edit", out _)))
            Assert.Equal(text, RefactorHarness.Apply(text, action, uri));
    }

    [Fact]
    public async Task A_client_without_disabled_support_is_told_of_nothing_it_cannot_do()
    {
        await using var h = new RefactorHarness();
        await h.StartAsync("{}");
        var (text, start, end) = RefactorHarness.Unmarked(
            Head + "fn main(): void {\n    let a = 3;\n    if (a > 0 && ‹a * 2 > 3›) { println(\"x\"); }\n}\n");
        var (uri, _) = await h.OpenAsync(text);

        // Extract function is no refusal here: where the right-hand side is evaluated stays where it is.
        Assert.DoesNotContain(await h.ActionsAsync(uri, text, start, end, Extract), a => RefactorHarness.Title(a) != "Extract function");
        Assert.DoesNotContain(await h.ActionsAsync(uri, text, start, end), a => RefactorHarness.Title(a) != "Extract function");
    }

    [Fact]
    public async Task A_client_with_disabled_support_gets_a_reason_when_the_request_is_aimed_at_it()
    {
        var (text, start, end) = RefactorHarness.Unmarked(
            Head + "fn main(): void {\n    let a = 3;\n    if (a > 0 && ‹a * 2 > 3›) { println(\"x\"); }\n}\n");
        var (uri, _) = await _h.OpenAsync(text);

        // A selection that is one expression is aimed at the refactoring, with a kind asked for or not.
        foreach (var only in new[] { new[] { Extract }, Array.Empty<string>() })
        {
            var disabled = Assert.Single(await _h.ActionsAsync(uri, text, start, end, only),
                a => a.GetProperty("kind").GetString() == Extract);
            Assert.False(string.IsNullOrWhiteSpace(RefactorHarness.Reason(disabled)));
            Assert.False(disabled.TryGetProperty("edit", out _));
        }

        // A cursor that stands on nothing in particular is not: no disabled action in an ordinary lightbulb.
        var elsewhere = text.IndexOf("main", StringComparison.Ordinal);
        Assert.DoesNotContain(await _h.ActionsAsync(uri, text, elsewhere, elsewhere),
            a => a.GetProperty("kind").GetString()!.StartsWith("refactor", StringComparison.Ordinal));

        // Asked for by name, it says why there is nothing to inline.
        var asked = Assert.Single(await _h.ActionsAsync(uri, text, elsewhere, elsewhere, Inline));
        Assert.Contains("local", RefactorHarness.Reason(asked), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ an acting sibling evaluated first

    private const string BoxDecls =
        "class Box {\n    pub var n: int,\n    pub mut fn bump(): int { this.n = this.n + 1; return this.n; }\n    pub fn get(): int { return this.n; }\n}\n\n"
        + "struct P { x: int, y: int }\nclass Q { x: int, y: int }\nenum Shape { Rect { w: int, h: int }, Dot }\n"
        + "fn add(a: int, b: int): int { return a + b; }\nfn pair(x: int, y: int): int { return x * 10 + y; }\n\n";

    /// <summary>A statement with two operands that are evaluated in a visible order: $A is the one that
    /// acts (it changes <c>b.n</c>), $X the slot after it. One row for every kind of node that
    /// evaluates more than one child, so that no kind is compared by its parent alone.</summary>
    private static readonly (string Kind, string Statement)[] Sites =
    [
        ("f-string holes", "println(f\"{$A} {$X}\");"),
        ("struct literal fields", "let p = P { x = $A, y = $X };\n    println(f\"{p.x} {p.y}\");"),
        ("class literal fields", "let p = Q { x = $A, y = $X };\n    println(f\"{p.x} {p.y}\");"),
        ("variant literal fields", "let p = Shape.Rect { w = $A, h = $X };\n    println(\"made\");"),
        ("copy with changes", "let q = P { x = 0, y = 0 };\n    let p = q with { x = $A, y = $X };\n    println(f\"{p.x} {p.y}\");"),
        ("array literal", "let xs = [$A, $X];\n    println(f\"{xs[0]} {xs[1]}\");"),
        ("tuple literal", "let t = ($A, $X);\n    println(f\"{t.0} {t.1}\");"),
        ("call arguments", "println(f\"{pair($A, $X)}\");"),
        ("binary operator", "println(f\"{$A * 10 + $X}\");"),
        ("comparison", "println(f\"{$A == $X}\");"),
        ("index and target", "let g = [[1, 2, 3], [4, 5, 6], [7, 8, 9]];\n    println(f\"{g[$A][$X]}\");"),
        ("compound assignment", "var s = 100;\n    s += $A + $X;\n    println(f\"{s}\");"),
        ("assignment through an index", "var xs = [0, 0, 0, 0, 0];\n    xs[$A] = $X;\n    println(f\"{xs[0]}{xs[1]}{xs[2]}{xs[3]}{xs[4]}\");"),
        ("destructuring a tuple", "let (u, v) = ($A, $X);\n    println(f\"{u} {v}\");"),
        ("return value pair", "println(f\"{(if (true) { $A } else { 0 }) + $X}\");"),
    ];

    private static string Program(string statement, string a, string x) =>
        Head + BoxDecls + "fn main(): void {\n    let b = Box { n = 1 };\n    let k = 3;\n    " + statement.Replace("$A", a).Replace("$X", x) + "\n}\n";

    [Fact]
    public async Task A_sibling_that_acts_and_comes_first_stops_an_extraction()
    {
        var failures = new List<string>();
        foreach (var (kind, statement) in Sites)
            foreach (var slot in new[] { "b.n", "b.n + 1", "b.get()" })
            {
                var (_, problem) = await RefuseAsync(Program(statement, "b.bump()", "‹" + slot + "›"), Extract, "");
                if (problem is not null) failures.Add($"{kind} / {slot}: {problem}");
            }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public async Task A_sibling_that_acts_and_comes_first_stops_an_inlining()
    {
        var failures = new List<string>();
        foreach (var (kind, statement) in Sites)
        {
            var marked = Program("let §c = b.n;\n    " + statement, "b.bump()", "c");
            var (_, problem) = await RefuseAsync(marked, Inline, "");
            if (problem is not null) failures.Add($"{kind}: {problem}");
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public async Task A_closure_that_changes_a_captured_variable_is_an_acting_sibling()
    {
        var program = Head + "fn main(): void {\n    var a = 1;\n    let f = () => { a = a + 1; return a; };\n    println(f\"{f()} {‹a + 0›}\");\n}\n";
        var (_, problem) = await RefuseAsync(program, Extract, "");
        Assert.Null(problem);
    }

    [Fact]
    public async Task Siblings_that_cannot_be_seen_do_not_stop_the_same_edits()
    {
        var failures = new List<string>();
        foreach (var (kind, statement) in Sites)
        {
            // A sibling that reads and computes only: nothing to order, so the refactoring is applied.
            var (after, problem) = await ApplyAsync(Program(statement, "k - 2", "‹b.n›"), Extract, "");
            if (problem is not null) failures.Add($"extract, {kind}: {problem}");
            else if (!after!.Contains("let n = b.n;") && !after.Contains("let value = b.n;")) failures.Add($"extract, {kind}: {after}");

            var (inlined, again) = await ApplyAsync(Program("let §c = b.n;\n    " + statement, "k * 2", "c"), Inline, "");
            if (again is not null) failures.Add($"inline, {kind}: {again}");
            else if (inlined!.Contains("let c")) failures.Add($"inline, {kind}: {inlined}");
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public void Every_kind_of_syntax_node_has_a_verdict()
    {
        var missing = typeof(Lyric.AST.Node).Assembly.GetExportedTypes()
            .Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(Lyric.AST.Node)))
            .Where(t => !Lyric.Lsp.Analysis.RefactorNodeKinds.Has(t))
            .Select(t => t.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.True(missing.Length == 0,
            "decide what the refactorings may assume of: " + string.Join(", ", missing)
            + " (add it to RefactorNodeKinds; until then they refuse around it)");
    }

    // ------------------------------------------------------------------ the runner

    /// <summary>Asks for the kind over the marked program, applies the one action (the one whose title
    /// has <paramref name="titleHas"/>), and checks that the result compiles with no finding the
    /// original did not have.</summary>
    internal async Task<(string? After, string? Problem)> ApplyAsync(string marked, string kind, string titleHas)
    {
        var (text, start, end) = RefactorHarness.Unmarked(marked);
        var (uri, before) = await _h.OpenAsync(text);
        if (RefactorHarness.Errors(before) is { Length: > 0 } broken)
            return (null, "the program does not compile to begin with: " + string.Join(", ", broken));

        var actions = (await _h.ActionsAsync(uri, text, start, end, kind))
            .Where(a => !RefactorHarness.Title(a).StartsWith("Extract function", StringComparison.Ordinal)).ToArray();
        var offered = actions.Where(a => RefactorHarness.Reason(a) is null
            && RefactorHarness.Title(a).Contains(titleHas, StringComparison.Ordinal)).ToArray();
        if (offered.Length == 0)
            return (null, "nothing was offered: " + string.Join(" | ", actions.Select(a => RefactorHarness.Title(a) + " (" + RefactorHarness.Reason(a) + ")")));
        if (offered.Length > 1 && titleHas.Length == 0)
            return (null, "more than one action: " + string.Join(" | ", offered.Select(RefactorHarness.Title)));

        var after = RefactorHarness.Apply(text, offered[^1], uri);
        var (_, diagnostics) = await _h.OpenAsync(after);
        var remaining = RefactorHarness.Codes(diagnostics).ToList();
        foreach (var code in RefactorHarness.Codes(before)) remaining.Remove(code);
        if (remaining.Count > 0)
            return (after, "the result says " + string.Join(", ", remaining) + ":\n" + after);

        return (after, null);
    }

    /// <summary>Asks for the kind over the marked program, with disabled actions wanted, and checks
    /// that none is applicable and that the reason holds the word.</summary>
    internal async Task<(string? Reason, string? Problem)> RefuseAsync(string marked, string kind, string reasonHas)
    {
        var (text, start, end) = RefactorHarness.Unmarked(marked);
        var (uri, before) = await _h.OpenAsync(text);
        if (RefactorHarness.Errors(before) is { Length: > 0 } broken)
            return (null, "the program does not compile to begin with: " + string.Join(", ", broken));

        var actions = (await _h.ActionsAsync(uri, text, start, end, kind))
            .Where(a => !RefactorHarness.Title(a).StartsWith("Extract function", StringComparison.Ordinal)).ToArray();
        if (actions.Any(a => RefactorHarness.Reason(a) is null))
            return (null, "something was offered: " + string.Join(" | ", actions.Select(RefactorHarness.Title)));

        var disabled = actions.SingleOrDefault(a => RefactorHarness.Reason(a) is not null);
        if (disabled.ValueKind == JsonValueKind.Undefined) return (null, "no reason was given");

        var reason = RefactorHarness.Reason(disabled)!;
        return reason.Contains(reasonHas, StringComparison.OrdinalIgnoreCase)
            ? (reason, null)
            : (reason, $"the reason is '{reason}', which lacks '{reasonHas}'");
    }
}
