using System.Text.RegularExpressions;
using Lyric5.Toolchain;
using static Lyric5.Tests.PackageFixture;
using static Lyric5.Tests.ToolchainFixture;

namespace Lyric5.Tests;

/// <summary>
/// The status lines of a build on the standard error (spec 14 §1.1): each step that does work says
/// one line as it starts, what is up to date says nothing, a build that succeeds ends with
/// <c>Finished</c> and what it made; <c>-q</c> and <c>--json</c> say none. A build said nothing but its findings, so
/// a long one — a vendored C library — looked hung.
///
/// <para>Through <c>Main</c>, so in the console collection; the standard error is no terminal here,
/// so the count of the units is never drawn.</para>
/// </summary>
[Collection("console")]
public partial class BuildStatusTests
{
    private const string Main = "fn main(): void {\n}\n";

    private static string Native() => Package(
        ("lyric.toml", AppManifest + "\n[native]\nsources = [\"native/twice.c\"]\n"),
        ("native/twice.c", "long twice(long x) { return 2 * x; }\n"),
        ("src/main.lyr", Main));

    /// <summary>The status lines of a command, in their order: what <see cref="Status"/> matches —
    /// with '/' between a path's parts and '\n' after a line, as Windows does not.</summary>
    private static string[] Lines(string error) =>
        [.. error.Replace("\r\n", "\n").Replace('\\', '/').Split('\n').Where(line => Status().IsMatch(line))];

    [GeneratedRegex(@"^ *(Compiling|Checking|Linking|Archiving|Running|Binding|Fetching|Updating|Finished) ")]
    private static partial Regex Status();

    [GeneratedRegex(@"^    Finished debug \[opt 0, debug info, checked\] in \d+\.\d\ds$")]
    private static partial Regex Finished();

    [Fact]
    public void A_build_says_its_steps_and_one_up_to_date_that_it_finished()
    {
        var dir = Native();
        var (exit, _, error) = RunRaw("build", "-C", dir, "--color", "never");
        Assert.True(exit == 0, error);
        var lines = Lines(error).Where(l => !l.Contains("the runtime")).ToArray(); // the runtime's is the user cache's
        Assert.Equal("   Compiling app v0.1.0 (src/main.lyr)", lines[0]);
        Assert.Matches(@"^   Compiling \d+ of \d+ C units of app$", lines[1]);
        Assert.StartsWith("     Linking app (out", lines[2]);
        Assert.Matches(Finished(), lines[3]);
        Assert.Equal(4, lines.Length);

        var (again, _, said) = RunRaw("build", "-C", dir, "--color", "never");
        Assert.Equal(0, again);
        Assert.Matches(Finished(), Assert.Single(Lines(said)));
    }

    /// <summary>The whole of a log's lines: the front end's phases, what the build made with its
    /// size, the warnings and the cache, and the times together — a log's lines carry none.</summary>
    [Fact]
    public void A_log_says_the_phases_the_result_and_the_times()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", "fn main(): void {\n    let unused = 1;\n}\n"));
        var (exit, _, error) = RunRaw("build", "-C", dir, "--color", "never");
        Assert.True(exit == 0, error);
        var text = error.Replace("\r\n", "\n").Replace('\\', '/');
        Assert.Contains("     Parsing the program\n", text);
        Assert.Matches(@"(?m)^   Analyzing \d+ modules$", text);
        Assert.Contains("    Lowering the program\n", text);
        Assert.Contains("    Emitting the C\n", text);
        Assert.Matches(@"(?m)^    Produced out/debug/[^ ]+/app(\.exe)? \(\d+(\.\d)? [KM]?B\)$", text);
        Assert.Matches(@"(?m)^     Summary \d+ warnings?$", text);
        Assert.Matches(@"(?m)^     Timings parsing \d+\.\d\ds, analyzing \d+\.\d\ds, .*lowering \d+\.\d\ds, emitting \d+\.\d\ds, .*linking \d+\.\d\ds$", text);

        // up to date: no step, so no times; the warnings said again and the units from the cache
        var (again, _, said) = RunRaw("build", "-C", dir, "--color", "never");
        Assert.Equal(0, again);
        Assert.Matches(@"(?m)^     Summary \d+ warnings?; \d+ of \d+ C units from the cache\r?$", said);
        Assert.DoesNotContain("Timings", said);
    }

    /// <summary><c>check</c> makes nothing, so it says nothing made.</summary>
    [Fact]
    public void Check_says_no_result()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", Main));
        var (exit, _, error) = RunRaw("check", "-C", dir, "--color", "never");
        Assert.True(exit == 0, error);
        Assert.Contains("Analyzing", error);
        Assert.DoesNotContain("Produced", error);
    }

    /// <summary><c>-v</c> names the packages and each C unit with its time.</summary>
    [Fact]
    public void Verbose_says_the_packages_and_each_unit()
    {
        var dir = Native();
        var (exit, _, error) = RunRaw("build", "-C", dir, "-v", "--color", "never");
        Assert.True(exit == 0, error);
        Assert.Matches(@"(?m)^     Package std v", error);
        Assert.Matches(@"(?m)^    Compiled twice\.c \(twice\.c\) \d+\.\d\ds\r?$", error);
    }

    /// <summary>What is quiet stays quiet: none of the new lines under <c>-q</c>.</summary>
    [Fact]
    public void Quiet_says_no_phase_and_no_result()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", Main));
        var (exit, _, error) = RunRaw("build", "-C", dir, "-q", "--color", "never");
        Assert.True(exit == 0, error);
        Assert.Empty(Lines(error));
        Assert.DoesNotContain("Produced", error);
        Assert.DoesNotContain("Timings", error);
    }

    /// <summary>On a terminal a timed step stays one line: drawn as it starts, its count over it,
    /// its time at its end; another line closes it. The driver sees no terminal in a test, so the
    /// class is driven by hand.</summary>
    [Fact]
    public void On_a_terminal_a_step_is_one_line_with_its_time()
    {
        var output = new StringWriter { NewLine = "\n" };
        BuildStatus.Writer = output;
        BuildStatus.Live = true;
        try
        {
            using (var step = BuildStatus.Begin("Compiling", "3 of 3 C units of app"))
            {
                BuildStatus.Count(1, 3, "app");
                BuildStatus.Done();
            }
            var open = BuildStatus.Begin("Analyzing", "2 modules");
            BuildStatus.Say("Finished", "debug");
            open.Dispose();
            BuildStatus.Summary();
        }
        finally { BuildStatus.Reset(); }
        const string Erase = "\u001b\\[K";
        Assert.Matches("^   Compiling 3 of 3 C units of app"
            + $"\\r   Compiling \\[1/3\\] app{Erase}"
            + $"\\r   Compiling 3 of 3 C units of app \\d+\\.\\d\\ds{Erase}\\n"
            + $"   Analyzing 2 modules\\r   Analyzing 2 modules{Erase}\\n"
            + "    Finished debug\\n$", output.ToString());
    }

    [Theory]
    [InlineData(512, "512 B")]
    [InlineData(2048, "2.0 KB")]
    [InlineData(1258291, "1.2 MB")]
    public void A_size_reads_as_a_reader_takes_it(long bytes, string said) => Assert.Equal(said, BuildStatus.Size(bytes));

    /// <summary>A changed C file compiles that unit alone: the front end's C is up to date, and
    /// says nothing.</summary>
    [Fact]
    public void A_changed_unit_is_the_only_one_compiled()
    {
        var dir = Native();
        Assert.Equal(0, RunRaw("build", "-C", dir).Exit);
        File.WriteAllText(Path.Combine(dir, "native", "twice.c"), "long twice(long x) { return x + x; }\n");
        var (exit, _, error) = RunRaw("build", "-C", dir, "--color", "never");
        Assert.True(exit == 0, error);
        var lines = Lines(error);
        Assert.Matches(@"^   Compiling 1 of \d+ C units of app$", lines[0]);
        Assert.StartsWith("     Linking app (out", lines[1]);
        Assert.Matches(Finished(), lines[2]);
        Assert.Equal(3, lines.Length);
    }

    [Fact]
    public void Check_says_what_it_checks()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", Main));
        var (exit, _, error) = RunRaw("check", "-C", dir, "--color", "never");
        Assert.True(exit == 0, error);
        var lines = Lines(error);
        Assert.Equal("    Checking app v0.1.0 (src/main.lyr)", lines[0]);
        Assert.Matches(Finished(), lines[1]);
        Assert.Equal(2, lines.Length);
    }

    /// <summary><c>run</c> says the binary it runs, after the build's last line.</summary>
    [Fact]
    public void Run_says_the_binary_after_the_build()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", Main));
        var (exit, _, error) = RunRaw("run", "-C", dir, "--color", "never");
        Assert.True(exit == 0, error);
        var lines = Lines(error);
        Assert.Matches(Finished(), lines[^2]);
        Assert.StartsWith("     Running out", lines[^1]);
    }

    /// <summary>A build that fails says its findings, and no <c>Finished</c>.</summary>
    [Fact]
    public void A_failed_build_does_not_finish()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", "fn main(): void {\n    let x: int = \"no\";\n}\n"));
        var (exit, _, error) = RunRaw("build", "-C", dir, "--color", "never");
        Assert.Equal(1, exit);
        Assert.Equal(["   Compiling app v0.1.0 (src/main.lyr)"], Lines(error));
        Assert.Contains("error[LYR-SEM", error);
    }

    [Theory]
    [InlineData("-q")]
    [InlineData("--quiet")]
    [InlineData("--json")]
    public void Quiet_and_json_say_no_status(string option)
    {
        var dir = Native();
        var (exit, _, error) = RunRaw("build", "-C", dir, option);
        Assert.True(exit == 0, error);
        Assert.Equal("", error);
    }

    /// <summary>In colour the word is green and bold, as the diagnostics' colours are asked for.</summary>
    [Fact]
    public void The_word_is_drawn_in_colour_where_colour_is_asked_for()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", Main));
        var (exit, _, error) = RunRaw("check", "-C", dir, "--color", "always");
        Assert.True(exit == 0, error);
        Assert.Contains("\u001b[1;32m    Checking\u001b[0m app v0.1.0", error);
    }

    [Fact]
    public void Toolchain_line_is_shown_in_normal_and_verbose_builds_and_finished_names_profile_details()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", Main));
        var expectedToolchain = $"   Toolchain {Program.DisplayVersion()} ({Target.Host.Triple})";

        var (normalExit, _, normalErr) = RunRaw("build", "-C", dir, "--color", "never");
        Assert.True(normalExit == 0, normalErr);
        Assert.Equal(1, normalErr.Replace("\r\n", "\n").Split('\n').Count(l => l.StartsWith(expectedToolchain, StringComparison.Ordinal)));
        // the C compiler and where the choice of it came from, on the same line
        Assert.Matches(@"(?m)^   Toolchain .+ \(" + Regex.Escape(Target.Host.Triple) + @"\), (zig|clang|gcc) \S+ \((installed zig|PATH|LYRIC_CC|--cc)\)$", normalErr);
        Assert.Matches(@"^    Finished debug \[opt 0, debug info, checked\] in \d+\.\d\ds$",
            normalErr.Replace("\r\n", "\n").Split('\n').First(l => l.Contains("Finished ", StringComparison.Ordinal)));

        var (verboseExit, _, verboseErr) = RunRaw("build", "-C", dir, "-v", "--color", "never",
            "--profile", "release", "--no-overflow-checks", "--lto");
        Assert.True(verboseExit == 0, verboseErr);
        // under -v a line each: toolchain, compiler with its path and origin, target, profile
        var verboseLines = verboseErr.Replace("\r\n", "\n").Split('\n');
        Assert.Contains($"   Toolchain {Program.DisplayVersion()}", verboseLines);
        Assert.Matches(@"(?m)^    Compiler (zig|clang|gcc) \S+ \(.+\), from (installed zig|PATH|LYRIC_CC|--cc)$", verboseErr);
        Assert.Contains($"      Target {Target.Host.Triple} (host)", verboseLines);
        Assert.Contains(verboseLines, l => l.StartsWith("     Profile release [opt 2", StringComparison.Ordinal));
        Assert.Matches(@"^    Finished release \[opt 2, debug info, wrapping, lto\] in \d+\.\d\ds$",
            verboseErr.Replace("\r\n", "\n").Split('\n').First(l => l.Contains("Finished ", StringComparison.Ordinal)));
    }

    [Fact]
    public void The_header_says_why_a_setting_chose_the_toolchain()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", Main));
        using var _ = Variable("LYRIC_TOOLCHAIN_BECAUSE", "--toolchain 5.1.0");
        var (exit, _, error) = RunRaw("check", "-C", dir, "--color", "never");
        Assert.True(exit == 0, error);
        Assert.Contains($"   Toolchain {Program.DisplayVersion()} ({Target.Host.Triple}), chosen by --toolchain 5.1.0\n", error.Replace("\r\n", "\n"));
    }

    [Fact]
    public void The_reason_is_for_the_header_alone_and_not_inherited_by_what_the_command_starts_or_hands_on_to()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", Main));
        using var _ = Variable("LYRIC_TOOLCHAIN_BECAUSE", "--toolchain 5.1.0");
        Assert.Equal(0, RunRaw("check", "-C", dir).Exit);
        // a program `run` or `test` starts, or a build script, would inherit the process's variables
        Assert.Null(Environment.GetEnvironmentVariable("LYRIC_TOOLCHAIN_BECAUSE"));

        // a hand-on without a reason of its own does not pass on the one it was given
        var child = new Dictionary<string, string?> { ["LYRIC_TOOLCHAIN_BECAUSE"] = "stale", ["PATH"] = "x" };
        Program.SetHandOnVariables(child, "5.1.1", null);
        Assert.DoesNotContain("LYRIC_TOOLCHAIN_BECAUSE", child.Keys);
        Assert.Equal("5.1.1", child["LYRIC_TOOLCHAIN_FROM"]);
        Program.SetHandOnVariables(child, "5.1.1", "lyric.toml");
        Assert.Equal("lyric.toml", child["LYRIC_TOOLCHAIN_BECAUSE"]);
    }

    [Fact]
    public void No_cache_compiles_the_programs_units_again_and_j_limits_and_checks_its_number()
    {
        var dir = Native();
        Assert.Equal(0, RunRaw("build", "-C", dir).Exit);
        // a second build takes every unit from the cache and says so
        var (_, _, warm) = RunRaw("build", "-C", dir, "--color", "never");
        Assert.DoesNotContain("C units of", warm);
        Assert.Matches(@"(\d+) of \1 C units from the cache", warm);

        var (exit, _, fresh) = RunRaw("build", "-C", dir, "--color", "never", "--no-cache", "-j", "2");
        Assert.True(exit == 0, fresh);
        Assert.Matches(@"Compiling (\d+) of \1 C units? of app", fresh);
        Assert.DoesNotContain("from the cache", fresh);
        Assert.Equal(0, RunRaw("build", "-C", dir, "-j4", "--no-cache").Exit);
        Assert.Equal(0, RunRaw("build", "-C", dir, "--jobs=1").Exit);

        foreach (var bad in new[] { "0", "-1", "x", "" })
        {
            var (refused, _, error) = RunRaw("build", "-C", dir, "-j", bad);
            Assert.Equal(2, refused);
            Assert.Contains($"'-j' takes the number of C units to compile at once, 1 or more, not '{bad}'", error);
        }
    }

    [Fact]
    public void Test_says_toolchain_finished_and_running()
    {
        var dir = Package(
            ("lyric.toml", AppManifest),
            ("src/main.lyr", "@Test\nfn ok(): void {\n}\n"));
        var (exit, output, error) = RunRaw("test", "-C", dir, "--color", "never");
        Assert.True(exit == 0, output + error);
        var lines = Lines(error);
        Assert.Matches(Finished(), lines[^2]);
        Assert.StartsWith("     Running out", lines[^1]);
    }
}
