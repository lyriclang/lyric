using Lyric.Compiler;
using Lyric.Core;

namespace Lyric.Tests.Ir;

/// <summary>A check that finds an error says the warnings a successful one says and no others: a
/// dependency's stay its own, and an '@Allow' still takes its warning back.</summary>
public sealed class RefusedCheckWarningTests
{
    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    private static CompilerOptions Options() =>
        new() { StdlibRoot = Path.Combine(RepoRoot(), "stdlib5"), RootPackage = "app" };

    private static IReadOnlyList<Diagnostic> Project(params (string Module, string Source)[] roots) =>
        SourceCompiler.CheckProject(
                [.. roots.Select(r => ScriptSource.FromBuffer(Path.Combine(RepoRoot(), r.Module + ".lyr"), r.Source, r.Module))],
                Options())
            .Diagnostics.Diagnostics;

    [Fact]
    public void A_dependencys_warnings_stay_unsaid_beside_an_error()
    {
        var diagnostics = Project(
            ("dep.lib", "pub fn spare(): int { let unused = 1; return 2; }\n"),
            ("app", "fn main(): void { let _ = missing(); }\n"));

        Assert.Contains(diagnostics, d => d.Code == "LYR-SEM0002");
        Assert.DoesNotContain(diagnostics, d => d.Severity == Severity.Warning);
    }

    [Fact]
    public void An_allowed_warning_stays_unsaid_beside_an_error()
    {
        const string source = """
            @Allow("unused-variable")
            fn quiet(): int { let spare = 1; return 2; }

            fn main(): void { let _ = missing() + quiet(); }
            """;

        foreach (var diagnostics in new[]
                 {
                     Project(("app", source)),
                     SourceCompiler.Check(ScriptSource.FromBuffer(Path.Combine(RepoRoot(), "app.lyr"), source, "app"), Options())
                         .Diagnostics.Diagnostics,
                 })
        {
            Assert.Contains(diagnostics, d => d.Code == "LYR-SEM0002");
            Assert.DoesNotContain(diagnostics, d => d.Code == "LYR-SEM0071");
        }
    }
}
