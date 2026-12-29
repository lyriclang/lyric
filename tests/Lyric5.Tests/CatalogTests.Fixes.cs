using Lyric.Core;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

public partial class CatalogTests
{
    /// <summary><c>lyric fix</c> on every program of the catalogue: where it changes something, less
    /// is reported afterwards and nothing that was not reported before. A warning may appear where
    /// an error was: a program that does not compile is not looked through for warnings.</summary>
    [Fact]
    public void Every_safe_change_of_the_catalogs_programs_leaves_less_and_nothing_new()
    {
        var failures = new List<string>();
        var changed = 0;
        foreach (var entry in DiagnosticCatalog.Entries.Values)
        {
            if ((entry.Wrong ?? (entry.Severity != "panic" ? entry.Program : null)) is not { } program) continue;
            var root = Materialize(program);
            var (_, _, said) = RunRaw("fix", "-C", root, "--color", "never");
            if (!said.Contains("Fixed ", StringComparison.Ordinal)) continue;
            changed++;
            var before = Reported(program);
            var broken = before.Any(d => d.Severity == "error");
            var left = before.Select(d => d.Code).ToList();
            var (_, _, error) = RunRaw("build", "-C", root, "--emit", "ir", "--color", "never", "--max-errors", "0");
            var added = Head().Matches(error)
                .Where(m => !left.Remove(m.Groups[2].Value) && (!broken || m.Groups[1].Value == "error"))
                .Select(m => m.Groups[2].Value).ToList();
            if (added.Count > 0 || left.Count == 0)
                failures.Add($"{entry.Code}: new {string.Join(", ", added)}; gone {string.Join(", ", left)}\n{error}");
        }
        Assert.True(failures.Count == 0, string.Join("\n\n", failures));
        Assert.True(changed >= 10, $"only {changed} programs of the catalogue carry a safe change");
    }
}
