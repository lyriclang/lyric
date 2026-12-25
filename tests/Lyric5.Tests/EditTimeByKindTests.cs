using Lyric.Compiler;
using Lyric.Resolver;
using Lyric.Sema;
using Lyric5.Build;
using Lyric5.Compiler;
using Xunit.Abstractions;

namespace Lyric5.Tests;

/// <summary>Measuring only: the stages of an edit taken in place, by kind of edit.</summary>
public class EditTimeByKindTests(ITestOutputHelper output)
{
    [Fact]
    public void Time_by_kind()
    {
        var package = Environment.GetEnvironmentVariable("LYRIC_TIME_PACKAGE");
        if (package is null) return;
        var project = PackageProofTests.OpenForTests(package);
        var file0 = Environment.GetEnvironmentVariable("LYRIC_TIME_FILE");
        var options = Lyric5.Build.Pipeline.CheckOptions(project) with
        {
            CheckAgain = (comp, binding, de, types) =>
            {
                var m = comp.Modules.Where(x => !comp.IsCached(x) && !x.FullName.StartsWith("std.", StringComparison.Ordinal)
                    && (file0 is null || comp.Sources.GetPath(comp.AstOf(x).Span.File).Replace('\\', '/').EndsWith(file0, StringComparison.Ordinal)))
                    .OrderByDescending(x => comp.Sources.GetText(comp.AstOf(x).Span.File).Length).First();
                var file = comp.AstOf(m).Span.File;
                var original = comp.Sources.GetText(file);
                var current = new List<string>();
                IncrementalCheck.Profile = s => current.Add(s);
                (string, string)[] edits =
                [
                    ("warm-up comment", original + "\n// warm\n"),
                    ("comment", original + "\n// typed\n"),
                    ("new function", original + "\nfn zzNew(): int { return 1; }\n"),
                    ("body", original + "\nfn zzNew(): int { return 2; }\n"),
                    ("new struct", original + "\nstruct ZzBox { a: int, }\n"),
                    ("changed field", original + "\nstruct ZzBox { a: int, b: int, }\n"),
                    ("back", original),
                ];
                foreach (var (name, text) in edits)
                {
                    current.Clear();
                    var t = System.Diagnostics.Stopwatch.StartNew();
                    var done = IncrementalCheck.Apply(comp, binding, de, types, m, text, "time");
                    output.WriteLine($"{name}: {t.ElapsedMilliseconds} ms ({done.Fallback ?? "in place"}); {string.Join(" ", current)}");
                    types = done.Types;
                }
                return types;
            },
        };
        _ = SourceCompiler.Lower(ScriptSource.FromDisk(project.Source, project.Module), options);
    }
}
