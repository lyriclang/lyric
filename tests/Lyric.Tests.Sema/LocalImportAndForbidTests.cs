using Lyric.Compiler;
using Lyric.Core;
using Xunit;

namespace Lyric.Tests.Sema;

public class LocalImportAndForbidTests
{
    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    private static CompileResult CheckProject(params (string ModuleName, string Path, string Source)[] files)
    {
        var sources = files.Select(f => ScriptSource.FromBuffer(
            Path.Combine(RepoRoot(), f.Path), f.Source, f.ModuleName)).ToArray();
        var options = new CompilerOptions
        {
            StdlibRoot = Path.Combine(RepoRoot(), "stdlib5"),
            Lower = false,
        };
        return SourceCompiler.CheckProject(sources, options);
    }

    [Fact]
    public void Local_import_is_lexically_scoped_and_does_not_leak_outside_block()
    {
        var result = CheckProject(
            ("app.helpers", "helpers.lyr", "pub fn magic(): int { return 42; }\n"),
            ("app.main", "main.lyr", """
                fn ok(): int {
                    if (true) {
                        import self.helpers { magic };
                        return magic();
                    }
                    return 0;
                }

                fn leaked(): int {
                    {
                        import self.helpers { magic };
                        let _ = magic();
                    }
                    return magic();
                }
                """));

        Assert.Contains(result.Diagnostics.Diagnostics, d => d.Code == "LYR-SEM0002" && d.Message.Contains("'magic'"));
        Assert.DoesNotContain(result.Diagnostics.Diagnostics, d => d.Code == "LYR-SEM0072");
    }

    [Fact]
    public void Local_import_is_ordered_within_block_and_cannot_be_used_before_it()
    {
        var result = CheckProject(
            ("app.helpers", "helpers.lyr", "pub fn magic(): int { return 42; }\n"),
            ("app.main", "main.lyr", """
                fn main(): int {
                    let before = magic();
                    import self.helpers { magic };
                    return before + magic();
                }
                """));

        Assert.Contains(result.Diagnostics.Diagnostics, d => d.Code == "LYR-SEM0002" && d.Message.Contains("'magic'"));
    }

    [Fact]
    public void Local_import_extend_methods_stay_scoped_to_their_lexical_block()
    {
        var ok = CheckProject(
            ("app.ext", "ext.lyr", "extend int {\n    pub fn doubled(): int { return this * 2; }\n}\n"),
            ("app.facade", "facade.lyr", "pub import self.ext;\n"),
            ("app.main", "main.lyr", """
                fn main(): int {
                    let a = if (true) {
                        import self.facade;
                        21.doubled()
                    } else {
                        0
                    };
                    return a;
                }
                """));
        Assert.False(ok.Diagnostics.HasErrors, string.Join("\n", ok.Diagnostics.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var leaked = CheckProject(
            ("app.ext", "ext.lyr", "extend int {\n    pub fn doubled(): int { return this * 2; }\n}\n"),
            ("app.main", "main.lyr", """
                fn main(): int {
                    {
                        import self.ext;
                        let _ = 21.doubled();
                    }
                    {
                        return 21.doubled();
                    }
                }
                """));
        Assert.Contains(leaked.Diagnostics.Diagnostics, d => d.Code == "LYR-SEM0012" && d.Message.Contains("'doubled'"));
    }

    [Fact]
    public void Unused_local_import_warns_per_block_without_false_positive_from_sibling_block()
    {
        var result = CheckProject(
            ("app.helpers", "helpers.lyr", "pub fn magic(): int { return 42; }\n"),
            ("app.main", "main.lyr", """
                fn main(): int {
                    var sum = 0;
                    {
                        import self.helpers { magic };
                        sum += magic();
                    }
                    {
                        import self.helpers { magic };
                    }
                    return sum;
                }
                """));

        Assert.False(result.Diagnostics.HasErrors);
        var unused = Assert.Single(result.Diagnostics.Diagnostics, d => d.Code == "LYR-SEM0072");
        Assert.Contains("import 'magic' is never used", unused.Message);
        Assert.Contains(unused.Notes ?? [], n => n.Fix is { Applicability: Applicability.Safe });
    }

    [Fact]
    public void ForbidImport_denies_top_level_and_unannotated_local_imports_and_respects_allow()
    {
        var topDenied = CheckProject(
            ("app.secret", "secret.lyr", "pub fn key(): string { return \"k\"; }\n"),
            ("app.main", "main.lyr", """
                @ForbidImport("std.fs")
                @ForbidImport("app.secret")
                module;

                import std.fs { exists };
                import self.secret { key };

                fn main(): void {
                    let _ = exists(".");
                    let _ = key();
                }
                """));
        Assert.Equal(2, topDenied.Diagnostics.Diagnostics.Count(d => d.Code == "LYR-SEM0239" && d.Severity == Severity.Error));
        Assert.DoesNotContain(topDenied.Diagnostics.Diagnostics, d => d.Code == "LYR-SEM0068");

        var localOverride = CheckProject(
            ("app.secret", "secret.lyr", "pub fn key(): string { return \"k\"; }\n"),
            ("app.main", "main.lyr", """
                @ForbidImport("std.fs")
                @ForbidImport("app.secret.*")
                module;

                import std.io { println };

                @Allow("forbidden-import")
                fn allowed(): void {
                    import std.fs { exists };
                    println(f"{exists(".")}");
                }

                fn denied(): void {
                    import std.fs { exists };
                    println(f"{exists(".")}");
                }

                fn main(): void {
                    allowed();
                    denied();
                }
                """));
        var err = Assert.Single(localOverride.Diagnostics.Diagnostics, d => d.Code == "LYR-SEM0239");
        Assert.Equal(Severity.Error, err.Severity);
        Assert.DoesNotContain(localOverride.Diagnostics.Diagnostics, d => d.Code == "LYR-SEM0180");
    }
}
