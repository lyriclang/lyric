using System.Diagnostics;
using Lyric.Lsp.Analysis;
using Lyric.Lsp.Documents;
using Lyric.Lsp.Protocol;
using Xunit.Abstractions;

namespace Lyric.Tests.Lsp;

public sealed class NewFunctionTimeMeasure(ITestOutputHelper output)
{
    [Fact]
    public async Task Measure()
    {
        var package = Environment.GetEnvironmentVariable("LYRIC_LSP_PKG");
        var rel = Environment.GetEnvironmentVariable("LYRIC_LSP_FILE");
        if (package is null || rel is null) return;
        var path = Path.GetFullPath(Path.Combine(package, rel));
        var text0 = File.ReadAllText(path);
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        var documents = new DocumentStore();
        var uri = DocumentUri.FromFilePath(path);
        var sw = Stopwatch.StartNew();
        long errorsAt = -1, tailAt = -1;
        var published = new List<(int? Version, long At, int Count)>();
        using var service = new AnalysisService(documents, (p, _) =>
        {
            if (p.Uri == uri) lock (published) published.Add((p.Version, sw.ElapsedMilliseconds, p.Diagnostics.Count()));
            return Task.CompletedTask;
        }, (m, _, _) => { if (m.StartsWith("an edit is taken") || m.StartsWith("what is said after")) output.WriteLine("   LOG " + m); return Task.CompletedTask; }, TimeSpan.Zero) { CarryModels = true, CarryBudget = TimeSpan.MaxValue };
        var laps = new List<string>();
        Lyric.Sema.IncrementalCheck.Profile = (w, ms) => { lock (laps) laps.Add(w + " " + ms); };
        var doc = documents.Set(uri, 1, text0)!;
        service.Schedule(doc);
        await service.AwaitReportAsync(doc, () => service.FindingsOf(path)?.Version == 1, limit.Token);
        await service.TailOf(path).WaitAsync(limit.Token);
        output.WriteLine($"open whole: {sw.ElapsedMilliseconds} ms (load {Environment.GetEnvironmentVariable("LYRIC_LOAD") ?? "?"})");
        lock (laps) laps.Clear();
        var text = text0;
        var kinds = new (string Name, Func<string, int, string> Edit)[]
        {
            ("comment", (t, k) => t + "// c" + k + "\n"),
            ("new function", (t, k) => t + "\nfn zzNew" + k + "(a: int): int { return a + " + k + "; }\n"),
            ("body of new function", (t, k) => t.Replace("return a + " + (k - 1) + ";", "return a + " + k + ";")),
        };
        var version = 1;
        var times = new Dictionary<string, List<(long Errors, long Tail)>>();
        for (var round = 1; round <= 3; round++)
            foreach (var (name, edit) in kinds)
            {
                if (name == "body of new function" && !text.Contains("zzNew")) continue;
                var k = round * 10 + (name == "body of new function" ? 2 : 1);
                if (name == "body of new function") text = text.Replace("return a + " + (round * 10 + 1) + ";", "return a + " + k + ";");
                else text = edit(text, round * 10 + 1);
                version++;
                int before; lock (published) before = published.Count;
                var start = sw.ElapsedMilliseconds;
                var d = documents.Set(uri, version, text)!;
                service.Schedule(d);
                await service.AwaitReportAsync(d, () => service.FindingsOf(path)?.Version == version, limit.Token);
                long errors; lock (published) errors = published.Skip(before).First(p => p.Version == version).At - start;
                await service.TailOf(path).WaitAsync(limit.Token);
                long tail; lock (published) tail = published.Last(p => p.Version == version).At - start;
                if (!times.TryGetValue(name, out var l)) times[name] = l = [];
                l.Add((errors, tail));
                lock (laps) { output.WriteLine("   LAPS " + string.Join(" | ", laps)); laps.Clear(); }
                output.WriteLine($"{name} round {round}: message {errors} ms, tail published {tail} ms");
            }
        foreach (var (name, l) in times)
        {
            var e = l.Select(x => x.Errors).Order().ToList(); var t = l.Select(x => x.Tail).Order().ToList();
            output.WriteLine($"SUMMARY {name}: message min {e[0]} median {e[e.Count / 2]} | tail min {t[0]} median {t[t.Count / 2]}");
        }
    }
}
