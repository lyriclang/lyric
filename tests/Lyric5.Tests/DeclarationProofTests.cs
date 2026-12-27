using System.Text;
using System.Text.RegularExpressions;
using Lyric.Compiler;
using Lyric.Core;
using Lyric.Resolver;
using Lyric.Sema;
using Lyric5.Build;
using Lyric5.Compiler;

namespace Lyric5.Tests;

/// <summary>
/// A sequence of mixed edits of declarations at whole packages — a type, a function, a constant, an <c>extend</c> block added; a field given to a
/// type; a function or a type renamed; a declaration taken away — each taken in place by <see cref="IncrementalCheck"/>, and after every one
/// what the program says and the sizes of its tables are what a fresh check of the edited program says; at the end, so is the C. The edits are chosen
/// from a seed (<c>LYRIC_PROOF_SEED</c>, default 1; <c>LYRIC_PROOF_STEPS</c>, default 8), so a failure can be run again. Where an edit is checked
/// whole instead, the reason is counted (<c>LYRIC_COST_OUT</c> gets the counts). The control runs the same sequence against a fresh check of the
/// program without the edits, and must differ.
/// </summary>
public class DeclarationProofTests(Xunit.Abstractions.ITestOutputHelper output)
{
    public static IEnumerable<object[]> Packages() => PackageProofTests.Packages();

    private sealed record Step(string Module, string What, string? Fallback, string[] Lists, IReadOnlyDictionary<string, string> Texts);
    private sealed record Ran(List<Step> Steps, string? C, int Taken, string Dir, int Attempts, int Names);

    public static readonly Dictionary<string, int> Reasons = new();

    private static string[] ListsOf(Compilation comp, BindingResult binding, TypeResult types, DiagnosticEngine de, string dir, bool kept = false)
    {
        string Path(FileId f) => comp.Sources.GetPath(f).Replace('\\', '/').Replace(dir.Replace('\\', '/'), "<dir>");
        string Where(Span s) { var p = comp.Sources.LocateStart(s); return $"{Path(s.File)}:{p.Line}:{p.Column}"; }
        return
        [
            string.Join("\n", de.SortedSnapshot().Select(d => $"{d.Severity}[{d.Code}] {Where(d.Span)} {d.Message.Replace('\\', '/').Replace(dir.Replace('\\', '/'), "<dir>")}")),
            string.Join("|", types.OriginReport().Where(e => e.Key != "_blockConformances").OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}={e.Value.Entries}")),
            // what a check of each module of the program depends on, as it stands: the same whether the module was checked whole or taken again in place
            string.Join("|", comp.Modules.Where(m => !comp.IsCached(m)).OrderBy(m => m.FullName, StringComparer.Ordinal).Select(m => $"{m.FullName}={ModuleFingerprint.Of(m, binding, types, "proof")}")),
            // what the model holds of the dependencies of each module: kept and renewed by the edits, or made whole from the model as it stands
            string.Join("|", IncrementalCheck.DependenciesOf(comp, binding, types, "proof", kept).OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}>{string.Join(",", e.Value)}")),
        ];
    }

    private static string Normalize(string c, string dir) =>
        c.Replace('\\', '/').Replace(dir.Replace('\\', '/'), "<dir>").Replace(dir.Replace("\\", "//"), "<dir>");

    /// <summary>The edits, per module: the lines added after its text.</summary>
    private sealed class Edits
    {
        public readonly Dictionary<string, List<string>> Added = new();
        private int _n;
        public Edits(int start) => _n = start;
        public int Count => _n;

        public string Pick(Random random, string module, IReadOnlyList<(string Module, string Fn)> exported)
        {
            if (!Added.TryGetValue(module, out var lines)) Added[module] = lines = [];
            var types = lines.Select(l => Regex.Match(l, @"^pub struct (Zz[TU]\d+) ")).Where(m => m.Success).Select(m => m.Groups[1].Value).ToList();
            var movable = lines.Select((l, i) => (l, i)).Where(x => Regex.IsMatch(x.l, @"^pub (fn zzf|let zzc)")).ToList();
            while (true)
            {
                var n = ++_n;
                switch (random.Next(14))
                {
                    case 0: lines.Add($"pub struct ZzT{n} {{ pub v: int }}"); return $"add type ZzT{n}";
                    case 1: lines.Add($"pub fn zzf{n}(): int {{ return {n}; }}"); return $"add function zzf{n}";
                    case 2: lines.Add($"pub let zzc{n} = {n};"); return $"add constant zzc{n}";
                    case 3 when types.Count > 0:
                    {
                        var t = types[random.Next(types.Count)];
                        lines.Add($"extend {t} {{ pub fn zzm{n}(): int {{ return this.v + {n}; }} }}");
                        return $"add extend block of {t}";
                    }
                    case 4 when types.Count > 0:
                    {
                        var t = types[random.Next(types.Count)];
                        var at = lines.FindIndex(l => l.StartsWith($"pub struct {t} "));
                        lines[at] = lines[at].Replace(" }", $", pub w{n}: string }}");
                        return $"add a field to {t}";
                    }
                    case 5 when movable.Count > 0:
                    {
                        var (l, i) = movable[random.Next(movable.Count)];
                        lines[i] = Regex.Replace(l, @"zz([fc])(\d+)", $"zz$1$2r{n}");
                        return $"rename {Regex.Match(l, @"zz[fc]\d+").Value}";
                    }
                    case 6 when types.Count > 0:
                    {
                        var t = types[random.Next(types.Count)];
                        var renamed = "ZzU" + Regex.Match(t, @"\d+").Value + "r" + n;
                        for (var i = 0; i < lines.Count; i++) lines[i] = Regex.Replace(lines[i], $@"\b{t}\b", renamed);
                        return $"rename type {t}";
                    }
                    case 7 when lines.Count > 0:
                    {
                        var i = random.Next(lines.Count);
                        var m = Regex.Match(lines[i], @"^pub struct (Zz[TU]\w+) ");
                        if (m.Success) { var t = m.Groups[1].Value; lines.RemoveAll(l => Regex.IsMatch(l, $@"\b{t}\b")); return $"remove type {t}"; }
                        var what = lines[i];
                        lines.RemoveAt(i);
                        return $"remove {what[..Math.Min(30, what.Length)]}";
                    }
                    // imports: one is added with a use, or taken out with what used it, or passed on with `pub import`: the modules that import this one
                    // depend on what it re-exports
                    case 11 when exported.Count > 0:
                    case 13 when exported.Count > 0:
                    {
                        var (other, fn) = exported[random.Next(exported.Count)];
                        var re = random.Next(2) == 0 ? "pub " : "";
                        if (lines.Any(l => l.Contains($"import {other} {{ {fn} }};"))) continue;
                        lines.Add($"{re}import {other} {{ {fn} }};");
                        lines.Add($"pub fn zzu{n}(): int {{ return {fn}(); }}");
                        return $"add {re}import of {fn} from {other}";
                    }
                    case 12:
                    {
                        var at = lines.FindIndex(l => Regex.IsMatch(l, @"^(pub )?import "));
                        if (at < 0) continue;
                        var name = Regex.Match(lines[at], @"\{ (\w+) \}").Groups[1].Value;
                        var gone = lines[at];
                        lines.RemoveAll(l => l == gone || Regex.IsMatch(l, $@"^pub fn zzu\d+\(\): int \{{ return {name}\(\); \}}$"));
                        return $"remove the import of {name}";
                    }
                    // edits that leave every declaration as it was: the module is taken in place with its trees swapped
                    case 8: lines.Add($"// typed {n}"); return "add a comment";
                    case 9 when movable.Count > 0:
                    {
                        var (l, i) = movable[random.Next(movable.Count)];
                        if (!Regex.IsMatch(l, @"return \d+;")) continue;
                        lines[i] = Regex.Replace(l, @"return \d+;", $"return {n};");
                        return $"change the body of {Regex.Match(l, @"zzf\d+(r\d+)?").Value}";
                    }
                }
            }
        }
    }

    /// <summary>Whether a file is in the directory: only the files of the copy are edited, never those of a package the program reads from a cache.</summary>
    private static bool Under(string path, string dir) =>
        Path.GetFullPath(path).StartsWith(Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static Project Open(string package) => PackageProofTests.OpenForTests(package);

    private static string CopyOf(string package)
    {
        var from = PackageProofTests.RootOf(package);
        var to = Path.Combine(Path.GetTempPath(), "lyric5-tests", "declproof-" + Guid.NewGuid().ToString("N")[..8]);
        foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(from, f);
            var parts = rel.Split(Path.DirectorySeparatorChar);
            if (parts[0] is "out" or "bin" or "obj" || parts.Contains(".git")) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(to, rel))!);
            File.Copy(f, Path.Combine(to, rel));
        }
        return to;
    }

    /// <summary>The edited program checked whole: what it says, its tables, and its C when <paramref name="withC"/>.</summary>
    private static (string[] Lists, string? C) Fresh(string suffix, string dir, string baseDir, IReadOnlyDictionary<string, string> texts, bool withC)
    {
        foreach (var (path, text) in texts) File.WriteAllText(Path.Combine(dir, Path.GetRelativePath(baseDir, path)), text);
        var project = Open(dir + suffix);
        string[]? lists = null;
        var options = Lyric5.Build.Pipeline.CheckOptions(project) with
        {
            CheckAgain = (comp, binding, de, types) => { lists = ListsOf(comp, binding, types, de, dir); return types; },
        };
        var result = SourceCompiler.Lower(ScriptSource.FromDisk(project.Source, project.Module), options);
        string? c = null;
        if (withC && result.Ir is not null) c = Normalize(CEmitter.Join(CEmitter.Emit(result.Ir, result.Sources, options.StdlibRoot!)), dir);
        return (lists!, c);
    }

    private static Ran Run(string package, string root, int seed, int steps, int names)
    {
        var project = Open(package);
        var dir = root;
        var ran = new List<Step>();
        var random = new Random(seed);
        var edits = new Edits(names);
        var attempts = 0;
        var taken = 0;
        string? c = null;
        var options = Lyric5.Build.Pipeline.CheckOptions(project) with
        {
            CheckAgain = (comp, binding, de, types) =>
            {
                var candidates = comp.Modules.Where(m => !comp.IsCached(m) && !m.FullName.StartsWith("std.", StringComparison.Ordinal) && Under(comp.Sources.GetPath(comp.AstOf(m).Span.File), dir)).OrderBy(m => m.FullName, StringComparer.Ordinal).ToArray();
                var originals = candidates.ToDictionary(m => m.FullName, m => comp.Sources.GetText(comp.AstOf(m).Span.File));
                var texts = new Dictionary<string, string>();
                // the model holds the table of dependencies from the first edit on, so that every edit renews it
                IncrementalCheck.DependenciesOf(comp, binding, types, "proof", kept: true);
                for (var step = 0; step < steps && candidates.Length > 0; step++)
                {
                    attempts++;
                    var module = candidates[random.Next(candidates.Length)];
                    var saved = edits.Added.TryGetValue(module.FullName, out var l) ? l.ToList() : [];
                    var exported = edits.Added.Where(a => a.Key != module.FullName)
                        .SelectMany(a => a.Value.Select(line => Regex.Match(line, @"^pub fn (zzf\d+(r\d+)?)\(")).Where(m => m.Success).Select(m => (a.Key, m.Groups[1].Value))).ToList();
                    var what = edits.Pick(random, module.FullName, exported);
                    var file = comp.AstOf(module).Span.File;
                    var text = originals[module.FullName] + "\n" + string.Join("\n", edits.Added[module.FullName]) + "\n";
                    var done = IncrementalCheck.Apply(comp, binding, de, types, module, text, "proof");
                    if (done.Fallback is { } why)
                    {
                        lock (Reasons) Reasons[why] = Reasons.GetValueOrDefault(why) + 1;
                        // refused before the swap: the program is as it was, and so is the text of the file
                        if (comp.Sources.GetText(file) != text) { edits.Added[module.FullName] = saved; continue; }
                        ran.Add(new Step(module.FullName, what, why, ListsOf(comp, binding, done.Types, de, dir), new Dictionary<string, string>(texts) { [comp.Sources.GetPath(file)] = text }));
                        return done.Types;
                    }
                    lock (Reasons) Reasons["taken in place"] = Reasons.GetValueOrDefault("taken in place") + 1;
                    taken++;
                    types = done.Types;
                    texts[comp.Sources.GetPath(file)] = text;
                    ran.Add(new Step(module.FullName, what, null, ListsOf(comp, binding, types, de, dir, kept: true), new Dictionary<string, string>(texts)));
                }
                return types;
            },
        };
        var result = SourceCompiler.Lower(ScriptSource.FromDisk(project.Source, project.Module), options);
        if (ran.Count > 0 && ran[^1].Fallback is null && result.Ir is not null)
            c = Normalize(CEmitter.Join(CEmitter.Emit(result.Ir, result.Sources, options.StdlibRoot!)), dir);
        return new Ran(ran, c, taken, dir, attempts, edits.Count);
    }

    private static int Compare(string suffix, Ran ran, string copy, string baseDir, bool control, StringBuilder report)
    {
        var mismatches = 0;
        for (var i = 0; i < ran.Steps.Count; i++)
        {
            var step = ran.Steps[i];
            if (step.Fallback is not null) { report.AppendLine($"  step {i + 1}: {step.What} in {step.Module}: checked whole ({step.Fallback})"); continue; }
            var last = i == ran.Steps.Count - 1;
            var (lists, c) = Fresh(suffix, copy, baseDir, control ? new Dictionary<string, string>() : step.Texts, withC: last && ran.C is not null);
            var same = lists[0] == step.Lists[0] && lists[1] == step.Lists[1] && lists[2] == step.Lists[2] && lists[3] == step.Lists[3];
            if (!same) mismatches++;
            report.AppendLine($"  step {i + 1}: {step.What} in {step.Module}: {(same ? "same" : "DIFFERENT")}");
            if (!same && !control)
            {
                for (var k = 0; k < 4; k++)
                    if (lists[k] != step.Lists[k])
                    {
                        var (w, a) = (lists[k].Split(k == 0 ? '\n' : '|'), step.Lists[k].Split(k == 0 ? '\n' : '|'));
                        var at = Enumerable.Range(0, Math.Min(w.Length, a.Length)).FirstOrDefault(j => w[j] != a[j], Math.Min(w.Length, a.Length));
                        report.AppendLine($"    list {k} differs from entry {at}:\n      whole: {string.Join(" | ", w.Skip(at).Take(2))}\n      again: {string.Join(" | ", a.Skip(at).Take(2))}");
                    }
            }
            if (last && ran.C is not null && c is not null && c != ran.C) {
                mismatches++;
                report.AppendLine("    the C differs");
                if (Environment.GetEnvironmentVariable("LYRIC_COST_OUT") is { Length: > 0 } dump)
                {
                    Directory.CreateDirectory(dump);
                    File.WriteAllText(Path.Combine(dump, "whole.c"), c);
                    File.WriteAllText(Path.Combine(dump, "again.c"), ran.C);
                }
            }
        }
        return mismatches;
    }

    private void Write(string package, string name, StringBuilder report)
    {
        output.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("LYRIC_COST_OUT") is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, name + "_" + Path.GetFileName(package.TrimEnd('/', '\\')).Replace('|', '_') + ".txt"), report.ToString());
        }
    }

    private static int Every => int.TryParse(Environment.GetEnvironmentVariable("LYRIC_CENSUS_EVERY"), out var s) && s > 0 ? s : 1;
    private static int Seed => int.TryParse(Environment.GetEnvironmentVariable("LYRIC_PROOF_SEED"), out var s) ? s : 1;
    private static int Steps => int.TryParse(Environment.GetEnvironmentVariable("LYRIC_PROOF_STEPS"), out var s) ? s : 8;

    private static string Suffix(string package) => package == "std" ? "|main" : package.Contains('|') ? package[package.IndexOf('|')..] : "";

    private sealed record Driven(int Mismatches, int Taken, int Attempts, int Runs, StringBuilder Report);

    /// <summary>Runs of edits one after the other: where an edit is checked whole the run ends and the next begins from the edited files.</summary>
    private static Driven Drive(string package, bool control, int steps)
    {
        var work = CopyOf(package);
        var reference = CopyOf(package);
        var report = new StringBuilder($"{package}, seed {Seed}, {steps} steps{(control ? ", control" : "")}\n");
        var (mismatches, taken, attempts, runs, names) = (0, 0, 0, 0, 0);
        try
        {
            while (attempts < steps && runs < 12)
            {
                runs++;
                var ran = Run(work + Suffix(package), work, Seed + runs, steps - attempts, names);
                report.AppendLine($" run {runs}:");
                mismatches += Compare(Suffix(package), ran, reference, work, control, report);
                (taken, attempts, names) = (taken + ran.Taken, attempts + Math.Max(ran.Attempts, 1), ran.Names);
                if (ran.Steps.Count > 0)
                    foreach (var (path, text) in ran.Steps[^1].Texts)
                    {
                        Assert.True(Under(path, work), "an edit outside the copy: " + path);
                        File.WriteAllText(path, text);
                        File.WriteAllText(Path.Combine(reference, Path.GetRelativePath(work, path)), text);
                    }
                if (ran.Attempts == 0) break;
            }
        }
        finally
        {
            try { Directory.Delete(work, true); } catch (IOException) { }
            try { Directory.Delete(reference, true); } catch (IOException) { }
        }
        return new Driven(mismatches, taken, attempts, runs, report);
    }

    [Theory]
    [MemberData(nameof(Packages))]
    public void A_sequence_of_mixed_edits_of_declarations_says_after_each_what_a_fresh_check_says(string package)
    {
        var driven = Drive(package, control: false, Steps);
        driven.Report.AppendLine($"taken in place {driven.Taken} of {driven.Attempts} in {driven.Runs} runs; " + string.Join("; ", Reasons.Select(r => $"{r.Key}: {r.Value}")));
        Write(package, "decl", driven.Report);
        Assert.True(driven.Mismatches == 0, driven.Report.ToString());
        Assert.True(driven.Taken > 0, "at least one edit was taken in place\n" + driven.Report);
    }

    [Theory]
    [MemberData(nameof(Packages))]
    public void The_control_against_a_program_without_the_edits_is_different(string package)
    {
        var driven = Drive(package, control: true, Math.Min(Steps, 4));
        Assert.True(driven.Taken > 0, "nothing was taken in place\n" + driven.Report);
        Assert.True(driven.Mismatches > 0, "the control found no difference\n" + driven.Report);
    }

    private sealed class CheckClock : ICompilerProgress
    {
        private long _started;
        public TimeSpan Check;
        public void BeginPhase(Phase phase, string detail = "") { if (phase == Phase.Check) _started = System.Diagnostics.Stopwatch.GetTimestamp(); }
        public void UpdateDetail(string detail) { }
        public void EndPhase(TimeSpan? elapsedOverride = null) { if (_started != 0) { Check += System.Diagnostics.Stopwatch.GetElapsedTime(_started); _started = 0; } }
        public void ReportPhase(Phase phase, string detail, TimeSpan elapsed) { }
    }

    /// <summary>What an edit of declarations of every module of a package does: four kinds (a function added, a type added, the first public function renamed,
    /// the first function taken away), each from the program as it was; which are taken in place and why not, and how long they take next to the check of
    /// the whole. Nothing is compared here (the proof above does that); the numbers go to <c>LYRIC_COST_OUT</c>.</summary>
    [Theory]
    [MemberData(nameof(Packages))]
    public void Fallbacks_by_reason_and_the_time_of_an_edit_of_declarations(string package)
    {
        var dir = CopyOf(package);
        try
        {
            var project = Open(dir + Suffix(package));
            var whole = new CheckClock();
            _ = SourceCompiler.Lower(ScriptSource.FromDisk(project.Source, project.Module), Lyric5.Build.Pipeline.CheckOptions(project) with { Progress = whole });
            var report = new StringBuilder();
            var reasons = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
            var times = new List<double>();
            var stopped = "";
            var options = Lyric5.Build.Pipeline.CheckOptions(project) with
            {
                CheckAgain = (comp, binding, de, types) =>
                {
                    var own = comp.Modules.Where(m => !comp.IsCached(m) && !m.FullName.StartsWith("std.", StringComparison.Ordinal)
                        && Under(comp.Sources.GetPath(comp.AstOf(m).Span.File), dir)).OrderBy(m => m.FullName, StringComparer.Ordinal).Where((_, i) => i % Every == 0).ToArray();
                    foreach (var m in own)
                    {
                        var file = comp.AstOf(m).Span.File;
                        var original = comp.Sources.GetText(file);
                        var tree = comp.AstOf(m);
                        var fn = tree.Declarations.OfType<Lyric.AST.FunctionDecl>().FirstOrDefault(f => f.Visibility == Lyric.AST.VisibilityWord.Pub && f.Body is not null);
                        var any = tree.Declarations.OfType<Lyric.AST.FunctionDecl>().FirstOrDefault(f => f.Name != "main" && f.Body is not null);
                        var kinds = new List<(string Kind, string Text)>
                        {
                            ("function added", original + "\npub fn zzfadd(): int { return 1; }\n"),
                            ("type added", original + "\npub struct ZzTadd { pub v: int }\n"),
                        };
                        if (fn is not null) kinds.Add(("function renamed", original[..fn.NameSpan.Start] + fn.Name + "Zz" + original[fn.NameSpan.End..]));
                        if (any is not null) kinds.Add(("function taken away", original[..any.Span.Start] + original[any.Span.End..]));
                        foreach (var (kind, text) in kinds)
                        {
                            var t = System.Diagnostics.Stopwatch.StartNew();
                            var done = IncrementalCheck.Apply(comp, binding, de, types, m, text, "census");
                            var ms = t.Elapsed.TotalMilliseconds;
                            var why = done.Fallback ?? "taken in place";
                            if (!reasons.TryGetValue($"{kind}: {why}", out var l)) reasons[$"{kind}: {why}"] = l = [];
                            l.Add(m.FullName);
                            if (done.Fallback is null) times.Add(ms);
                            if (done.Fallback is not null && comp.Sources.GetText(file) == text) { stopped = $"after {kind} in {m.FullName}: {done.Fallback}"; return done.Types; }
                            types = done.Types;
                            var back = IncrementalCheck.Apply(comp, binding, de, types, m, original, "census");
                            if (back.Fallback is not null && comp.Sources.GetText(file) == original) { stopped = $"the way back after {kind} in {m.FullName}: {back.Fallback}"; return back.Types; }
                            if (back.Fallback is not null) { stopped = $"the way back after {kind} in {m.FullName}: {back.Fallback}"; return back.Types; }
                            types = back.Types;
                        }
                    }
                    return types;
                },
            };
            _ = SourceCompiler.Lower(ScriptSource.FromDisk(project.Source, project.Module), options);
            report.AppendLine($"{package}: check of the whole {whole.Check.TotalMilliseconds:F0} ms; edits taken in place {times.Count}");
            if (times.Count > 0) { times.Sort(); report.AppendLine($"time of an edit taken in place: min {times[0]:F0}, median {times[times.Count / 2]:F0}, 90th {times[times.Count * 9 / 10]:F0}, max {times[^1]:F0} ms"); }
            foreach (var (reason, modules) in reasons) report.AppendLine($"  {modules.Count,4} x {reason}{(modules.Count < 4 ? " (" + string.Join(", ", modules) + ")" : "")}");
            if (stopped.Length > 0) report.AppendLine("  stopped " + stopped);
            Write(package, "census", report);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    private static int OnlyKind => int.TryParse(Environment.GetEnvironmentVariable("LYRIC_MEMORY_KIND"), out var s) ? s : -1;
    private static int Edits_ => int.TryParse(Environment.GetEnvironmentVariable("LYRIC_MEMORY_EDITS"), out var s) && s > 0 ? s : 40;

    /// <summary>What a module held at some edit of a long run: the managed memory after a full collection, and the sizes of the tables that could grow with the
    /// number of edits (the files written for blocks, the blocks of the registry, the messages, the entries every table of the check holds).</summary>
    private sealed record Held(int Edit, long Bytes, int Files, int Blocks, int Messages, int Entries, int Bindings);

    /// <summary>A long run of edits of one module, bodies and declarations mixed (a text read again, a function added, a type added, a function given a new body
    /// by a changed constant), each from the original text: the tables must not grow with the number of edits, and the memory is said at a few places.
    /// <c>LYRIC_MEMORY_EDITS</c> is the number (40 here; 1000 for the measurement).</summary>
    [Theory]
    [MemberData(nameof(Packages))]
    public void The_tables_and_the_memory_do_not_grow_with_the_number_of_edits(string package)
    {
        var dir = CopyOf(package);
        try
        {
            var project = Open(dir + Suffix(package));
            var held = new List<Held>();
            var fallbacks = new List<string>();
            var total = Math.Max(8, Edits_ / 4 * 4);
            // every mark is of the first kind of edit, so that what the tables hold is the same at each
            var marks = new[] { 4, total / 10 / 4 * 4, total / 2 / 4 * 4, total }.Where(m => m >= 4).ToHashSet();
            var options = Lyric5.Build.Pipeline.CheckOptions(project) with
            {
                CheckAgain = (comp, binding, de, types) =>
                {
                    var m = comp.Modules.Where(x => !comp.IsCached(x) && !x.FullName.StartsWith("std.", StringComparison.Ordinal)
                        && Under(comp.Sources.GetPath(comp.AstOf(x).Span.File), dir)).OrderBy(x => x.FullName, StringComparer.Ordinal).First();
                    var file = comp.AstOf(m).Span.File;
                    var original = comp.Sources.GetText(file);
                    for (var i = 1; i <= total; i++)
                    {
                        var text = (OnlyKind >= 0 ? OnlyKind : i % 4) switch
                        {
                            0 => original + $"\n// edit {i}\n",
                            1 => original + "\npub fn zzfadd(): int { return " + i + "; }\n",
                            2 => original + "\npub struct ZzTadd { pub v: int }\n",
                            _ => original + "\npub fn zzfadd(): int { return 1; }\npub struct ZzTadd { pub v: int, pub w: int }\n",
                        };
                        var done = IncrementalCheck.Apply(comp, binding, de, types, m, text, "memory");
                        if (done.Fallback is not null) fallbacks.Add($"{i}: {done.Fallback}");
                        types = done.Types;
                        if (done.Fallback is not null && comp.Sources.GetText(file) != text) break;
                        if (marks.Contains(i))
                        {
                            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                            held.Add(new Held(i, GC.GetTotalMemory(true), comp.Sources.FileCount, comp.Extensions.Blocks.Count, de.Count,
                                types.OriginReport().Sum(e => e.Value.Entries), binding.Count));
                        }
                    }
                    return types;
                },
            };
            _ = SourceCompiler.Lower(ScriptSource.FromDisk(project.Source, project.Module), options);
            var report = new StringBuilder();
            report.AppendLine($"{package}: {total} edits; fell back at {fallbacks.Count}" + (fallbacks.Count > 0 ? " (" + string.Join("; ", fallbacks.Take(3)) + ")" : ""));
            foreach (var h in held) report.AppendLine($"  after {h.Edit,5}: {h.Bytes / 1048576.0:F1} MiB managed; files {h.Files}, blocks {h.Blocks}, messages {h.Messages}, table entries {h.Entries}, bindings {h.Bindings}");
            Write(package, "memory", report);
            output.WriteLine(report.ToString());
            Assert.True(held.Count >= 2, "the run did not reach two marks");
            // the first marks come after every kind of edit was made once; from there on the tables stand
            var (first, last) = (held[0], held[^1]);
            Assert.Equal((first.Files, first.Blocks, first.Messages, first.Entries, first.Bindings), (last.Files, last.Blocks, last.Messages, last.Entries, last.Bindings));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}
