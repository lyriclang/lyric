using System.Diagnostics;
using System.Text;
using Lyric.Compiler;
using Lyric.Core;
using Lyric.Sema;
using Lyric5.Build;
using Lyric5.Compiler;

namespace Lyric5.Tests;

/// <summary>
/// What the check of an edited module costs next to the check of the package, over every module a package has: a last line added to it, which
/// changes no declaration. Which modules refuse it and why, how many modules the check takes, how long it takes; and for a sample the way
/// the editor goes — a text the reader has a say on, then the healed text. The numbers go to <c>LYRIC_COST_OUT</c> (a directory) when it is
/// set. <c>LYRIC_PROOF_PACKAGES</c> adds packages as in <see cref="PackageProofTests"/>.
/// </summary>
public class IncrementalCostTests(Xunit.Abstractions.ITestOutputHelper output)
{
    public static IEnumerable<object[]> Packages() => PackageProofTests.Packages();

    private sealed class CheckClock : ICompilerProgress
    {
        private long _started;
        public TimeSpan Check;
        public void BeginPhase(Phase phase, string detail = "") { if (phase == Phase.Check) _started = Stopwatch.GetTimestamp(); }
        public void UpdateDetail(string detail) { }
        public void EndPhase(TimeSpan? elapsedOverride = null) { if (_started != 0) { Check += Stopwatch.GetElapsedTime(_started); _started = 0; } }
        public void ReportPhase(Phase phase, string detail, TimeSpan elapsed) { }
    }

    [Theory]
    [MemberData(nameof(Packages))]
    public void An_edit_of_a_body_costs_a_share_of_the_check_of_the_package(string package)
    {
        var project = PackageProofTests.OpenForTests(package);
        var clock = new CheckClock();
        var report = new StringBuilder();
        var options = Lyric5.Build.Pipeline.CheckOptions(project) with
        {
            Progress = clock,
            CheckAgain = (comp, binding, de, types) =>
            {
                var own = comp.Modules.Where(m => !comp.IsCached(m)).ToArray();
                var withBlocks = comp.Extensions.Blocks.Select(b => b.Module.FullName).ToHashSet();
                var dependents = own.ToDictionary(m => m.FullName, m => ModuleFingerprint.Dependencies(m, comp, binding, types));
                var importedBy = own.ToDictionary(m => m.FullName, m => dependents.Count(d => d.Value.Contains(m.FullName)));
                var rows = new List<(string Module, double Ms, int Checked, string? Why)>();
                foreach (var m in own)
                {
                    var best = double.MaxValue;
                    var (n, why) = (0, (string?)null);
                    for (var round = 0; round < 2; round++)
                    {
                        var file = comp.AstOf(m).Span.File;
                        var t = Stopwatch.StartNew();
                        var done = IncrementalCheck.Apply(comp, binding, de, types, m, comp.Sources.GetText(file) + $"\n// edit {round}\n", "t");
                        var ms = t.Elapsed.TotalMilliseconds;
                        types = done.Types;
                        (n, why) = (done.Checked, done.Fallback);
                        if (why is not null) break;
                        best = Math.Min(best, ms);
                    }
                    rows.Add((m.FullName, why is null ? best : 0, n, why));
                }
                var done2 = rows.Where(r => r.Why is null).ToArray();
                var fullMs = 0.0;   // filled in by the caller below
                report.AppendLine($"modules {comp.Modules.Count}, own {own.Length}, of them taken in place {done2.Length}");
                foreach (var g in rows.Where(r => r.Why is not null).GroupBy(r => r.Why!).OrderByDescending(g => g.Count()))
                    report.AppendLine($"  refused ({g.Count()}): {g.Key}: {string.Join(", ", g.Take(6).Select(r => r.Module))}{(g.Count() > 6 ? ", …" : "")}");
                if (done2.Length > 0)
                {
                    var ms = done2.Select(r => r.Ms).Order().ToArray();
                    report.AppendLine($"time of the edit (min of 2): min {ms[0]:F1}, median {ms[ms.Length / 2]:F1}, 90th {ms[ms.Length * 9 / 10]:F1}, max {ms[^1]:F1} ms");
                    var cs = done2.Select(r => r.Checked).Order().ToArray();
                    report.AppendLine($"modules checked: min {cs[0]}, median {cs[cs.Length / 2]}, max {cs[^1]}");
                    foreach (var (label, pick) in new (string, Func<(string Module, double Ms, int Checked, string? Why), bool>)[]
                    {
                        ("a leaf (imported by none)", r => importedBy[r.Module] == 0),
                        ("with extension blocks", r => withBlocks.Contains(r.Module)),
                    })
                    {
                        var one = done2.Where(pick).OrderBy(r => r.Ms).ElementAtOrDefault(done2.Where(pick).Count() / 2);
                        if (one.Module is not null) report.AppendLine($"{label}: {one.Module} {one.Ms:F1} ms, {one.Checked} checked");
                    }
                    var most = done2.OrderByDescending(r => importedBy[r.Module]).First();
                    report.AppendLine($"the most imported that was taken: {most.Module} (needed by {importedBy[most.Module]}) {most.Ms:F1} ms, {most.Checked} checked");
                }
                // the editor's way: a text the reader has a say on, then the healed text
                var sample = done2.Where(r => !r.Module.StartsWith("std.")).Take(6).ToArray();
                foreach (var r in sample)
                {
                    var m = comp.Modules.Single(x => x.FullName == r.Module);
                    var file = comp.AstOf(m).Span.File;
                    var text = comp.Sources.GetText(file);
                    var before = de.Count;
                    var t = Stopwatch.StartNew();
                    var broken = IncrementalCheck.Apply(comp, binding, de, types, m, text + "\npub fn (\n", "t");
                    var brokenMs = t.Elapsed.TotalMilliseconds;
                    t.Restart();
                    var healed = IncrementalCheck.Apply(comp, binding, de, types, m, text, "t");
                    report.AppendLine($"broken then healed {r.Module}: broken {(broken.Fallback ?? "taken")} in {brokenMs:F1} ms, messages {before} -> {de.Count}; "
                        + $"healed {(healed.Fallback ?? $"taken, {healed.Checked} checked")} in {t.Elapsed.TotalMilliseconds:F1} ms");
                    types = healed.Types;
                }
                _ = fullMs;
                return types;
            },
        };
        var result = SourceCompiler.Lower(ScriptSource.FromDisk(project.Source, project.Module), options);
        Assert.True(result.Ir is not null);
        report.AppendLine($"check phase of the whole: {clock.Check.TotalMilliseconds:F1} ms (the edits above are inside it)");
        if (Environment.GetEnvironmentVariable("LYRIC_COST_OUT") is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "inc_" + Path.GetFileName(package.TrimEnd('/', '\\')).Replace('|', '_') + ".txt"), report.ToString());
        }
        output.WriteLine(report.ToString());
    }

    /// <summary>
    /// How many modules an edit of the interface of each own module can reach, by the edges the check has had so far (what the checked
    /// expressions touch and what the fingerprints name) and by those with the types the declarations name: directly and along the chain of
    /// dependents, and how many modules would make the check give up for being more than half of the program.
    /// </summary>
    [Theory]
    [MemberData(nameof(Packages))]
    public void The_modules_an_edit_of_an_interface_reaches_with_the_edges_of_declarations(string package)
    {
        var project = PackageProofTests.OpenForTests(package);
        var report = new StringBuilder();
        var options = Lyric5.Build.Pipeline.CheckOptions(project) with
        {
            CheckAgain = (comp, binding, de, types) =>
            {
                var own = comp.Modules.Where(m => !comp.IsCached(m) && !m.FullName.StartsWith("std.", StringComparison.Ordinal)).ToArray();
                var bound = ModuleFingerprint.BoundModules(comp, binding);
                var before = own.ToDictionary(m => m.FullName, m => ModuleFingerprint.Dependencies(m, comp, binding, types));
                var after = own.ToDictionary(m => m.FullName, m => ModuleFingerprint.Dependencies(m, comp, binding, types, bound[m.FullName]));
                var total = comp.Modules.Count;
                (int Direct, int Chain) Reach(Dictionary<string, IReadOnlyCollection<string>> edges, string from)
                {
                    var direct = own.Count(m => m.FullName != from && edges[m.FullName].Contains(from));
                    var seen = new HashSet<string> { from };
                    var work = new Queue<string>([from]);
                    while (work.Count > 0)
                    {
                        var at = work.Dequeue();
                        foreach (var m in own)
                            if (!seen.Contains(m.FullName) && edges[m.FullName].Contains(at)) { seen.Add(m.FullName); work.Enqueue(m.FullName); }
                    }
                    return (direct, seen.Count - 1);
                }
                var rows = own.Select(m => (m.FullName, Old: Reach(before, m.FullName), New: Reach(after, m.FullName))).ToArray();
                report.AppendLine($"modules {total}, own {own.Length}, half {total / 2}");
                foreach (var (label, pick) in new (string, Func<(string Name, (int Direct, int Chain) Old, (int Direct, int Chain) New), (int Direct, int Chain)>)[]
                    { ("before", r => r.Old), ("after", r => r.New) })
                {
                    var direct = rows.Select(r => pick(r).Direct).Order().ToArray();
                    var chain = rows.Select(r => pick(r).Chain).Order().ToArray();
                    report.AppendLine($"{label}: direct dependents median {direct[direct.Length / 2]}, max {direct[^1]}; along the chain median {chain[chain.Length / 2]}, "
                        + $"max {chain[^1]}; give up when the first change reaches them (1 + chain > half): {chain.Count(c => 1 + c > total / 2)} of {rows.Length}; "
                        + $"(direct > half): {direct.Count(c => 1 + c > total / 2)}");
                }
                foreach (var r in rows.OrderByDescending(r => r.New.Chain).Take(5))
                    report.AppendLine($"  most reached: {r.FullName}: direct {r.Old.Direct} -> {r.New.Direct}, chain {r.Old.Chain} -> {r.New.Chain}");
                return types;
            },
        };
        var result = SourceCompiler.Lower(ScriptSource.FromDisk(project.Source, project.Module), options);
        Assert.True(result.Ir is not null);
        output.WriteLine(report.ToString());
    }

    /// <summary>Which messages stand in a module's file without a home, by code: what keeps the module from being taken in place.</summary>
    [Theory]
    [MemberData(nameof(Packages))]
    public void Messages_without_a_home_by_code(string package)
    {
        var project = PackageProofTests.OpenForTests(package);
        var report = new StringBuilder();
        var options = Lyric5.Build.Pipeline.CheckOptions(project) with
        {
            CheckAgain = (comp, binding, de, types) =>
            {
                var byCode = new SortedDictionary<string, (int Messages, HashSet<string> Modules)>(StringComparer.Ordinal);
                var withoutHome = 0;
                foreach (var m in comp.Modules.Where(m => !comp.IsCached(m)))
                {
                    var file = comp.AstOf(m).Span.File;
                    for (var i = 0; i < de.Count; i++)
                    {
                        if (de.HomeAt(i) is not null) continue;
                        var d = de.Diagnostics[i];
                        if (d.Span.File != file && !(d.Labels ?? []).Any(l => l.Span.File == file)) continue;
                        withoutHome++;
                        var key = d.Code + " " + d.Severity;
                        var (n, mods) = byCode.GetValueOrDefault(key, (0, new HashSet<string>()));
                        mods.Add(m.FullName);
                        byCode[key] = (n + 1, mods);
                    }
                }
                report.AppendLine($"messages {de.Count}, without a home in an own file: {withoutHome}");
                foreach (var (code, (n, mods)) in byCode.OrderByDescending(e => e.Value.Modules.Count))
                    report.AppendLine($"  {code}: {n} messages in {mods.Count} modules");
                return types;
            },
        };
        var result = SourceCompiler.Lower(ScriptSource.FromDisk(project.Source, project.Module), options);
        Assert.True(result.Ir is not null);
        output.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("LYRIC_COST_OUT") is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "homeless_" + Path.GetFileName(package.TrimEnd('/', '\\')).Replace('|', '_') + ".txt"), report.ToString());
        }
    }
}
