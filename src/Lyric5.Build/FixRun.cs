using System.Text;
using Lyric.Compiler;
using Lyric.Core;
using Lyric.Parsing;

namespace Lyric5.Build;

/// <summary>
/// <c>lyric fix</c> (spec 16 §6): the safe suggestions of the findings in the package's own files,
/// applied. A pass reads the findings, takes the changes that do not overlap — in each file, in
/// source order —, and writes the files; the next pass reads the changed text, until a pass finds
/// nothing to change or ten have run. What stays — a finding without a safe change, an error — is
/// said as <c>build</c> says it, and a change that needs a reader is one of those. A file whose
/// changes would not parse is left as it was, and no further pass runs.
/// </summary>
public static class FixRun
{
    private const int Passes = 10;

    // moving to an edition goes on until nothing new comes: each pass reaches one level of calls
    // further, and a change once made is not asked for again
    private const int MigrationPasses = 200;

    /// <param name="checks">The front end on each program of the package, or on the library.</param>
    /// <param name="ours">Whether a file is the package's own: a dependency's and std's are not changed.</param>
    /// <param name="root">What the paths said are relative to.</param>
    /// <param name="together">The front end on all of them at once, or null where that would not say
    /// what they say (<see cref="Pipeline.ReadTogether"/>).</param>
    public static int Run(IReadOnlyList<Func<CompileResult>> checks, Func<string, bool> ours, string root, bool dryRun,
        TextWriter output, TextWriter error, Func<CompileResult?>? together = null, Func<string, Replacement, bool>? only = null)
    {
        var events = Lyric.Core.Rendering.RenderStyle.Current.Events;
        var changed = new Dictionary<string, int>(StringComparer.Ordinal);
        var refused = false;
        List<CompileResult> results = [];
        // the sources as each pass left them: one met again, and the changes go back and forth
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = new SortedDictionary<string, string>(StringComparer.Ordinal);
        for (var pass = 0; ; pass++)
        {
            // the last pass's compilations go before the next is built
            results = [];
            var joint = together?.Invoke() is { } whole ? Slim(whole) : null;
            results = joint is null ? [.. checks.Select(check => Slim(check()))] : [joint];
            var fixes = SafeFixes(results, ours, only);
            // where errors stand in one compilation, no program in it was linted: before the run
            // ends on them, and before a dry run shows its one pass, each is asked by itself
            if (joint is { Diagnostics.HasErrors: true } && (fixes.Count == 0 || dryRun))
            {
                results = [];
                joint = null;
                results = [.. checks.Select(check => Slim(check()))];
                fixes = SafeFixes(results, ours, only);
            }
            if (only is not null && fixes.Count > 0 && pass == MigrationPasses)
                error.WriteLine($"lyric fix: stopped after {MigrationPasses} passes with changes still to make; run it again");
            if (fixes.Count == 0 || pass == (only is null ? Passes : MigrationPasses) || refused) break;
            // a long run says where it stands
            if (only is not null && !dryRun && events is null)
            {
                var changes = fixes.Sum(f => f.Value.Count);
                error.WriteLine($"       Pass {pass + 1}: {changes} {(changes == 1 ? "change" : "changes")} in {fixes.Count} {(fixes.Count == 1 ? "file" : "files")}");
            }
            var wrote = false;
            foreach (var (path, list) in fixes.OrderBy(f => f.Key, StringComparer.Ordinal))
            {
                var before = File.ReadAllText(path);
                var after = SourceEdits.Apply(before, list.Select(f => f.Fix));
                var shown = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (NewSyntaxError(path, before, after) is { } unparsed)
                {
                    // what writes files by itself leaves no file broken
                    error.WriteLine($"lyric fix: {shown} is left as it was: its changes would not parse ({unparsed}); no further pass runs");
                    refused = true;
                    continue;
                }
                if (dryRun)
                {
                    Diff(output, shown, before, after);
                    continue;
                }
                File.WriteAllText(path, after);
                wrote |= after != before;
                current[path] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(after)));
                changed[shown] = changed.GetValueOrDefault(shown) + list.Count;
                foreach (var (fix, code, line, column) in list)
                    events?.Fixed(shown, line, column, code, fix.Text);
            }
            if (dryRun) break;
            if (wrote && seen.Add(string.Join('\n', current.Select(file => file.Key + " " + file.Value)))) continue;
            // nothing new: saying it and ending is all that is left, after reading what stands
            error.WriteLine($"lyric fix: pass {pass + 1} leaves the sources as an earlier one did, its changes undo each other; no further pass runs");
            refused = true;
        }
        if (events is null)
            foreach (var (shown, count) in changed.OrderBy(c => c.Key, StringComparer.Ordinal))
                error.WriteLine($"       Fixed {shown} ({count} {(count == 1 ? "change" : "changes")})");
        // what stays, said once for a finding two programs share
        var clean = true;
        var said = new HashSet<(string, int, string)>();
        foreach (var result in results)
        {
            var left = result.Diagnostics.Diagnostics
                .Where(d => !d.Span.File.IsValid || said.Add((result.Sources.GetPath(d.Span.File), d.Span.Start, d.Code))).ToList();
            result.Diagnostics.Suppress(d => !left.Contains(d));
            clean &= result.Ok;
        }
        // what a migration leaves alone, said once: it is for a run of its own
        if (only is not null && events is null && SafeFixes(results, ours, null).Sum(f => f.Value.Count(item => !only(item.Code, item.Fix))) is > 0 and var others)
            error.WriteLine($"       {others} other {(others == 1 ? "finding has" : "findings have")} a safe change: 'lyric fix' makes {(others == 1 ? "it" : "them")}");
        // one command, one count of what is over the limit
        DiagnosticEngine.WithOneCount(error, () =>
        {
            foreach (var result in results) result.Render(error);
        });
        return clean && !refused ? 0 : 1;
    }

    /// <summary>What a run holds of a compilation: its findings and the sources they are in,
    /// nothing of the program. A package's programs, each with its own, are held at once.</summary>
    private static CompileResult Slim(CompileResult result) =>
        result with { Model = null, Expanded = null, ComptimeValues = null, Inactive = null };

    /// <summary>A code the parser reports more often for <paramref name="after"/> than for
    /// <paramref name="before"/>, or null.</summary>
    private static string? NewSyntaxError(string path, string before, string after)
    {
        var had = SyntaxErrors(path, before).CountBy(code => code).ToDictionary(c => c.Key, c => c.Value);
        return SyntaxErrors(path, after).CountBy(code => code)
            .FirstOrDefault(c => c.Value > had.GetValueOrDefault(c.Key)).Key;
    }

    private static List<string> SyntaxErrors(string path, string text)
    {
        var sources = new SourceManager();
        var found = new DiagnosticEngine(sources);
        ParsedModule.Parse(sources, sources.AddVirtual(path, text), found);
        return [.. found.Diagnostics.Where(d => d.Severity == Severity.Error).Select(d => d.Code)];
    }

    /// <summary>The changes one pass makes: by file, those that do not overlap one before them.
    /// A change asked twice — by two programs, by two names of one import — is made once: each
    /// compilation numbers its files itself, so within one file a change is its place and its
    /// text.</summary>
    private static Dictionary<string, List<(Replacement Fix, string Code, int Line, int Column)>> SafeFixes(
        List<CompileResult> results, Func<string, bool> ours, Func<string, Replacement, bool>? only)
    {
        var byPath = new Dictionary<string, List<(Replacement Fix, string Code, int Line, int Column)>>(StringComparer.Ordinal);
        foreach (var result in results)
            foreach (var diagnostic in result.Diagnostics.Diagnostics)
                foreach (var note in diagnostic.Notes ?? [])
                {
                    if (note.Fix is not { } fix || !fix.Span.File.IsValid
                        || !(only?.Invoke(diagnostic.Code, fix) ?? fix.Applicability == Applicability.Safe)) continue;
                    if (result.Sources.OriginOf(fix.Span.File) is not null) continue;
                    var path = Path.GetFullPath(result.Sources.GetPath(fix.Span.File));
                    if (!ours(path)) continue;
                    var at = result.Sources.LocateStart(fix.Span);
                    if (!byPath.TryGetValue(path, out var list)) byPath[path] = list = [];
                    list.Add((fix, diagnostic.Code, at.Line, at.Column));
                }
        foreach (var (path, list) in byPath.ToList())
        {
            var kept = new List<(Replacement Fix, string Code, int Line, int Column)>();
            var reached = -1;
            var taken = new HashSet<(int, int, string)>();
            foreach (var item in list.OrderBy(f => f.Fix.Span.Start).ThenBy(f => f.Fix.Span.End))
            {
                if (!taken.Add((item.Fix.Span.Start, item.Fix.Span.End, item.Fix.Text))) continue;
                if (item.Fix.Span.Start < reached) continue;
                kept.Add(item);
                reached = Math.Max(reached, item.Fix.Span.End);
            }
            byPath[path] = kept;
        }
        return byPath;
    }

    /// <summary>The change to one file as a unified diff, three lines around each change. The lines
    /// between the first and the last change are matched as a longest common subsequence; past a
    /// size where that table would not fit, they are one change.</summary>
    public static void Diff(TextWriter output, string shown, string before, string after)
    {
        var script = LineDiff.Script(before.Split('\n'), after.Split('\n'));

        var text = new StringBuilder();
        text.Append($"--- a/{shown}\n+++ b/{shown}\n");
        var k = 0;
        while (k < script.Count)
        {
            if (script[k].Op == ' ') { k++; continue; }
            // a hunk: three kept lines before the change, three after the last change that follows
            // within six kept lines of the one before
            var start = Math.Max(0, k - 3);
            var end = k;
            while (true)
            {
                while (end < script.Count && script[end].Op != ' ') end++;
                var next = end;
                while (next < script.Count && script[next].Op == ' ') next++;
                if (next < script.Count && next - end <= 6) { end = next; continue; }
                end = Math.Min(script.Count, end + 3);
                break;
            }
            var hunk = script.GetRange(start, end - start);
            var oldCount = hunk.Count(l => l.Op != '+');
            var newCount = hunk.Count(l => l.Op != '-');
            text.Append($"@@ -{hunk[0].A + 1},{oldCount} +{hunk[0].B + 1},{newCount} @@\n");
            foreach (var line in hunk) text.Append(line.Op).Append(line.Text).Append('\n');
            k = end;
        }
        output.Write(text.ToString());
    }
}
