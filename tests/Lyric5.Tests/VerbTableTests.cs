using System.Text.Json;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// The verbs as one table (spec 14 §5): what <c>help</c> prints, what each verb is read by, what the
/// spec's table is printed from — and <c>check</c> and <c>env</c>, the verbs it brought (§1.1, §6), and
/// the warnings an up-to-date build says again (§1.2).
/// </summary>
[Collection("console")]
public class VerbTableTests
{
    private const string Warns = "fn main(): void {\n    let unused = 1;\n}\n";

    public static TheoryData<string> Verbs() => [.. new[]
    {
        "build", "run", "check", "expand", "test", "bench", "fix", "fmt", "doc", "api", "env", "update", "add", "remove", "clean",
        "metadata", "explain", "new", "init", "completions", "version", "help", "lsp", "dap",
    }];

    [Theory]
    [MemberData(nameof(Verbs))]
    public void Every_verb_is_in_the_help_and_refuses_an_option_it_does_not_have(string verb)
    {
        var (_, usage, _) = RunRaw("help");
        Assert.Contains($"\n  {verb} ", usage);
        var (exit, _, error) = RunRaw(verb, "--no-such-option");
        Assert.Equal(2, exit);
        Assert.Contains($"unknown option '--no-such-option' for '{verb}'", error);
    }

    [Fact]
    public void A_verbs_help_lists_its_options_and_the_table_prints_as_the_spec_has_it()
    {
        var (exit, help, _) = RunRaw("build", "--help");
        Assert.Equal(0, exit);
        Assert.StartsWith("usage: lyric build [<file.lyr>] [options]\n", help);
        foreach (var option in new[] { "--profile <name>", "--[no-]lto", "--emit <ir|c>", "-C <dir>", "--locked" })
            Assert.Contains(option, help);
        Assert.Equal(help, RunRaw("help", "build").Out);

        var (_, table, _) = RunRaw("help", "--markdown");
        Assert.StartsWith("| verb | words | options | lints | `--json` |\n|---|---|---|---|---|\n", table);
        Assert.Contains("| `check` | `[<file.lyr>]` |", table);
        Assert.Contains("| `test` | — | `--profile <name>`", table);
    }

    /// <summary><c>lsp --version</c>: what an editor checks before it starts the server — the
    /// toolchain's version, which the server's <c>initialize</c> answer gives as well.</summary>
    [Fact]
    public void Lsp_says_the_toolchains_version()
    {
        var (exit, output, _) = RunRaw("lsp", "--version");
        Assert.Equal(0, exit);
        var version = RunRaw("--version").Out.Split('\n')[0]["lyric ".Length..].Trim();
        Assert.Equal($"lyric lsp {version}\n", output.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void A_flag_of_a_field_takes_no_value_and_a_value_option_needs_one()
    {
        var root = Package(("lyric.toml", AppManifest), ("src/main.lyr", Warns));
        Assert.Contains("'--lto' takes no value", RunRaw("build", "-C", root, "--lto=yes").Err);
        Assert.Contains("'--profile' needs a value", RunRaw("build", "-C", root, "--profile").Err);
    }

    [Fact]
    public void Check_and_expand_do_not_take_the_options_of_the_C_stage()
    {
        var root = Package(("lyric.toml", AppManifest), ("src/main.lyr", "fn main(): void {}\n"));
        foreach (var (verb, option) in new[] { "check", "expand" }.SelectMany(v => new[] { "-j", "--no-cache" }.Select(o => (v, o))))
        {
            var (exit, _, error) = RunRaw(verb, "-C", root, option, "2");
            Assert.Equal(2, exit);
            Assert.Contains($"'{option}'", error);
        }
        Assert.DoesNotContain("--no-cache", RunRaw("help", "check").Out);
        Assert.Contains("--no-cache", RunRaw("help", "build").Out);
    }

    [Fact]
    public void Release_is_profile_release_and_does_not_go_with_a_profile()
    {
        var root = Package(("lyric.toml", AppManifest), ("src/main.lyr", "fn main(): void {}\n"));
        var (exit, env, error) = RunRaw("env", "-C", root, "--release");
        Assert.True(exit == 0, error);
        Assert.Matches(@"profile +release +\(command line\)", env);
        Assert.Matches(@"profile +debug ", RunRaw("env", "-C", root).Out);

        var (both, _, refused) = RunRaw("env", "-C", root, "--release", "--profile", "debug");
        Assert.Equal(2, both);
        Assert.Contains("'--release' is '--profile release', and '--profile debug' is given as well", refused);
        Assert.Contains("--release", RunRaw("help", "build").Out);
    }

    [Fact]
    public void A_bare_lyric_says_the_short_help_and_help_the_long_one()
    {
        var (exit, shortHelp, _) = RunRaw();
        Assert.Equal(0, exit);
        var lines = shortHelp.TrimEnd().Split('\n');
        Assert.True(lines.Length <= 16, $"{lines.Length} lines");
        Assert.StartsWith("lyric ", lines[0]);
        Assert.Contains("lyric help lists every verb", shortHelp);
        foreach (var verb in new[] { "new", "build", "run", "test", "check", "fmt" }) Assert.Contains($"\n  {verb} ", shortHelp);
        Assert.DoesNotContain("options of every verb", shortHelp);

        var (_, longHelp, _) = RunRaw("help");
        Assert.Contains("options of every verb", longHelp);
        Assert.True(longHelp.Split('\n').Length > 40);
        Assert.Equal(longHelp, RunRaw("--help").Out);
    }

    [Fact]
    public void Check_says_what_build_says_and_makes_nothing()
    {
        var root = Package(("lyric.toml", AppManifest), ("src/main.lyr", Warns));
        var (exit, _, error) = RunRaw("check", "-C", root, "--color", "never");
        Assert.Equal(0, exit);
        Assert.Contains("warning[LYR-SEM0071]: 'unused' is never used", error);
        Assert.False(Directory.Exists(Path.Combine(root, "out", "debug")), "check made a binary");
        Assert.Equal(1, RunRaw("check", "-C", root, "-D", "unused-variable").Exit);

        var broken = Package(("lyric.toml", AppManifest), ("src/main.lyr", "fn main(): void {\n    let x: int = \"text\";\n}\n"));
        Assert.Equal(1, RunRaw("check", "-C", broken).Exit);
    }

    [Fact]
    public void Check_checks_a_library()
    {
        var root = Package(("lyric.toml", AppManifest), ("src/lib.lyr", "pub fn twice(x: int): int {\n    return x * 2;\n}\n"));
        Assert.Equal(0, RunRaw("check", "-C", root).Exit);
    }

    [Fact]
    public void An_up_to_date_build_says_its_warnings_again()
    {
        var root = Package(("lyric.toml", AppManifest), ("src/main.lyr", Warns));
        var first = RunRaw("build", "-C", root, "--color", "never");
        var second = RunRaw("build", "-C", root, "--color", "never");
        Assert.Equal(0, second.Exit);
        Assert.Contains("warning[LYR-SEM0071]: 'unused' is never used", first.Err);
        // the findings again; the status lines say what each build did, and the second compiled nothing
        Assert.Equal(WithoutStatus(first.Err), WithoutStatus(second.Err));
        var (_, json, _) = RunRaw("build", "-C", root, "--json");
        Assert.Contains("{\"type\":\"summary\",\"version\":1,\"errors\":0,\"warnings\":1}", json);
    }

    [Fact]
    public void Env_says_each_setting_and_where_it_comes_from()
    {
        var root = Package(("lyric.toml", AppManifest + "\n[profile.release]\nlto = true\n"), ("src/main.lyr", Warns));
        var (exit, output, _) = RunRaw("env", "-C", root, "--profile", "release", "--opt", "1", "--json");
        Assert.True(exit == 0, output);
        var settings = JsonDocument.Parse(output).RootElement.GetProperty("settings").EnumerateArray()
            .ToDictionary(s => s.GetProperty("name").GetString()!, s => (s.GetProperty("value").GetString(), s.GetProperty("origin").GetString()));
        Assert.Equal(("release", "command line"), settings["profile"]);
        Assert.Equal(("1", "command line"), settings["profile.opt"]);
        Assert.Equal(("true", "lyric.toml"), settings["profile.lto"]);
        Assert.Equal("default", settings["profile.debugInfo"].Item2);
        Assert.Equal("default", settings["toolchain"].Item2);

        var (_, text, _) = RunRaw("env", "-C", root);
        Assert.Contains("profile.opt", text);
        Assert.Contains("(default)", text);
    }

    [Fact]
    public void Env_says_each_lint_s_level_and_who_set_it_and_where_zig_comes_from()
    {
        var root = Package(("lyric.toml", AppManifest + "\n[lints]\nwarn = [\"unused-label\"]\ndeny = [\"deprecated\"]\n"), ("src/main.lyr", Warns));
        var (exit, output, error) = RunRaw("env", "-C", root, "-D", "unused-import", "-A", "deprecated", "--warn-deps", "--json");
        Assert.True(exit == 0, output + error);
        var settings = JsonDocument.Parse(output).RootElement.GetProperty("settings").EnumerateArray()
            .ToDictionary(s => s.GetProperty("name").GetString()!, s => (s.GetProperty("value").GetString(), s.GetProperty("origin").GetString()));
        Assert.Equal(("deny", "command line"), settings["lint.unused-import"]);
        Assert.Equal(("allow", "command line"), settings["lint.deprecated"]);
        Assert.Equal(("warn", "lyric.toml"), settings["lint.unused-label"]);
        Assert.Equal("default", settings["lint.unreachable-code"].Item2);
        Assert.Equal(("true", "command line"), settings["lint.warnDeps"]);
        Assert.Equal(Lyric.Core.DiagnosticCatalog.Lints.Count + 1, settings.Keys.Count(k => k.StartsWith("lint.", StringComparison.Ordinal)));

        // the tests' home holds no zig: it is the PATH's, or none
        Assert.Contains(settings["zig"].Item2, new[] { "PATH", "default" });
        Assert.Contains(settings["cc"].Item2, new[] { "PATH", "LYRIC_CC", "default" });
    }

    [Fact]
    public void Env_reports_toolchain_origin_from_cli_env_pin_file_and_manifest()
    {
        var manifest = AppManifest + "toolchain = \"5.0\"\n";
        var root = Package(("lyric.toml", manifest), ("src/main.lyr", Warns));

        static string OriginOf(string json) =>
            JsonDocument.Parse(json).RootElement.GetProperty("settings").EnumerateArray()
                .First(s => s.GetProperty("name").GetString() == "toolchain")
                .GetProperty("origin").GetString()!;

        // manifest pin
        var (mExit, mJson, mErr) = RunRaw("env", "-C", root, "--json");
        Assert.True(mExit == 0, mErr);
        Assert.Equal("lyric.toml", OriginOf(mJson));

        // .lyric-toolchain pin file overrides manifest pin
        File.WriteAllText(Path.Combine(root, ".lyric-toolchain"), "local\n");
        var (pExit, pJson, pErr) = RunRaw("env", "-C", root, "--json");
        Assert.True(pExit == 0, pErr);
        Assert.Equal(".lyric-toolchain", OriginOf(pJson));

        // LYRIC_TOOLCHAIN overrides pin file
        var prev = Environment.GetEnvironmentVariable("LYRIC_TOOLCHAIN");
        Environment.SetEnvironmentVariable("LYRIC_TOOLCHAIN", "local");
        try
        {
            var (eExit, eJson, eErr) = RunRaw("env", "-C", root, "--json");
            Assert.True(eExit == 0, eErr);
            Assert.Equal("LYRIC_TOOLCHAIN", OriginOf(eJson));

            // --toolchain overrides LYRIC_TOOLCHAIN
            var (cExit, cJson, cErr) = RunRaw("env", "-C", root, "--toolchain", "local", "--json");
            Assert.True(cExit == 0, cErr);
            Assert.Equal("command line", OriginOf(cJson));
        }
        finally
        {
            Environment.SetEnvironmentVariable("LYRIC_TOOLCHAIN", prev);
        }
    }
}
