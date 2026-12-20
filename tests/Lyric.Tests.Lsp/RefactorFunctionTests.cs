using System.Text.Json;

namespace Lyric.Tests.Lsp;

/// <summary>
/// Extract function, through the protocol, in the manner of <see cref="RefactorVariableTests"/>: each
/// applied case is a program with its selection marked (<c>‹…›</c>), the program it must become — the
/// expectations were written down before the first run, in the notes of the slice — and a check that
/// the result compiles with nothing the original did not already say; each refused case is a program
/// in which the move would change what the program means, and the word its reason must contain.
/// </summary>
public sealed class RefactorFunctionTests : IAsyncLifetime
{
    private RefactorHarness _h = null!;
    private RefactorVariableTests _variable = null!;

    public async Task InitializeAsync()
    {
        _h = new RefactorHarness();
        await _h.StartAsync();
        _variable = new RefactorVariableTests();
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private const string Kind = "refactor.extract.function";
    private const string Head = "import std.io { println };\n\n";

    private sealed record Applied(string Name, string Marked, string After);

    private sealed record Refused(string Name, string Marked, string ReasonHas);

    private static readonly Applied[] Cases =
    [
        new("statements that only read become a call with the names they read as parameters",
            Head + "fn main(): void {\n    let a = 3;\n    let b = 4;\n    ‹println(f\"{a + b}\");\n    println(f\"{a * b}\");›\n}\n",
            Head + "fn main(): void {\n    let a = 3;\n    let b = 4;\n    extracted(a, b);\n}\n\nfn extracted(a: int, b: int): void {\n    println(f\"{a + b}\");\n    println(f\"{a * b}\");\n}\n"),

        new("a var that is written is passed as a place",
            Head + "fn main(): void {\n    var total = 0;\n    let x = 5;\n    ‹total = total + x;\n    total = total * 2;›\n    println(f\"{total}\");\n}\n",
            Head + "fn main(): void {\n    var total = 0;\n    let x = 5;\n    extracted(&total, x);\n    println(f\"{total}\");\n}\n\nfn extracted(&total: int, x: int): void {\n    total = total + x;\n    total = total * 2;\n}\n"),

        new("a place parameter of the function around is passed on as a place",
            Head + "fn bump(&n: int): void {\n    ‹n = n + 1;\n    n = n * 2;›\n}\n\nfn main(): void {\n    var v = 1;\n    bump(&v);\n    println(f\"{v}\");\n}\n",
            Head + "fn bump(&n: int): void {\n    extracted(&n);\n}\n\nfn extracted(&n: int): void {\n    n = n + 1;\n    n = n * 2;\n}\n\nfn main(): void {\n    var v = 1;\n    bump(&v);\n    println(f\"{v}\");\n}\n"),

        new("the one name that is used after is the result",
            Head + "fn main(): void {\n    let a = 2;\n    ‹let sq = a * a;\n    let cube = sq * a;›\n    println(f\"{cube}\");\n}\n",
            Head + "fn main(): void {\n    let a = 2;\n    let cube = extracted(a);\n    println(f\"{cube}\");\n}\n\nfn extracted(a: int): int {\n    let sq = a * a;\n    let cube = sq * a;\n    return cube;\n}\n"),

        new("a var that is the result stays a var",
            Head + "fn main(): void {\n    let a = 2;\n    ‹var acc = 1;\n    acc = acc + a;›\n    acc = acc * 3;\n    println(f\"{acc}\");\n}\n",
            Head + "fn main(): void {\n    let a = 2;\n    var acc = extracted(a);\n    acc = acc * 3;\n    println(f\"{acc}\");\n}\n\nfn extracted(a: int): int {\n    var acc = 1;\n    acc = acc + a;\n    return acc;\n}\n"),

        new("two names used after are a tuple",
            Head + "fn main(): void {\n    let a = 2;\n    ‹let p = a + 1;\n    let q = a * 5;›\n    println(f\"{p} {q}\");\n}\n",
            Head + "fn main(): void {\n    let a = 2;\n    let (p, q) = extracted(a);\n    println(f\"{p} {q}\");\n}\n\nfn extracted(a: int): (int, int) {\n    let p = a + 1;\n    let q = a * 5;\n    return (p, q);\n}\n"),

        new("a loop inside the selection takes its break and continue along",
            Head + "fn main(): void {\n    let limit = 5;\n    ‹var i = 0;\n    while (i < limit) {\n        i += 1;\n        if (i == 2) { continue; }\n        if (i == 4) { break; }\n        println(f\"{i}\");\n    }›\n}\n",
            Head + "fn main(): void {\n    let limit = 5;\n    extracted(limit);\n}\n\nfn extracted(limit: int): void {\n    var i = 0;\n    while (i < limit) {\n        i += 1;\n        if (i == 2) { continue; }\n        if (i == 4) { break; }\n        println(f\"{i}\");\n    }\n}\n"),

        new("a throw gives the new function the throws of the one around it and the call a try",
            Head + "fn check(n: int): void throws [Exception] {\n    ‹if (n > 1) { throw Exception(\"big\"); }\n    println(\"ok\");›\n}\n\nfn main(): void {\n    try? check(1);\n}\n",
            Head + "fn check(n: int): void throws [Exception] {\n    try extracted(n);\n}\n\nfn extracted(n: int): void throws [Exception] {\n    if (n > 1) { throw Exception(\"big\"); }\n    println(\"ok\");\n}\n\nfn main(): void {\n    try? check(1);\n}\n"),

        new("a try that catches everything needs no throws",
            Head + "fn main(): void {\n    let n = 3;\n    ‹try {\n        if (n > 1) { throw Exception(\"big\"); }\n    } catch (e) {\n        println(\"caught\");\n    }›\n}\n",
            Head + "fn main(): void {\n    let n = 3;\n    extracted(n);\n}\n\nfn extracted(n: int): void {\n    try {\n        if (n > 1) { throw Exception(\"big\"); }\n    } catch (e) {\n        println(\"caught\");\n    }\n}\n"),

        new("a selection that uses this becomes a method after the one it was taken from",
            Head + "struct Counter {\n    n: int,\n\n    fn show(): void {\n        ‹println(f\"{this.n}\");\n        println(\"done\");›\n    }\n}\n\nfn main(): void {\n    let c = Counter { n = 1 };\n    c.show();\n}\n",
            Head + "struct Counter {\n    n: int,\n\n    fn show(): void {\n        this.extracted();\n    }\n\n    fn extracted(): void {\n        println(f\"{this.n}\");\n        println(\"done\");\n    }\n}\n\nfn main(): void {\n    let c = Counter { n = 1 };\n    c.show();\n}\n"),

        new("the method is mut where the one it was taken from is",
            Head + "struct Counter {\n    var n: int,\n\n    mut fn bump(): void {\n        ‹this.n = this.n + 1;\n        this.n = this.n * 2;›\n    }\n}\n\nfn main(): void {\n    var c = Counter { n = 1 };\n    c.bump();\n    println(f\"{c.n}\");\n}\n",
            Head + "struct Counter {\n    var n: int,\n\n    mut fn bump(): void {\n        this.extracted();\n    }\n\n    mut fn extracted(): void {\n        this.n = this.n + 1;\n        this.n = this.n * 2;\n    }\n}\n\nfn main(): void {\n    var c = Counter { n = 1 };\n    c.bump();\n    println(f\"{c.n}\");\n}\n"),

        new("a method whose selection uses no receiver gets a function of the module",
            Head + "struct Counter {\n    n: int,\n\n    fn scale(k: int): int {\n        ‹let t = k * 2;\n        let u = t + 1;›\n        return u;\n    }\n}\n\nfn main(): void {\n    let c = Counter { n = 1 };\n    println(f\"{c.scale(2)}\");\n}\n",
            Head + "struct Counter {\n    n: int,\n\n    fn scale(k: int): int {\n        let u = extracted(k);\n        return u;\n    }\n}\n\nfn extracted(k: int): int {\n    let t = k * 2;\n    let u = t + 1;\n    return u;\n}\n\nfn main(): void {\n    let c = Counter { n = 1 };\n    println(f\"{c.scale(2)}\");\n}\n"),

        new("a generic function's type parameter, with its bound, goes along",
            Head + "fn first<T>(xs: T[]): T {\n    ‹let head = xs[0];›\n    return head;\n}\n\nfn main(): void {\n    println(f\"{first([4, 5])}\");\n}\n",
            Head + "fn first<T>(xs: T[]): T {\n    let head = extracted(xs);\n    return head;\n}\n\nfn extracted<T>(xs: T[]): T {\n    let head = xs[0];\n    return head;\n}\n\nfn main(): void {\n    println(f\"{first([4, 5])}\");\n}\n"),

        new("a bound on the type parameter stays on it",
            Head + "fn say<T :: Display>(x: T): void {\n    ‹println(x.show());›\n}\n\nfn main(): void {\n    say(3);\n}\n",
            Head + "fn say<T :: Display>(x: T): void {\n    extracted(x);\n}\n\nfn extracted<T :: Display>(x: T): void {\n    println(x.show());\n}\n\nfn main(): void {\n    say(3);\n}\n"),

        new("a name that is taken is passed over",
            Head + "fn extracted(): int { return 1; }\n\nfn main(): void {\n    let a = 3;\n    ‹println(f\"{a + extracted()}\");›\n}\n",
            Head + "fn extracted(): int { return 1; }\n\nfn main(): void {\n    let a = 3;\n    extracted2(a);\n}\n\nfn extracted2(a: int): void {\n    println(f\"{a + extracted()}\");\n}\n"),

        new("a selection in a nested block keeps the indentation of its place and of the new body",
            Head + "fn main(): void {\n    let a = 3;\n    if (a > 1) {\n        ‹let b = a + 1;\n        if (b > 2) {\n            println(f\"{b}\");\n        }›\n    }\n}\n",
            Head + "fn main(): void {\n    let a = 3;\n    if (a > 1) {\n        extracted(a);\n    }\n}\n\nfn extracted(a: int): void {\n    let b = a + 1;\n    if (b > 2) {\n        println(f\"{b}\");\n    }\n}\n"),

        new("an expression becomes a function that returns it",
            Head + "fn main(): void {\n    let a = 3;\n    let b = 4;\n    println(f\"{‹a * b + 1›}\");\n}\n",
            Head + "fn main(): void {\n    let a = 3;\n    let b = 4;\n    println(f\"{extracted(a, b)}\");\n}\n\nfn extracted(a: int, b: int): int {\n    return a * b + 1;\n}\n"),

        new("a write into a part of a struct var passes the whole var as a place",
            Head + "struct Point {\n    var x: int,\n    var y: int,\n}\n\nfn main(): void {\n    var p = Point { x = 1, y = 2 };\n    ‹p.x = 3;›\n    println(f\"{p.x} {p.y}\");\n}\n",
            Head + "struct Point {\n    var x: int,\n    var y: int,\n}\n\nfn main(): void {\n    var p = Point { x = 1, y = 2 };\n    extracted(&p);\n    println(f\"{p.x} {p.y}\");\n}\n\nfn extracted(&p: Point): void {\n    p.x = 3;\n}\n"),

        new("a write into an element of a fixed array var passes the whole array as a place",
            Head + "fn main(): void {\n    var xs: int[3] = [1, 2, 3];\n    let i = 1;\n    let v = 9;\n    ‹xs[i] = v;›\n    println(f\"{xs[0]} {xs[1]} {xs[2]}\");\n}\n",
            Head + "fn main(): void {\n    var xs: int[3] = [1, 2, 3];\n    let i = 1;\n    let v = 9;\n    extracted(&xs, i, v);\n    println(f\"{xs[0]} {xs[1]} {xs[2]}\");\n}\n\nfn extracted(&xs: int[3], i: int, v: int): void {\n    xs[i] = v;\n}\n"),

        new("a mut method called on a struct var passes the var as a place",
            Head + "struct Counter {\n    var n: int,\n\n    mut fn inc(): void { this.n = this.n + 1; }\n}\n\nfn main(): void {\n    var c = Counter { n = 0 };\n    ‹c.inc();›\n    println(f\"{c.n}\");\n}\n",
            Head + "struct Counter {\n    var n: int,\n\n    mut fn inc(): void { this.n = this.n + 1; }\n}\n\nfn main(): void {\n    var c = Counter { n = 0 };\n    extracted(&c);\n    println(f\"{c.n}\");\n}\n\nfn extracted(&c: Counter): void {\n    c.inc();\n}\n"),

        new("a field written in the short form takes the local of that name as a parameter",
            Head + "struct Point {\n    x: int,\n    y: int,\n}\n\nfn main(): void {\n    let x = 3;\n    let y = 4;\n    ‹let p = Point { x, y };›\n    println(f\"{p.x}\");\n}\n",
            Head + "struct Point {\n    x: int,\n    y: int,\n}\n\nfn main(): void {\n    let x = 3;\n    let y = 4;\n    let p = extracted(x, y);\n    println(f\"{p.x}\");\n}\n\nfn extracted(x: int, y: int): Point {\n    let p = Point { x, y };\n    return p;\n}\n"),

        new("a whole unsafe block moves with its own unsafe",
            Head + "import std.ffi { Ptr };\n\nfn main(): void {\n    var n = 5;\n    ‹unsafe {\n        let p = Ptr.of(&n);\n        p.write(7);\n    }›\n    println(f\"{n}\");\n}\n",
            Head + "import std.ffi { Ptr };\n\nfn main(): void {\n    var n = 5;\n    extracted(&n);\n    println(f\"{n}\");\n}\n\nfn extracted(&n: int): void {\n    unsafe {\n        let p = Ptr.of(&n);\n        p.write(7);\n    }\n}\n"),

        new("the throws list of the function around goes along whole, though the selection throws one of them",
            Head + "struct A :: Error {\n    fn message(): string { return \"a\"; }\n}\n\nstruct B :: Error {\n    fn message(): string { return \"b\"; }\n}\n\nfn go(n: int): void throws [A, B] {\n    ‹if (n > 1) { throw A {}; }\n    println(\"ok\");›\n}\n\nfn main(): void {\n    try { go(1); } catch (e) { println(\"c\"); }\n}\n",
            Head + "struct A :: Error {\n    fn message(): string { return \"a\"; }\n}\n\nstruct B :: Error {\n    fn message(): string { return \"b\"; }\n}\n\nfn go(n: int): void throws [A, B] {\n    try extracted(n);\n}\n\nfn extracted(n: int): void throws [A, B] {\n    if (n > 1) { throw A {}; }\n    println(\"ok\");\n}\n\nfn main(): void {\n    try { go(1); } catch (e) { println(\"c\"); }\n}\n"),

        new("a function value is a result like any other",
            Head + "fn main(): void {\n    let xs = [1, 2];\n    ‹let f = (a: int) => a + 1;›\n    println(f\"{f(xs[0])}\");\n}\n",
            Head + "fn main(): void {\n    let xs = [1, 2];\n    let f = extracted();\n    println(f\"{f(xs[0])}\");\n}\n\nfn extracted(): fn(int) -> int {\n    let f = (a: int) => a + 1;\n    return f;\n}\n"),
    ];

    [Fact]
    public async Task Each_extraction_gives_the_program_it_was_written_to_give()
    {
        var failures = new List<string>();
        foreach (var c in Cases)
        {
            var (after, problem) = await ApplyAsync(c.Marked);
            if (problem is not null) failures.Add($"{c.Name}: {problem}");
            else if (after != c.After) failures.Add($"{c.Name}:\n--- got\n{after}--- wanted\n{c.After}");
        }

        Assert.True(failures.Count == 0, string.Join("\n\n", failures));
    }

    private static readonly Refused[] Refusals =
    [
        new("a return would leave the new function, not the old one",
            Head + "fn pick(a: int): int {\n    ‹if (a > 1) { return 1; }\n    println(\"x\");›\n    return 0;\n}\n\nfn main(): void { println(f\"{pick(1)}\"); }\n", "return"),
        new("a break whose loop is outside",
            Head + "fn main(): void {\n    var i = 0;\n    while (i < 3) {\n        ‹i += 1;\n        if (i == 2) { break; }›\n    }\n}\n", "break"),
        new("a continue whose loop is outside",
            Head + "fn main(): void {\n    var i = 0;\n    while (i < 3) {\n        i += 1;\n        ‹if (i == 2) { continue; }›\n        println(f\"{i}\");\n    }\n}\n", "continue"),
        new("a throw where the function around has no throws",
            Head + "fn main(): void {\n    try {\n        ‹throw Exception(\"x\");›\n    } catch (e) {\n        println(\"caught\");\n    }\n}\n", "throws"),
        new("a defer would run too soon",
            Head + "fn main(): void {\n    ‹defer println(\"a\");\n    println(\"b\");›\n}\n", "defer"),
        new("a var and a let that are used after",
            Head + "fn main(): void {\n    ‹var a = 1;\n    let b = 2;›\n    a = a + b;\n    println(f\"{a} {b}\");\n}\n", "var"),
        new("a name a pattern binds, used after",
            Head + "fn main(): void {\n    let pair = (1, 2);\n    ‹let (x, y) = pair;›\n    println(f\"{x + y}\");\n}\n", "pattern"),
        new("a selection in a function value",
            Head + "fn main(): void {\n    let f = (x: int) => {\n        ‹let y = x + 1;\n        println(f\"{y}\");›\n    };\n    f(1);\n}\n", "function value"),
        new("a local function",
            Head + "fn main(): void {\n    ‹fn twice(n: int): int { return n * 2; }\n    println(f\"{twice(2)}\");›\n}\n", "local function"),
        new("a variable a function value changes",
            Head + "fn main(): void {\n    var c = 0;\n    let inc = () => { c = c + 1; };\n    inc();\n    ‹println(f\"{c}\");›\n}\n", "function value"),
        new("a name a test narrowed",
            Head + "fn show(o: ?int): void {\n    if (o != null) {\n        ‹println(f\"{o + 1}\");›\n    }\n}\n\nfn main(): void { show(1); }\n", "narrowed"),
        new("half a statement",
            Head + "fn main(): void {\n    let a = 3;\n    println(f\"{a}\");\n    let b = ‹4;\n    println(f\"{b}\");›\n}\n", "statements"),
        new("a var written next to a function value that reads it",
            Head + "fn main(): void {\n    var total = 1;\n    ‹total = total + 1;\n    let show = () => { println(f\"{total}\"); };\n    show();›\n}\n", "function value"),
        new("a selection inside an unsafe block",
            Head + "import std.ffi { Ptr };\n\nfn main(): void {\n    var n = 5;\n    unsafe {\n        let p = Ptr.of(&n);\n        ‹p.write(7);›\n    }\n    println(f\"{n}\");\n}\n", "unsafe"),
        new("a type that source cannot write, here a function type that throws",
            Head + "struct A :: Error {\n    fn message(): string { return \"a\"; }\n}\n\nfn run(f: fn(int) -> int throws A): int throws A {\n    ‹let g = f;›\n    return try g(1);\n}\n\nfn main(): void { }\n", "cannot be written"),
        new("a yield would give the new function's value",
            Head + "fn count(): Coroutine<int> {\n    let a = 1;\n    ‹yield a;\n    yield a + 1;›\n}\n\nfn main(): void { }\n", "yield"),
        new("code the compiler runs while compiling",
            Head + "fn main(): void {\n    let a = 1;\n    ‹let t = comptime 4;\n    println(f\"{a + t}\");›\n}\n", "compiler reads"),
        new("a using binding would close when the new function ends",
            Head + "struct Step :: Closeable {\n    name: string,\n    fn close(): void throws Exception { }\n}\n\nfn work(): void throws Exception {\n    ‹using let a = Step { name = \"x\" };\n    println(\"in\");›\n}\n\nfn main(): void { }\n", "cleanup"),
    ];

    [Fact]
    public async Task Each_refused_extraction_says_why()
    {
        var failures = new List<string>();
        foreach (var c in Refusals)
        {
            var (reason, problem) = await RefuseAsync(c.Marked);
            if (problem is not null) failures.Add($"{c.Name}: {problem}");
            else if (!reason!.Contains(c.ReasonHas, StringComparison.OrdinalIgnoreCase))
                failures.Add($"{c.Name}: the reason '{reason}' lacks '{c.ReasonHas}'");
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public async Task Only_the_function_kind_asks_for_the_function_and_the_extract_kind_for_both()
    {
        var marked = Head + "fn main(): void {\n    let a = 3;\n    println(f\"{‹a + 1›}\");\n}\n";
        var (text, start, end) = RefactorHarness.Unmarked(marked);
        var (uri, _) = await _h.OpenAsync(text);

        var onlyFunction = await _h.ActionsAsync(uri, text, start, end, Kind);
        Assert.Equal(["Extract function"], onlyFunction.Select(RefactorHarness.Title));

        var both = await _h.ActionsAsync(uri, text, start, end, "refactor.extract");
        Assert.Contains("Extract function", both.Select(RefactorHarness.Title));
        Assert.Contains(both, a => RefactorHarness.Title(a) != "Extract function");
    }

    [RefactorVariableTests.NativeFact]
    public async Task A_program_prints_the_same_after_extracting_a_function()
    {
        var names = new[]
        {
            "statements that only read become a call with the names they read as parameters",
            "a var that is written is passed as a place",
            "the one name that is used after is the result",
            "a var that is the result stays a var",
            "two names used after are a tuple",
            "a loop inside the selection takes its break and continue along",
            "a selection that uses this becomes a method after the one it was taken from",
            "the method is mut where the one it was taken from is",
            "a generic function's type parameter, with its bound, goes along",
            "an expression becomes a function that returns it",
            "a write into a part of a struct var passes the whole var as a place",
            "a write into an element of a fixed array var passes the whole array as a place",
            "a mut method called on a struct var passes the var as a place",
            "a field written in the short form takes the local of that name as a parameter",
        };
        var chosen = Cases.Where(c => names.Contains(c.Name)).ToArray();
        Assert.Equal(names.Length, chosen.Length);

        var before = new List<string>();
        var after = new List<string>();
        foreach (var c in chosen)
        {
            var (result, problem) = await ApplyAsync(c.Marked);
            Assert.True(problem is null, c.Name + ": " + problem);
            before.Add(RefactorHarness.Unmarked(c.Marked).Text);
            after.Add(result!);
        }

        var dir = Path.Combine(_h.Directory, "run");
        var was = RefactorVariableTests.Execute(dir, before);
        var now = RefactorVariableTests.Execute(dir, after);

        Assert.True(was.Exit == 0, was.Out);
        Assert.Contains("== " + (before.Count - 1), was.Out, StringComparison.Ordinal);
        Assert.Equal(was, now);
    }


    [Fact]
    public async Task A_macro_call_in_the_selection_is_refused_with_the_reason()
    {
        // A macro is defined in a module of its own and called from this one.
        var root = Path.Combine(_h.Directory, "macropkg");
        System.IO.Directory.CreateDirectory(Path.Combine(root, "src"));
        File.WriteAllText(Path.Combine(root, "lyric.toml"), "[package]\nname = \"macropkg\"\nversion = \"0.1.0\"\n");
        File.WriteAllText(Path.Combine(root, "src", "tools.lyr"),
            "import std.syntax { Block, Expr, Stmt };\n\n"
            + "pub macro retry(n: Expr, body: Block): Stmt[] {\n"
            + "    return quote {\n        var attempts = 0;\n        loop {\n            attempts += 1;\n            try {\n"
            + "                #{body}\n                break;\n            } catch (e) {\n                if (attempts >= #{n}) {\n"
            + "                    throw e;\n                }\n            }\n        }\n    };\n}\n");
        var marked = "import macropkg.tools { retry };\n\nfn main(): int {\n    var r = 0;\n    ‹retry!(2) { r = 1; };›\n    return r;\n}\n";
        var path = Path.Combine(root, "src", "main.lyr");
        var (text, start, end) = RefactorHarness.Unmarked(marked);
        File.WriteAllText(path, text);

        var (uri, before) = await _h.OpenAsync(text, path);
        Assert.Empty(RefactorHarness.Errors(before));
        var actions = await _h.ActionsAsync(uri, text, start, end, Kind);

        Assert.DoesNotContain(actions, a => RefactorHarness.Reason(a) is null);
        var reason = RefactorHarness.Reason(Assert.Single(actions));
        Assert.Contains("compiler reads", reason, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<(string? After, string? Problem)> ApplyAsync(string marked)
    {
        var (text, start, end) = RefactorHarness.Unmarked(marked);
        var (uri, before) = await _h.OpenAsync(text);
        if (RefactorHarness.Errors(before) is { Length: > 0 } broken)
            return (null, "the program does not compile to begin with: " + string.Join(", ", broken));

        var actions = await _h.ActionsAsync(uri, text, start, end, Kind);
        var offered = actions.Where(a => RefactorHarness.Reason(a) is null).ToArray();
        if (offered.Length != 1)
            return (null, "wanted one action, got: " + string.Join(" | ", actions.Select(a => RefactorHarness.Title(a) + " (" + RefactorHarness.Reason(a) + ")")));

        var after = RefactorHarness.Apply(text, offered[0], uri);
        var (_, diagnostics) = await _h.OpenAsync(after);
        var remaining = RefactorHarness.Codes(diagnostics).ToList();
        foreach (var code in RefactorHarness.Codes(before)) remaining.Remove(code);
        if (remaining.Count > 0)
            return (after, "the result says " + string.Join(", ", remaining) + ":\n" + after);

        return (after, null);
    }

    private async Task<(string? Reason, string? Problem)> RefuseAsync(string marked)
    {
        var (text, start, end) = RefactorHarness.Unmarked(marked);
        var (uri, before) = await _h.OpenAsync(text);
        if (RefactorHarness.Errors(before) is { Length: > 0 } broken)
            return (null, "the program does not compile to begin with: " + string.Join(", ", broken));

        var actions = await _h.ActionsAsync(uri, text, start, end, Kind);
        if (actions.Any(a => RefactorHarness.Reason(a) is null))
            return (null, "something was offered: " + string.Join(" | ", actions.Select(RefactorHarness.Title)));

        var disabled = actions.SingleOrDefault(a => RefactorHarness.Reason(a) is not null);
        if (disabled.ValueKind == JsonValueKind.Undefined) return (null, "no reason was given");
        return (RefactorHarness.Reason(disabled), null);
    }
}
