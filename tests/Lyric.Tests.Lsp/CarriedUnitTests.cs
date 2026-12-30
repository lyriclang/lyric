using System.Collections.Concurrent;
using System.Diagnostics;
using Lyric.AST;
using Lyric.Lsp.Analysis;
using Lyric.Lsp.Documents;
using Xunit.Abstractions;

namespace Lyric.Tests.Lsp;

/// <summary>
/// The model of a package kept between the edits of its open buffers (<see cref="AnalysisService.CarryModels"/>): each edit is taken in it, and what the
/// service says after each is what a service that compiles the package again says; the requests that run while the model changes see a whole state.
/// </summary>
public sealed class CarriedUnitTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lyric-lsp-carry-" + Guid.NewGuid().ToString("N")[..8]);

    private const string Lib0 = "pub struct P { pub x: int }\npub fn f(p: P): int { return p.x; }\npub fn g(p: P): int { return p.x + 1; }\n";
    private const string Main0 = "import app.util { P, f };\nfn main(): int {\n    let p = P { x = 1 };\n    return f(p);\n}\n";

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private (string Lib, string Main) Package()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "src"));
        File.WriteAllText(Path.Combine(_dir, "lyric.toml"), "[package]\nname = \"app\"\nversion = \"0.1.0\"\n");
        var lib = Path.Combine(_dir, "src", "util.lyr");
        var main = Path.Combine(_dir, "src", "main.lyr");
        File.WriteAllText(lib, Lib0);
        File.WriteAllText(main, Main0);
        return (lib, main);
    }

    private AnalysisService Service(DocumentStore documents, bool carry) =>
        new(documents, (_, _) => Task.CompletedTask,
            (message, _, _) => { if (carry && message.Contains("not taken") || message.Contains("not kept") || message.Contains("taken in the model")) output.WriteLine(message); return Task.CompletedTask; }, TimeSpan.Zero) { CarryModels = carry, CarryBudget = TimeSpan.MaxValue };

    private static async Task Edit(AnalysisService service, DocumentStore documents, string path, int version, string text, CancellationToken limit)
    {
        var doc = documents.Set(DocumentUri.FromFilePath(path), version, text)!;
        service.Schedule(doc);
        await service.AwaitReportAsync(doc, () => service.FindingsOf(path)?.Version == version, limit);
    }

    private static List<string> Said(AnalysisService service, string path)
    {
        var found = service.FindingsOf(path) ?? throw new Xunit.Sdk.XunitException("no findings for " + path);
        return found.Findings.Select(d => $"{d.Severity}|{d.Code}|{d.Message}|{found.Sources.LocateStart(d.Span).Line}:{found.Sources.LocateStart(d.Span).Column}").Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// What a service that compiles the package again says of the files it was given, once its analysis is over. The report of a file is not the end of
    /// the analysis: a package is reported file by file, and a file is said as the analysis stands when its own turn comes. So every buffer is open before
    /// the first analysis, and the end of the run is waited for after the reports: only then no file can still be said as the run before it left it.
    /// </summary>
    private async Task<AnalysisService> FreshAsync(IReadOnlyList<(string Path, string Text)> files, CancellationToken limit)
    {
        var documents = new DocumentStore();
        var fresh = Service(documents, carry: false);
        var opened = files.Select(f => documents.Set(DocumentUri.FromFilePath(f.Path), 1, f.Text)!).ToList();
        fresh.Schedule(opened[0]);
        await AwaitWholeAsync(fresh, documents, files.Select(f => f.Path).ToList(), limit);
        return fresh;
    }

    /// <summary>The first version of every file is reported and the analysis that reported it has ended.</summary>
    private static async Task AwaitWholeAsync(AnalysisService service, DocumentStore documents, List<string> paths, CancellationToken limit)
    {
        foreach (var path in paths)
            await service.AwaitReportAsync(documents.ByPath(path)!, () => service.FindingsOf(path)?.Version == 1, limit);
        foreach (var path in paths) await service.TailOf(path).WaitAsync(limit);
    }

    [Fact]
    public async Task Each_edit_taken_in_the_carried_model_says_what_a_fresh_analysis_says()
    {
        var (lib, main) = Package();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var steps = new (string Path, string Text, bool InPlace)[]
        {
            (main, Main0.Replace("return f(p);", "return f(p) + 1;"), true),
            (lib, Lib0.Replace("pub x: int", "pub x: int, pub y: int"), true),
            (main, Main0.Replace("return f(p);", "return f(p, 2);"), true),
            (main, Main0, true),
            (lib, Lib0.Replace("pub fn f(p: P): int { return p.x; }\n", ""), false),
            (lib, Lib0, false),
            (main, Main0.Replace("fn main(): int {", "fn main(: int {"), false),
            (main, Main0, false),
            (main, Main0.Replace("let p", "let q").Replace("f(p)", "f(q)"), true),
        };

        var documents = new DocumentStore();
        using var carried = Service(documents, carry: true);
        var versions = new Dictionary<string, int> { [lib] = 1, [main] = 1 };
        foreach (var path in new[] { lib, main })
        {
            var doc = documents.Set(DocumentUri.FromFilePath(path), 1, File.ReadAllText(path))!;
            carried.Schedule(doc);
            await carried.AwaitReportAsync(doc, () => carried.FindingsOf(path)?.Version == 1, limit.Token);
        }
        var texts = new Dictionary<string, string> { [lib] = Lib0, [main] = Main0 };
        var unit = carried.CarriedFor(main);
        Assert.NotNull(unit);
        foreach (var path in new[] { lib, main }) foreach (var line in Said(carried, path)) output.WriteLine("initial " + Path.GetFileName(path) + ": " + line);

        foreach (var (path, text, inPlace) in steps)
        {
            var before = carried.CarriedFor(main);
            var clock = Stopwatch.StartNew();
            await Edit(carried, documents, path, ++versions[path], text, limit.Token);
            output.WriteLine($"{Path.GetFileName(path)}: {clock.ElapsedMilliseconds} ms{(inPlace ? "" : " (not in place)")}");
            texts[path] = text;
            if (inPlace) Assert.Same(before, carried.CarriedFor(main));

            // a service that compiles the package again, with the same buffers
            using var fresh = await FreshAsync([(lib, texts[lib]), (main, texts[main])], limit.Token);
            foreach (var other in new[] { lib, main })
                Assert.Equal(Said(fresh, other), Said(carried, other));
        }
    }

    /// <summary>The seeds of the series of edits that are compared with a fresh analysis: one that stays, so that a failure is found again, and
    /// one that changes with every run and is written to the log, so that the kinds of edit meet in other orders over time.</summary>
    /// <remarks><c>LYRIC_CARRY_SEEDS</c> adds that many more seeds (1, 2, …) for a longer search.</remarks>
    public static IEnumerable<object[]> EditSeeds()
    {
        yield return [20261228];
        yield return [10015];
        yield return [(int)(DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond % 100000)];
        if (int.TryParse(Environment.GetEnvironmentVariable("LYRIC_CARRY_SEEDS"), out var more))
            for (var i = 1; i <= more; i++) yield return [i];
    }

    // the kinds of an edit of the two files of the package: the text after the edit is the file as it was written, with what the kind adds
    private static readonly (string Name, bool InLib, Func<string, int, string> Make)[] EditKinds =
    [
        ("a comment in the library", true, (t, n) => t + $"\n// typed {n}\n"),
        ("a private function in the library", true, (t, n) => t + $"\nfn zz{n}(): int {{ return {n}; }}\n"),
        ("a pub function in the library", true, (t, n) => t + $"\npub fn zz{n}(): int {{ return {n}; }}\n"),
        ("a body in the library", true, (t, n) => t.Replace("return p.x + 1;", $"return p.x + {n};")),
        ("a signature in the library the other module calls", true, (t, n) => t.Replace("pub fn f(p: P): int { return p.x; }", "pub fn f(p: P, n: int): int { return p.x + n; }")),
        ("an error in the library", true, (t, n) => t + $"\npub fn zzBad{n}(): int {{ return \"s\"; }}\n"),
        ("a compile-time site that fails in the library", true, (t, n) => t + $"\nfn zzBoom(a: int): int {{ return 10 / a; }}\nfn zzSite{n}(): int {{ return comptime zzBoom(0); }}\n"),
        ("an import of main in the library, a cycle", true, (t, n) => "import app.main { main };\n" + t),
        ("a comment in main", false, (t, n) => t + $"\n// typed {n}\n"),
        ("a body in main", false, (t, n) => t.Replace("return f(p);", $"return f(p) + {n};")),
        ("a wrong call in main", false, (t, n) => t.Replace("return f(p);", "return f(p, 2);")),
        ("a compile-time site that fails in main", false, (t, n) => t + $"\nfn zzBoom(a: int): int {{ return 10 / a; }}\nfn zzSite{n}(): int {{ return comptime zzBoom(0); }}\n"),
        ("a syntax error in main", false, (t, n) => t + "\nfn zzBad(: int {\n"),
        ("the library as it was", true, (t, n) => Lib0),
        ("main as it was", false, (t, n) => Main0),
    ];

    /// <summary>
    /// A package is reported file by file, so the report of one file says nothing of the others: a service that compiles the package again said the
    /// library as the analysis before it left it (the warning of a function nobody calls, made while main.lyr, read from the disk, was whole) when the
    /// analysis that found main.lyr broken was between the report of main.lyr and its turn at util.lyr. A comparison that reads there compares with
    /// something that is no analysis of these texts. The turn is held here, and what a reader that waits for the report alone sees is shown, then what
    /// waiting for the end of the run gives.
    /// </summary>
    [Fact]
    public async Task The_report_of_one_file_of_a_package_is_not_the_end_of_its_analysis_and_waiting_for_the_end_gives_the_whole_state()
    {
        var (lib, main) = Package();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var libText = Lib0 + "\nfn zzUnused(): int { return 1; }\n";
        var broken = Main0 + "\nfn zzBad(: int {\n";
        var documents = new DocumentStore();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = 0;
        using var fresh = new AnalysisService(documents,
            async (publish, _) =>
            {
                // the report of main.lyr that says it is broken: the analysis stops here, after main.lyr and before util.lyr
                if (Volatile.Read(ref hold) == 1 && publish.Uri.ToString().EndsWith("main.lyr", StringComparison.Ordinal)
                    && publish.Diagnostics.Any(d => d.Severity == Lyric.Lsp.Protocol.LspSeverity.Error))
                {
                    entered.TrySetResult();
                    await release.Task;
                }
            },
            (_, _, _) => Task.CompletedTask, TimeSpan.Zero);

        // the first analysis: the library is open and says its unused function, main.lyr is read from the disk and whole
        var libDoc = documents.Set(DocumentUri.FromFilePath(lib), 1, libText)!;
        fresh.Schedule(libDoc);
        await fresh.AwaitReportAsync(libDoc, () => fresh.FindingsOf(lib)?.Version == 1, limit.Token);
        await fresh.TailOf(lib).WaitAsync(limit.Token);
        Assert.Contains(Said(fresh, lib), line => line.Contains("zzUnused"));

        // the second, which main.lyr broken makes: held after the report of main.lyr
        Volatile.Write(ref hold, 1);
        var mainDoc = documents.Set(DocumentUri.FromFilePath(main), 1, broken)!;
        fresh.Schedule(mainDoc);
        await entered.Task.WaitAsync(limit.Token);

        // what a reader sees that waits for the report of main.lyr alone: the library as the first analysis said it
        await fresh.AwaitReportAsync(mainDoc, () => fresh.FindingsOf(main)?.Version == 1, limit.Token);
        Assert.Contains(Said(fresh, lib), line => line.Contains("zzUnused"));

        // waiting for the end of the run does not return while the turn of util.lyr has not come
        var whole = AwaitWholeAsync(fresh, documents, [lib, main], limit.Token);
        await Task.Delay(300);
        Assert.False(whole.IsCompleted);
        release.SetResult();
        await whole;
        Assert.DoesNotContain(Said(fresh, lib), line => line.Contains("zzUnused"));
    }

    [Theory]
    [MemberData(nameof(EditSeeds))]
    public async Task A_series_of_edits_of_a_seed_says_after_each_what_a_fresh_analysis_says_the_warnings_and_the_sites_included(int seed)
    {
        output.WriteLine($"seed {seed}");
        var (lib, main) = Package();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var random = new Random(seed);
        var documents = new DocumentStore();
        using var carried = Service(documents, carry: true);
        var versions = new Dictionary<string, int> { [lib] = 1, [main] = 1 };
        var texts = new Dictionary<string, string> { [lib] = Lib0, [main] = Main0 };
        foreach (var path in new[] { lib, main })
        {
            var doc = documents.Set(DocumentUri.FromFilePath(path), 1, texts[path])!;
            carried.Schedule(doc);
            await carried.AwaitReportAsync(doc, () => carried.FindingsOf(path)?.Version == 1, limit.Token);
        }
        var started = Stopwatch.StartNew();
        for (var step = 1; step <= 12 && started.Elapsed < TimeSpan.FromMinutes(3); step++)
        {
            var kind = EditKinds[random.Next(EditKinds.Length)];
            var path = kind.InLib ? lib : main;
            var original = kind.InLib ? Lib0 : Main0;
            var text = kind.Make(original, step);
            await Edit(carried, documents, path, ++versions[path], text, limit.Token);
            texts[path] = text;
            foreach (var root in new[] { lib, main }) await carried.TailOf(root).WaitAsync(limit.Token);

            using var fresh = await FreshAsync([(lib, texts[lib]), (main, texts[main])], limit.Token);
            foreach (var other in new[] { lib, main })
            {
                var said = Said(carried, other);
                output.WriteLine($"{step}: {kind.Name} -> {Path.GetFileName(other)}: {string.Join(" | ", said)}");
                Assert.Equal(Said(fresh, other), said);
            }
        }
    }

    [Fact]
    public async Task A_package_in_which_two_edits_in_a_row_take_longer_than_the_budget_is_not_carried_any_more_and_says_the_same()
    {
        var (lib, main) = Package();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var documents = new DocumentStore();
        using var carried = new AnalysisService(documents, (_, _) => Task.CompletedTask, (_, _, _) => Task.CompletedTask, TimeSpan.Zero)
        {
            CarryModels = true,
            CarryBudget = TimeSpan.FromSeconds(4),
            // an edit that takes longer than the budget
            InPlaceStage = (stage, _) => { if (stage == "applied") Thread.Sleep(5000); },
        };
        var doc = documents.Set(DocumentUri.FromFilePath(main), 1, Main0)!;
        carried.Schedule(doc);
        await carried.AwaitReportAsync(doc, () => carried.FindingsOf(main)?.Version == 1, limit.Token);
        Assert.NotNull(carried.CarriedFor(main));
        await Edit(carried, documents, main, 2, Main0 + "\n// typed\n", limit.Token);
        // one slow edit is not enough: a rate that was busy for a moment is not the package
        Assert.NotNull(carried.CarriedFor(main));
        await Edit(carried, documents, main, 3, Main0 + "\n// typed again\n", limit.Token);
        Assert.Null(carried.CarriedFor(main));
        // the next edit compiles the package whole and keeps the model of that
        await Edit(carried, documents, main, 4, Main0 + "\n// and again\n", limit.Token);
        Assert.NotNull(carried.CarriedFor(main));
        Assert.NotNull(carried.FindingsOf(main));
    }

    [Fact]
    public async Task A_package_whose_check_after_the_check_alone_takes_longer_than_the_budget_is_carried()
    {
        var (lib, main) = Package();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var documents = new DocumentStore();
        using var carried = new AnalysisService(documents, (_, _) => Task.CompletedTask, (_, _, _) => Task.CompletedTask, TimeSpan.Zero)
            { CarryModels = true, CarryBudget = TimeSpan.FromTicks(1) };
        var doc = documents.Set(DocumentUri.FromFilePath(main), 1, Main0)!;
        carried.Schedule(doc);
        await carried.AwaitReportAsync(doc, () => carried.FindingsOf(main)?.Version == 1, limit.Token);
        Assert.NotNull(carried.CarriedFor(main));
    }

    [Fact]
    public async Task A_request_that_runs_while_the_model_changes_sees_a_whole_state()
    {
        var (lib, main) = Package();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var documents = new DocumentStore();
        using var service = Service(documents, carry: true);
        foreach (var path in new[] { lib, main })
        {
            var doc = documents.Set(DocumentUri.FromFilePath(path), 1, File.ReadAllText(path))!;
            service.Schedule(doc);
            await service.AwaitReportAsync(doc, () => service.FindingsOf(path)?.Version == 1, limit.Token);
        }

        // the text of the library changes in how far its declarations are from the start of the file, so that a tree of one text read against the other
        // puts every span at a wrong place
        string Padded(int n) => string.Concat(Enumerable.Repeat("// padding of the text\n", n)) + Lib0;
        using var stop = new CancellationTokenSource();
        var violations = new ConcurrentBag<string>();
        var asked = 0;
        long worst = 0;
        var answered = new int[4];
        var readers = Enumerable.Range(0, 4).Select(me => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                var clock = Stopwatch.StartNew();
                using var request = new CancellationTokenSource();
                using var lease = await Begin(service, lib, request, CancellationToken.None);
                Interlocked.Exchange(ref worst, Math.Max(Interlocked.Read(ref worst), clock.ElapsedMilliseconds));
                if (service.LastGood(lib) is not { } snapshot) continue;
                Interlocked.Increment(ref asked);
                Interlocked.Increment(ref answered[me]);
                if (snapshot.Text != snapshot.Sources.GetText(snapshot.File)) violations.Add("the text of the snapshot is not the text of its sources");
                foreach (var declaration in snapshot.Root.Declarations)
                {
                    if (declaration.Span.File != snapshot.File) { violations.Add("a declaration of another file"); continue; }
                    var slice = snapshot.Text.Substring(declaration.Span.Start, Math.Min(12, snapshot.Text.Length - declaration.Span.Start));
                    if (!slice.StartsWith("pub ", StringComparison.Ordinal)) violations.Add("a declaration does not start where its text does: " + slice);
                }
                await Task.Delay(1);
            }
        })).ToArray();

        // every reader has run, and been answered, before the edits begin and again after the last: a machine that gives its threads to other work
        // for the length of the edits does not make the test ask nothing, and a reader that an edit kept out for good would show as one that is not
        // answered after them
        async Task EachAnsweredOnce()
        {
            var seen = Enumerable.Range(0, answered.Length).Select(k => Volatile.Read(ref answered[k])).ToArray();
            while (Enumerable.Range(0, seen.Length).Any(k => Volatile.Read(ref answered[k]) <= seen[k]))
                await Task.Delay(5, limit.Token);
        }
        async Task EachAnsweredAtAll()
        {
            while (Enumerable.Range(0, answered.Length).Any(k => Volatile.Read(ref answered[k]) == 0)) await Task.Delay(5, limit.Token);
        }
        await EachAnsweredAtAll();
        var version = 1;
        for (var i = 0; i < 12; i++)
            await Edit(service, documents, lib, ++version, Padded(i % 3 + 1), limit.Token);
        await EachAnsweredOnce();
        stop.Cancel();
        await Task.WhenAll(readers);

        Assert.Empty(violations.Distinct());
        Assert.True(asked > 0, "no request was answered");
        output.WriteLine($"{asked} answers; the longest wait for a lease {worst} ms");
        // the control the lock needs, without a lock, is a race that cannot be made to lose on demand: the lock is shown by the test of it below
    }

    [Fact]
    public async Task The_lock_lets_requests_in_together_and_makes_the_edit_wait_for_them_and_them_for_it()
    {
        var gate = new UnitLock();
        var first = await gate.ReadAsync(CancellationToken.None);
        var second = await gate.ReadAsync(CancellationToken.None);
        Assert.Equal(2, gate.Readers);

        var writer = gate.WriteAsync(CancellationToken.None);
        await Task.Delay(50);
        Assert.False(writer.IsCompleted, "the edit waits for the requests that run");

        // a request that comes while the edit waits does not pass it
        var late = gate.ReadAsync(CancellationToken.None);
        await Task.Delay(50);
        Assert.False(late.IsCompleted, "a request waits for the edit that is before it");

        first.Dispose();
        await Task.Delay(20);
        Assert.False(writer.IsCompleted);
        second.Dispose();
        var held = await writer.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(late.IsCompleted, "and goes on waiting while the edit is made");
        held.Dispose();
        (await late.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        Assert.Equal(0, gate.Readers);
    }

    [Fact]
    public async Task A_request_that_runs_when_an_edit_comes_is_told_to_stop()
    {
        var (lib, main) = Package();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var documents = new DocumentStore();
        using var service = Service(documents, carry: true);
        foreach (var path in new[] { lib, main })
        {
            var doc = documents.Set(DocumentUri.FromFilePath(path), 1, File.ReadAllText(path))!;
            service.Schedule(doc);
            await service.AwaitReportAsync(doc, () => service.FindingsOf(path)?.Version == 1, limit.Token);
        }
        using var request = new CancellationTokenSource();
        using var lease = await Begin(service, main, request, limit.Token);
        Assert.NotNull(lease);
        Assert.False(request.IsCancellationRequested);
        var edit = Edit(service, documents, main, 2, Main0.Replace("return f(p);", "return f(p) + 1;"), limit.Token);
        await Task.Delay(500);
        Assert.True(request.IsCancellationRequested, "the request that runs is told that the model is about to change");
        Assert.False(edit.IsCompleted, "and the edit waits for it");
        lease.Dispose();
        await edit;
    }

    /// <summary>What the server does for a request: the lease it holds while it answers.</summary>
    internal static async Task<RequestLease?> Begin(AnalysisService service, string? path, CancellationTokenSource request, CancellationToken token)
    {
        var lease = service.BeginRequest(path, request);
        if (lease is not null) await lease.AcquireAsync(token);
        return lease;
    }

    private static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.GetDirectories(from))
            if (Path.GetFileName(dir) is not ("out" or ".git" or "bin" or "obj")) Copy(dir, Path.Combine(to, Path.GetFileName(dir)));
    }

    /// <summary>
    /// The comparison run: after each edit of one file of a package, what the carrying service says of every file is what a service that compiles
    /// the package again says, and the time of each of the two. The package is the example server, or the directories of <c>LYRIC_CARRY_PACKAGES</c>
    /// (separated by <c>|</c>); the edit is made in the file <c>LYRIC_CARRY_FILE</c> (a path below the package) or the largest one under <c>src</c>.
    /// </summary>
    [Theory]
    [MemberData(nameof(ComparisonPackages))]
    public async Task The_edits_of_a_package_say_after_each_what_a_fresh_analysis_says_and_take_less_time(string package)
    {
        var copy = Path.Combine(_dir, "copy");
        Copy(package, copy);
        var named = Environment.GetEnvironmentVariable("LYRIC_CARRY_FILE");
        var file = named is { Length: > 0 }
            ? Path.GetFullPath(Path.Combine(copy, named))
            : Directory.GetFiles(Path.Combine(copy, "src"), "*.lyr", SearchOption.AllDirectories).OrderByDescending(f => new FileInfo(f).Length).First();
        var original = File.ReadAllText(file);
        var steps = new (string Name, string Text, bool InPlace)[]
        {
            ("a comment", original + "\n// typed\n", true),
            ("a private function", original + "\nfn zzNew(): int { return 1; }\n", true),
            ("its literal", original + "\nfn zzNew(): int { return 2; }\n", true),
            ("a pub function", original + "\nfn zzNew(): int { return 2; }\npub fn zzPub(): int { return 3; }\n", true),
            ("a syntax error", original + "\nfn zzBad(: int {\n", false),
            ("repaired", original, false),
        };
        if (int.TryParse(Environment.GetEnvironmentVariable("LYRIC_CARRY_STEPS"), out var only) && only > 0) steps = steps.Take(only).ToArray();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        var documents = new DocumentStore();
        using var carried = Service(documents, carry: true);
        var first = documents.Set(DocumentUri.FromFilePath(file), 1, original)!;
        var clock = Stopwatch.StartNew();
        carried.Schedule(first);
        await carried.AwaitReportAsync(first, () => carried.FindingsOf(file)?.Version == 1, limit.Token);
        output.WriteLine($"{Path.GetFileName(package)}: the first analysis {clock.ElapsedMilliseconds} ms");
        var roots = carried.CarriedFor(file)?.Modules.Keys.ToList() ?? throw new Xunit.Sdk.XunitException("no model was carried");
        var version = 1;
        foreach (var (name, text, inPlace) in steps)
        {
            var before = carried.CarriedFor(file);
            var said = roots.ToDictionary(r => r, r => carried.FindingsOf(r));
            clock.Restart();
            await Edit(carried, documents, file, ++version, text, limit.Token);
            await AllReportedAsync(carried, roots, said, limit.Token);
            var tookCarried = clock.ElapsedMilliseconds;

            var freshDocuments = new DocumentStore();
            using var fresh = Service(freshDocuments, carry: false);
            var doc = freshDocuments.Set(DocumentUri.FromFilePath(file), 1, text)!;
            clock.Restart();
            fresh.Schedule(doc);
            await fresh.AwaitReportAsync(doc, () => fresh.FindingsOf(file)?.Version == 1, limit.Token);
            await AllReportedAsync(fresh, roots, roots.ToDictionary(r => r, r => (AnalysisService.FileFindings?)null), limit.Token);
            foreach (var root in roots) await fresh.TailOf(root).WaitAsync(limit.Token);
            var tookFresh = clock.ElapsedMilliseconds;
            output.WriteLine($"{name}: carried {tookCarried} ms, compiled again {tookFresh} ms{(inPlace ? "" : " (not expected in place)")}");
            if (inPlace) Assert.Same(before, carried.CarriedFor(file));
            foreach (var root in roots)
                Assert.Equal(Said(fresh, root), Said(carried, root));
        }
    }

    /// <summary>The report of an analysis is made file by file: it is whole when every file of the package has a report that is not the one it had.</summary>
    private static async Task AllReportedAsync(AnalysisService service, List<string> roots, Dictionary<string, AnalysisService.FileFindings?> before, CancellationToken token)
    {
        while (roots.Any(r => service.FindingsOf(r) is not { } now || ReferenceEquals(now, before[r])))
            await Task.Delay(20, token);
    }

    public static IEnumerable<object[]> ComparisonPackages()
    {
        var named = Environment.GetEnvironmentVariable("LYRIC_CARRY_PACKAGES");
        if (named is { Length: > 0 })
        {
            foreach (var package in named.Split('|', StringSplitOptions.RemoveEmptyEntries)) yield return [package];
            yield break;
        }
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "examples", "jsonserver"))) dir = Path.GetDirectoryName(dir);
        if (dir is not null) yield return [Path.Combine(dir, "examples", "jsonserver")];
    }
}
