using System.Text.Json;
using Lyric.Lsp.Analysis;
using Lyric.Lsp.Documents;
using Lyric.Lsp.Protocol;
using Lyric.Resolver;
using Xunit.Abstractions;

namespace Lyric.Tests.Lsp;

/// <summary>
/// What the model of a package that is changed in place must hold to: whatever happens in the middle of an edit, a snapshot says what its text says;
/// an edit that is refused before the model is touched leaves the snapshots; a request holds the model it asks about, whichever the model it
/// finds when its turn comes; a request that waits for an analysis does not hold the model the analysis changes; what is published is read
/// before the next edit can change it.
/// </summary>
public sealed class CarriedUnitSafetyTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lyric-lsp-safe-" + Guid.NewGuid().ToString("N")[..8]);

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

    private AnalysisService Service(DocumentStore documents, Action<string, CancellationToken>? stage = null,
        Func<PublishDiagnosticsParams, CancellationToken, Task>? publish = null, TimeSpan? debounce = null) =>
        new(documents, publish ?? ((_, _) => Task.CompletedTask), (_, _, _) => Task.CompletedTask, debounce ?? TimeSpan.Zero)
            { CarryModels = true, CarryBudget = TimeSpan.MaxValue, InPlaceStage = stage };

    private static async Task Open(AnalysisService service, DocumentStore documents, string path, string text, CancellationToken limit)
    {
        var doc = documents.Set(DocumentUri.FromFilePath(path), 1, text)!;
        service.Schedule(doc);
        await service.AwaitReportAsync(doc, () => service.FindingsOf(path)?.Version == 1, limit);
    }

    private static async Task Edit(AnalysisService service, DocumentStore documents, string path, int version, string text, CancellationToken limit)
    {
        var doc = documents.Set(DocumentUri.FromFilePath(path), version, text)!;
        service.Schedule(doc);
        await service.AwaitReportAsync(doc, () => service.FindingsOf(path)?.Version == version, limit);
    }

    private static CarriedUnit Fake() =>
        new(null!, null!, null!, null!, null!, new Dictionary<string, Lyric.Resolver.ModuleSymbol>(), default, default) { Entry = null! };

    [Fact]
    public async Task A_snapshot_says_what_its_text_says_when_the_analysis_of_an_edit_is_withdrawn_in_the_middle()
    {
        var (lib, main) = Package();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var documents = new DocumentStore();
        var inconsistent = new List<string>();
        var began = 0;
        AnalysisService? service = null;
        OpenDocument? third = null;
        Task asked = Task.CompletedTask;
        service = Service(documents, (stage, token) =>
        {
            if (stage == "begin") began++;
            // the second analysis begins where the first was withdrawn: what a request is answered from, under the lease it holds, is the snapshots
            if (stage == "begin" && began == 3)
                asked = Task.Run(async () =>
                {
                    using var request = new CancellationTokenSource();
                    using var lease = await CarriedUnitTests.Begin(service!, main, request, CancellationToken.None);
                    if (service!.LastGood(main) is { } snapshot && snapshot.Text != snapshot.Sources.GetText(snapshot.File))
                        inconsistent.Add("a snapshot has the text of one edit and the sources of another");
                });
            if (stage == "applied" && began == 2)
            {
                // a keystroke while the model has been changed and the rest of the check has not been said
                third = documents.Set(DocumentUri.FromFilePath(main), 3, Main0.Replace("return f(p);", "return f(p) + 2;"))!;
                service!.Schedule(third);
                var spin = SpinWait.SpinUntil(() => token.IsCancellationRequested, TimeSpan.FromSeconds(30));
                Assert.True(spin, "the analysis is withdrawn by the newer text");
            }
        });
        using var _ = service;
        await Open(service, documents, lib, Lib0, limit.Token);
        await Open(service, documents, main, Main0, limit.Token);
        var doc = documents.Set(DocumentUri.FromFilePath(main), 2, Main0.Replace("return f(p);", "return f(p) + 1;"))!;
        service.Schedule(doc);
        await service.AwaitReportAsync(doc, () => third is not null, limit.Token);
        await service.AwaitReportAsync(third!, () => service.FindingsOf(main)?.Version == 3, limit.Token);
        await asked.WaitAsync(limit.Token);
        Assert.Empty(inconsistent);
        var last = service.LastGood(main)!;
        Assert.Equal(last.Text, last.Sources.GetText(last.File));
    }

    [Fact]
    public async Task An_edit_that_is_refused_before_the_model_is_touched_leaves_the_snapshots()
    {
        var (lib, main) = Package();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var documents = new DocumentStore();
        var said = new List<bool>();
        AnalysisService? service = null;
        service = Service(documents, (stage, _) =>
        {
            if (stage == "refused") said.Add(service!.LastGood(main) is not null && service.LastGood(lib) is not null);
        });
        using var _ = service;
        await Open(service, documents, lib, Lib0, limit.Token);
        await Open(service, documents, main, Main0, limit.Token);
        var before = service.LastGood(main);
        Assert.NotNull(before);
        // a syntax error outside the body of a function: the text is not taken in the model, and what the model says of places is still the old text
        await Edit(service, documents, main, 2, Main0 + "\nfn broken(: int {\n", limit.Token);
        Assert.Equal([true], said);
    }

    [Fact]
    public async Task A_request_that_asks_about_no_file_holds_every_model_that_is_carried()
    {
        var (lib, main) = Package();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var documents = new DocumentStore();
        using var service = Service(documents);
        await Open(service, documents, lib, Lib0, limit.Token);
        await Open(service, documents, main, Main0, limit.Token);
        var unit = service.CarriedFor(main)!;
        await service.TailOf(main).WaitAsync(limit.Token);
        using var request = new CancellationTokenSource();
        using var lease = await CarriedUnitTests.Begin(service, null, request, limit.Token);
        Assert.NotNull(lease);
        Assert.Equal(1, lease!.Held);
        Assert.Equal(1, unit.Lock.Readers);
    }

    [Fact]
    public async Task A_request_that_waited_for_a_model_that_was_replaced_holds_the_one_that_is_there_now()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var (a, b) = (Fake(), Fake());
        var current = a;
        using var request = new CancellationTokenSource();
        using var lease = new RequestLease(() => [("k", current)], (_, unit) => ReferenceEquals(unit, current), request);
        var write = await a.Lock.WriteAsync(limit.Token);
        var acquiring = lease.AcquireAsync(limit.Token);
        await Task.Delay(300);
        Assert.False(acquiring.IsCompleted);
        current = b;
        write.Dispose();
        await acquiring;
        Assert.Equal(0, a.Lock.Readers);
        Assert.Equal(1, b.Lock.Readers);
    }

    [Fact]
    public async Task A_request_that_waits_for_the_analysis_of_a_new_text_does_not_hold_the_model_and_is_not_withdrawn_by_it()
    {
        var (lib, main) = Package();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var documents = new DocumentStore();
        using var service = Service(documents, debounce: TimeSpan.FromMilliseconds(400));
        await Open(service, documents, lib, Lib0, limit.Token);
        await Open(service, documents, main, Main0, limit.Token);
        using var request = new CancellationTokenSource();
        using var lease = await CarriedUnitTests.Begin(service, main, request, limit.Token);
        RequestLease.Current.Value = lease;
        var doc = documents.Set(DocumentUri.FromFilePath(main), 2, Main0.Replace("return f(p);", "return f(p) + 1;"))!;
        service.Schedule(doc);
        // what a hover does that comes right after a keystroke: it waits for the analysis of the text it was asked about
        await service.AwaitReportAsync(doc, () => service.LastGood(main)?.Version == 2, limit.Token).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.False(request.IsCancellationRequested, "the analysis it waited for did not withdraw it");
        Assert.Equal(2, service.LastGood(main)!.Version);
        Assert.Equal(1, lease!.Held);
        RequestLease.Current.Value = null;
    }

    [Fact]
    public async Task What_is_published_of_an_edit_is_read_before_the_next_edit_can_change_the_model()
    {
        var (lib, main) = Package();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var documents = new DocumentStore();
        var published = new List<PublishDiagnosticsParams>();
        var wrong = Main0.Replace("return f(p);", "return f(p, 1);");
        var shifted = "\n\n\n" + wrong;
        AnalysisService? service = null;
        var released = 0;
        service = Service(documents, (stage, _) =>
        {
            if (stage != "released" || ++released != 2) return;
            // the next edit takes the model as soon as the write lease is let go
            var unit = service!.CarriedFor(main)!;
            using var write = unit.Lock.WriteAsync(CancellationToken.None).GetAwaiter().GetResult();
            var module = unit.Modules[main];
            unit.Generation++;
            unit.Types.ThawModules();
            var done = Lyric.Sema.IncrementalCheck.Apply(unit.Compilation, unit.Binding, unit.Diagnostics, unit.Types, module, shifted, "t");
            Assert.True(done.Done, done.Fallback);
            unit.Types = done.Types;
            unit.Types.FreezeModules();
        }, (p, _) => { lock (published) published.Add(p); return Task.CompletedTask; });
        using var _ = service;
        await Open(service, documents, lib, Lib0, limit.Token);
        await Open(service, documents, main, Main0, limit.Token);
        await Edit(service, documents, main, 2, wrong, limit.Token);
        var mine = published.Where(p => p.Version == 2 && p.Uri == DocumentUri.FromFilePath(main)).ToList();
        Assert.NotEmpty(mine);
        var lines = mine[^1].Diagnostics.Select(d => d.Range.Start.Line).Distinct().ToList();
        // `return f(p, 1);` is the fourth line of the text that was analysed
        Assert.Equal([3], lines);
    }

    [Fact]
    public async Task What_is_said_after_the_check_of_an_edit_arrives_apart_from_the_edit_and_is_what_a_whole_check_says()
    {
        var (lib, main) = Package();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var edited = Main0.Replace("    return f(p);", "    let zz = 1;\n    return f(p);");
        async Task<List<(string Code, string Message, int Line)>> Last(bool carry)
        {
            var documents = new DocumentStore();
            var published = new List<PublishDiagnosticsParams>();
            using var service = new AnalysisService(documents, (p, _) => { lock (published) published.Add(p); return Task.CompletedTask; },
                (_, _, _) => Task.CompletedTask, TimeSpan.Zero) { CarryModels = carry, CarryBudget = TimeSpan.MaxValue };
            await Open(service, documents, lib, Lib0, limit.Token);
            await Open(service, documents, main, Main0, limit.Token);
            await Edit(service, documents, main, 2, edited, limit.Token);
            await service.TailOf(main).WaitAsync(limit.Token);
            lock (published)
                return published.Last(p => p.Version == 2 && p.Uri == DocumentUri.FromFilePath(main))
                    .Diagnostics.Select(d => (d.Code?.ToString() ?? "", d.Message, d.Range.Start.Line)).ToList();
        }
        var carried = await Last(true);
        var whole = await Last(false);
        // what is said after the check puts no text into the sources that requests read: edits do not make them grow
        var documents2 = new DocumentStore();
        using var counted = Service(documents2);
        await Open(counted, documents2, lib, Lib0, limit.Token);
        await Open(counted, documents2, main, Main0, limit.Token);
        await counted.TailOf(main).WaitAsync(limit.Token);
        var files = counted.CarriedFor(main)!.Sources.FileCount;
        for (var v = 2; v < 8; v++)
        {
            await Edit(counted, documents2, main, v, edited + "// " + v + "\n", limit.Token);
            await counted.TailOf(main).WaitAsync(limit.Token);
        }
        Assert.Equal(files, counted.CarriedFor(main)!.Sources.FileCount);
        Assert.Contains(carried, d => d.Message.Contains("zz"));
        Assert.Equal(whole, carried);
    }

    // The messages of an edit are published before the work after its check begins: a wait for the work that is asked in between must wait for the
    // check first. The publication is held here, so that the order is the one that was seen once under load.
    [Fact]
    public async Task The_wait_for_what_is_said_after_the_check_waits_for_the_check_of_the_edit_first()
    {
        var (lib, main) = Package();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var edited = Main0.Replace("    return f(p);", "    let zz = 1;\n    return f(p);");
        var documents = new DocumentStore();
        var published = new List<PublishDiagnosticsParams>();
        var held = false;
        using var service = new AnalysisService(documents, (p, _) => { lock (published) published.Add(p); return Task.CompletedTask; },
            (_, _, _) => Task.CompletedTask, TimeSpan.Zero)
        {
            CarryModels = true, CarryBudget = TimeSpan.MaxValue,
            InPlaceStage = (stage, _) => { if (stage == "published" && held) Thread.Sleep(1500); },
        };
        await Open(service, documents, lib, Lib0, limit.Token);
        await Open(service, documents, main, Main0, limit.Token);
        held = true;
        await Edit(service, documents, main, 2, edited, limit.Token);
        await service.TailOf(main).WaitAsync(limit.Token);
        lock (published)
            Assert.Contains(published.Last(p => p.Version == 2 && p.Uri == DocumentUri.FromFilePath(main)).Diagnostics, d => d.Message.Contains("zz"));
    }

    [Fact]
    public async Task The_next_edit_withdraws_what_is_said_after_the_check_of_the_one_before()
    {
        var (lib, main) = Package();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var documents = new DocumentStore();
        var published = new List<PublishDiagnosticsParams>();
        AnalysisService? service = null;
        var withdrawn = false;
        var begun = 0;
        var armed = false;
        service = new AnalysisService(documents, (p, _) => { lock (published) published.Add(p); output.WriteLine($"PUB {Path.GetFileName(p.Uri)} v{p.Version} n={p.Diagnostics.Count}"); return Task.CompletedTask; }, (m, _, _) => { output.WriteLine("LOG " + m); return Task.CompletedTask; }, TimeSpan.Zero) { CarryModels = true, CarryBudget = TimeSpan.MaxValue, InPlaceStage = (stage, token) =>
        {
            if (stage != "tail-running" || !Volatile.Read(ref armed) || Interlocked.Increment(ref begun) != 1) return;
            // the tail of the first edit holds its read lease; a second edit comes, and has to be let through: the tail is withdrawn
            var next = documents.Set(DocumentUri.FromFilePath(main), 3, Main0.Replace("return f(p);", "let zz = 1;\n    return f(p);"))!;
            service!.Schedule(next);
            withdrawn = SpinWait.SpinUntil(() => token.IsCancellationRequested, TimeSpan.FromSeconds(20));
        } };
        using var _ = service;
        await Open(service, documents, lib, Lib0, limit.Token);
        await Open(service, documents, main, Main0, limit.Token);
        // the second edit is made by the hook, once the tail of this one begins: only the last is waited for
        await service.TailOf(main).WaitAsync(limit.Token);
        Volatile.Write(ref armed, true);
        var first = documents.Set(DocumentUri.FromFilePath(main), 2, Main0.Replace("return f(p);", "return f(p) + 1;"))!;
        service.Schedule(first);
        await service.AwaitReportAsync(first, () => service.FindingsOf(main)?.Version == 3, limit.Token);
        // the tail of the last edit says its messages some time after the edit does
        var said = SpinWait.SpinUntil(() =>
        {
            lock (published) return published.Any(p => p.Version == 3 && p.Uri == DocumentUri.FromFilePath(main) && p.Diagnostics.Any(d => d.Message.Contains("zz")));
        }, TimeSpan.FromSeconds(60));
        lock (published) foreach (var p in published) output.WriteLine($"{Path.GetFileName(p.Uri)} v{p.Version}: " + string.Join(" | ", p.Diagnostics.Select(d => d.Message)));
        output.WriteLine("withdrawn=" + withdrawn + " docversion=" + documents.ByPath(main)!.Version);
        Assert.True(said);
        Assert.True(withdrawn);
        lock (published)
        {
            var last = published.Last(p => p.Uri == DocumentUri.FromFilePath(main));
            Assert.Equal(3, last.Version);
            Assert.Contains(last.Diagnostics, d => d.Message.Contains("zz"));
        }
    }

    [Fact]
    public async Task A_hover_the_semantic_tokens_and_a_pull_of_diagnostics_asked_right_after_an_edit_are_all_answered()
    {
        var (lib, main) = Package();
        var libUri = DocumentUri.FromFilePath(lib);
        var mainUri = DocumentUri.FromFilePath(main);
        await using var harness = new ServerHarness(new Lyric.Lsp.LspServerOptions { Debounce = TimeSpan.FromMilliseconds(30), CarryModels = true });
        await harness.InitializeAsync();
        await harness.NotifyAsync(LspMethods.DidOpen, System.Text.Json.JsonSerializer.Serialize(new { textDocument = new { uri = libUri, languageId = "lyric", version = 1, text = Lib0 } }));
        await harness.NotifyAsync(LspMethods.DidOpen, System.Text.Json.JsonSerializer.Serialize(new { textDocument = new { uri = mainUri, languageId = "lyric", version = 1, text = Main0 } }));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var rounds = new List<string>();
        for (var v = 2; v <= 9; v++)
        {
            var roundStarted = clock.Elapsed;
            // what the server said meanwhile, to read where a wait that ran out was stuck
            var said = new List<string>();
            await harness.NotifyAsync(LspMethods.DidChange, System.Text.Json.JsonSerializer.Serialize(new
            {
                textDocument = new { uri = mainUri, version = v },
                contentChanges = new[] { new { text = Main0.Replace("return f(p);", "return f(p) + " + v + ";") } },
            }));
            var hover = await harness.RequestAsync(LspMethods.Hover, System.Text.Json.JsonSerializer.Serialize(new { textDocument = new { uri = mainUri }, position = new { line = 3, character = 11 } }));
            var tokens = await harness.RequestAsync(LspMethods.SemanticTokensFull, System.Text.Json.JsonSerializer.Serialize(new { textDocument = new { uri = mainUri } }));
            // the answers come in the order they are ready, which is not the order they were asked in
            var pull = await harness.RequestAsync(LspMethods.Diagnostic, System.Text.Json.JsonSerializer.Serialize(new { textDocument = new { uri = mainUri } }));
            var waiting = new HashSet<int> { hover, tokens, pull };
            using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            while (waiting.Count > 0)
            {
                JsonElement message;
                try { message = await harness.ReceiveAsync().WaitAsync(bound.Token).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    // a wait that runs out on a machine that is busy is told from a server that is stuck by the state around it
                    ThreadPool.GetAvailableThreads(out var freeWorkers, out _);
                    ThreadPool.GetMaxThreads(out var maxWorkers, out _);
                    throw new Xunit.Sdk.XunitException(
                        $"no answer to {string.Join(" and ", waiting.Select(i => i == hover ? "the hover" : i == tokens ? "the tokens" : "the pull of diagnostics"))} after edit {v}"
                        + $", {(clock.Elapsed - roundStarted).TotalSeconds:F1} s into it ({clock.Elapsed.TotalSeconds:F1} s into the test, {Environment.ProcessorCount} processors)."
                        + $" Earlier edits: {(rounds.Count == 0 ? "none" : string.Join(", ", rounds))}."
                        + $" Thread pool: {ThreadPool.ThreadCount} threads, {maxWorkers - freeWorkers} busy of {maxWorkers}, {ThreadPool.PendingWorkItemCount} items queued, {ThreadPool.CompletedWorkItemCount} done."
                        + $" Said by the server in this round: {(said.Count == 0 ? "nothing" : string.Join("; ", said))}");
                }
                if (message.TryGetProperty("method", out var said1))
                    said.Add($"{(clock.Elapsed - roundStarted).TotalSeconds:F1} s {said1.GetString()}{Detail(message)}");
                else if (message.TryGetProperty("id", out var answered))
                    said.Add($"{(clock.Elapsed - roundStarted).TotalSeconds:F1} s answer {answered}");
                if (message.TryGetProperty("method", out _) || !message.TryGetProperty("id", out var idProperty) || idProperty.ValueKind != JsonValueKind.Number) continue;
                if (waiting.Remove(idProperty.GetInt32()))
                    Assert.False(message.TryGetProperty("error", out var error), "a request after edit " + v + " was answered with an error: " + error);
            }
            rounds.Add($"{v}: {(clock.Elapsed - roundStarted).TotalSeconds:F1} s");
        }
    }

    /// <summary>What a notification of the server says of itself, short: the version a <c>publishDiagnostics</c> is of, the text of a log line.</summary>
    private static string Detail(JsonElement message)
    {
        if (!message.TryGetProperty("params", out var parameters)) return "";
        if (parameters.TryGetProperty("version", out var version)) return $" v{version}";
        if (parameters.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String)
        {
            var said = text.GetString() ?? "";
            return " '" + (said.Length > 90 ? said[..90] + "…" : said) + "'";
        }
        return "";
    }

    [Fact]
    public async Task Requests_asked_at_once_while_what_is_said_after_the_check_runs_are_answered_as_without_it()
    {
        var (lib, main) = Package();
        var libUri = DocumentUri.FromFilePath(lib);
        var mainUri = DocumentUri.FromFilePath(main);
        async Task<List<string>> Run(bool carry)
        {
            await using var harness = new ServerHarness(new Lyric.Lsp.LspServerOptions { Debounce = TimeSpan.FromMilliseconds(30), CarryModels = carry });
            await harness.InitializeAsync();
            await harness.NotifyAsync(LspMethods.DidOpen, JsonSerializer.Serialize(new { textDocument = new { uri = libUri, languageId = "lyric", version = 1, text = Lib0 } }));
            await harness.NotifyAsync(LspMethods.DidOpen, JsonSerializer.Serialize(new { textDocument = new { uri = mainUri, languageId = "lyric", version = 1, text = Main0 } }));
            var answers = new List<string>();
            for (var v = 2; v <= 13; v++)
            {
                await harness.NotifyAsync(LspMethods.DidChange, JsonSerializer.Serialize(new
                {
                    textDocument = new { uri = mainUri, version = v },
                    contentChanges = new[] { new { text = Main0.Replace("return f(p);", "return f(p) + " + v + ";") } },
                }));
                var asked = new Dictionary<int, string>();
                for (var k = 0; k < 1; k++)
                {
                    asked[await harness.RequestAsync(LspMethods.Hover, JsonSerializer.Serialize(new { textDocument = new { uri = mainUri }, position = new { line = 3, character = 11 } }))] = "hover" + k;
                    asked[await harness.RequestAsync(LspMethods.SemanticTokensFull, JsonSerializer.Serialize(new { textDocument = new { uri = mainUri } }))] = "tokens" + k;
                    asked[await harness.RequestAsync(LspMethods.Completion, JsonSerializer.Serialize(new { textDocument = new { uri = mainUri }, position = new { line = 3, character = 11 } }))] = "completion" + k;
                }
                using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(120));
                var got = new SortedDictionary<string, string>(StringComparer.Ordinal);
                while (got.Count < asked.Count)
                {
                    var message = await harness.ReceiveAsync().WaitAsync(bound.Token).ConfigureAwait(false);
                    if (message.TryGetProperty("method", out _) || !message.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number) continue;
                    if (!asked.TryGetValue(id.GetInt32(), out var name)) continue;
                    Assert.False(message.TryGetProperty("error", out var error), name + " after edit " + v + " was answered with an error: " + error);
                    // the number a token answer is given counts the answers made, a request that was run again included: what it says is the data
                    got[name] = message.TryGetProperty("result", out var result) ? Said(name, result) : "";
                }
                // the four of a kind were asked the same thing, and say the same
                foreach (var kind in new[] { "hover", "tokens", "completion" })
                    Assert.Single(got.Where(g => g.Key.StartsWith(kind)).Select(g => g.Value).Distinct());
                answers.Add(v + ":" + got["hover0"] + "|" + got["tokens0"] + "|" + got["completion0"]);
            }
            return answers;
        }
        var with = await Run(true);
        var without = await Run(false);
        for (var i = 0; i < with.Count; i++)
            if (with[i] != without[i]) { var c = with[i].Split('|'); var w = without[i].Split('|'); for (var k = 0; k < c.Length; k++) if (c[k] != w[k]) output.WriteLine("DIFF round " + i + " part " + k + "\n carried: " + c[k] + "\n whole:   " + w[k]); }
        Assert.Equal(without, with);
    }

    // the number a token answer is given counts the answers made, a request that was run again included: what it says is the data;
    // what a completion offers from modules it does not read (auto-import) is what the workspace index holds when it is asked, which a
    // whole check fills by its own timing, so it is left out of what the two are compared on
    private static string Said(string name, JsonElement result)
    {
        var text = System.Text.RegularExpressions.Regex.Replace(result.GetRawText(), "\"resultId\":\"st\\d+\"", "\"resultId\":\"\"");
        if (!name.StartsWith("completion", StringComparison.Ordinal)) return text;
        var items = result.ValueKind == JsonValueKind.Array ? result : result.TryGetProperty("items", out var i) ? i : result;
        if (items.ValueKind != JsonValueKind.Array) return text;
        return string.Join("\n", items.EnumerateArray()
            .Where(x => !(x.TryGetProperty("detail", out var d) && d.GetString() is { } t && t.StartsWith("auto-import", StringComparison.Ordinal)))
            .Select(x => x.GetRawText()));
    }

    private const string Failing = "import app.util { P, f };\nfn boom(a: int): int { return 10 / a; }\nfn main(): int {\n    let zz = 1;\n    let p = P { x = 1 };\n    return f(p) + comptime boom(0);\n}\n";

    private async Task<List<string>> Said(bool carry, string[] texts)
    {
        var (lib, main) = Package();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var documents = new DocumentStore();
        var published = new List<PublishDiagnosticsParams>();
        using var service = new AnalysisService(documents, (p, _) => { lock (published) published.Add(p); return Task.CompletedTask; }, (_, _, _) => Task.CompletedTask, TimeSpan.Zero)
            { CarryModels = carry, CarryBudget = TimeSpan.MaxValue };
        await Open(service, documents, lib, Lib0, limit.Token);
        // what an edit says is said when it is published, which is after the editor's wait for its findings has returned: the publication is waited for
        async Task Published(int version)
        {
            while (true)
            {
                lock (published)
                    if (published.Any(p => p.Version == version && p.Uri == DocumentUri.FromFilePath(main))) return;
                await Task.Delay(5, limit.Token);
            }
        }
        await Open(service, documents, main, texts[0], limit.Token);
        await Published(1);
        if (carry) await service.TailOf(main).WaitAsync(limit.Token);
        for (var i = 1; i < texts.Length; i++)
        {
            await Edit(service, documents, main, i + 1, texts[i], limit.Token);
            await Published(i + 1);
            if (carry) await service.TailOf(main).WaitAsync(limit.Token);
        }
        PublishDiagnosticsParams last;
        lock (published) last = published.Last(p => p.Uri == DocumentUri.FromFilePath(main));
        return last.Diagnostics.Select(d => d.Range.Start.Line + ":" + d.Message).OrderBy(x => x, StringComparer.Ordinal).ToList();
    }

    // a signature changes and the module has an error of its own: the function the other module calls takes another argument
    private const string Changed = "pub struct P { pub x: int }\npub fn f(p: P, n: int): int { return p.x + n; }\npub fn g(p: P): int { return p.x + 1; }\npub fn h(): int { return \"s\"; }\n";

    private async Task<(List<(string Which, List<string> Said)> Published, List<string> LibSaid, List<string> MainSaid)> SaidOfChange(bool carry)
    {
        var (lib, main) = Package();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var documents = new DocumentStore();
        var published = new List<(string, List<string>)>();
        using var service = new AnalysisService(documents, (p, _) =>
            {
                lock (published) published.Add((p.Uri == DocumentUri.FromFilePath(lib) ? "lib" : "main", p.Diagnostics.Select(d => d.Range.Start.Line + ":" + d.Message).OrderBy(x => x, StringComparer.Ordinal).ToList()));
                return Task.CompletedTask;
            }, (_, _, _) => Task.CompletedTask, TimeSpan.Zero)
            { CarryModels = carry, CarryBudget = TimeSpan.MaxValue };
        await Open(service, documents, lib, Lib0, limit.Token);
        await Open(service, documents, main, Main0, limit.Token);
        if (carry) await service.TailOf(main).WaitAsync(limit.Token);
        int before;
        lock (published) before = published.Count;
        await Edit(service, documents, lib, 2, Changed, limit.Token);
        // what the dependents say is said when it is published, after the editor's wait for the findings of the edit has returned
        while (true)
        {
            lock (published)
                if (published.Skip(before).Any(p => p.Item1 == "main" && p.Item2.Count > 0)) break;
            await Task.Delay(5, limit.Token);
        }
        if (carry) await service.TailOf(lib).WaitAsync(limit.Token);
        lock (published)
        {
            var said = published.Skip(before).Select(p => (p.Item1, p.Item2)).ToList();
            return (said, published.Last(p => p.Item1 == "lib").Item2, published.Last(p => p.Item1 == "main").Item2);
        }
    }

    [Fact]
    public async Task An_edit_that_changes_what_other_modules_read_says_its_own_module_first_and_the_modules_that_depend_on_it_after_it()
    {
        var carried = await SaidOfChange(true);
        var fresh = await SaidOfChange(false);
        foreach (var (which, said) in carried.Published) output.WriteLine(which + ": " + string.Join(" | ", said));
        // both errors come, the end is what a fresh check says, and the module's own error was said before the dependent's
        Assert.NotEmpty(carried.LibSaid);
        Assert.NotEmpty(carried.MainSaid);
        Assert.Equal(fresh.LibSaid, carried.LibSaid);
        Assert.Equal(fresh.MainSaid, carried.MainSaid);
        var ownFirst = carried.Published.FindIndex(p => p.Which == "lib" && p.Said.Count > 0);
        var dependentFirst = carried.Published.FindIndex(p => p.Which == "main" && p.Said.Count > 0);
        Assert.True(ownFirst >= 0 && ownFirst < dependentFirst, "the module's own error comes before the dependent's");
        // what was said first is what is said at the end of the module
        Assert.Equal(carried.LibSaid, carried.Published[ownFirst].Said);
    }

    [Fact]
    public async Task A_compile_time_site_that_failed_does_not_keep_the_warnings_from_the_next_edit()
    {
        // the site fails in the text before and after: what the editor says of the edit is what a fresh check says, the warning too
        string[] texts = [Failing, Failing + "// a comment\n", Failing.Replace("comptime boom(0)", "comptime boom(1)"), Failing + "// again\n"];
        for (var n = 1; n <= texts.Length; n++)
        {
            var part = texts.Take(n).ToArray();
            var carried = await Said(true, part);
            var fresh = await Said(false, part.TakeLast(1).ToArray());
            output.WriteLine("after " + n + " texts:\n carried: " + string.Join(" | ", carried) + "\n fresh:   " + string.Join(" | ", fresh));
            Assert.Equal(fresh, carried);
        }
    }

    // the warning of the checker stands where the check has an error: a build says it filtered by the allows, the second arm of the allowed function not at all
    private const string Allowed = "import app.util { P, f };\n@Allow(\"LYR-SEM0112\")\nfn quiet(x: int): int {\n    return match (x) { _ => 1, 2 => 2 };\n}\nfn loud(x: int): int {\n    return match (x) { _ => 1, 2 => 2 };\n}\nfn main(): int {\n    let n: int = \"text\";\n    let p = P { x = 1 };\n    return f(p);\n}\n";

    [Fact]
    public async Task A_program_with_an_error_says_its_warnings_as_a_fresh_check_does_what_an_allow_takes_back_included()
    {
        // the program has an error before and after every edit: the warnings of the whole check are filtered by the allows and the levels as a build says them
        string[] texts = [Allowed, Allowed + "// a comment\n", Allowed + "// a comment\n// another\n"];
        for (var n = 1; n <= texts.Length; n++)
        {
            var part = texts.Take(n).ToArray();
            var carried = await Said(true, part);
            var fresh = await Said(false, part.TakeLast(1).ToArray());
            output.WriteLine("after " + n + " texts:\n carried: " + string.Join(" | ", carried) + "\n fresh:   " + string.Join(" | ", fresh));
            Assert.Equal(fresh, carried);
        }
    }

    [Fact]
    public async Task A_warning_an_edit_did_not_touch_stays_where_it_moved_to_until_what_is_said_after_the_check_replaces_it()
    {
        var (lib, main) = Package();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var documents = new DocumentStore();
        var published = new List<PublishDiagnosticsParams>();
        using var service = Service(documents, null, (p, _) => { lock (published) published.Add(p); return Task.CompletedTask; });
        var with = Main0.Replace("    return f(p);", "    let zz = 1;\n    return f(p);");
        await Open(service, documents, lib, Lib0, limit.Token);
        await Open(service, documents, main, with, limit.Token);
        await service.TailOf(main).WaitAsync(limit.Token);
        lock (published) foreach (var p in published) output.WriteLine($"{p.Uri} v{p.Version}: " + string.Join(" | ", p.Diagnostics.Select(d => d.Message)));
        int LineOfWarning(PublishDiagnosticsParams p) => p.Diagnostics.Where(d => d.Message.Contains("never used")).Select(d => d.Range.Start.Line).DefaultIfEmpty(-1).First();
        int Line(int version) { lock (published) return LineOfWarning(published.First(p => p.Version == version && p.Uri == DocumentUri.FromFilePath(main))); }
        int line;
        lock (published) line = LineOfWarning(published.Last(p => p.Version == 1 && p.Uri == DocumentUri.FromFilePath(main)));
        Assert.True(line >= 0);
        // a line is added above it: the first thing said of the new text has it one line lower
        await Edit(service, documents, main, 2, "// above\n" + with, limit.Token);
        Assert.Equal(line + 1, Line(2));
        await service.TailOf(main).WaitAsync(limit.Token);
        // a change after it leaves it where it is
        await Edit(service, documents, main, 3, "// above\n" + with.Replace("return f(p);", "return f(p) + 1;"), limit.Token);
        Assert.Equal(line + 1, Line(3));
        await service.TailOf(main).WaitAsync(limit.Token);
        // a change in it takes it back, and what is said after the check says it again
        await Edit(service, documents, main, 4, "// above\n" + with.Replace("let zz = 1;", "let zy = 1;"), limit.Token);
        Assert.Equal(-1, Line(4));
        await service.TailOf(main).WaitAsync(limit.Token);
        lock (published) Assert.Equal(line + 1, LineOfWarning(published.Last(p => p.Version == 4 && p.Uri == DocumentUri.FromFilePath(main))));
    }
}
