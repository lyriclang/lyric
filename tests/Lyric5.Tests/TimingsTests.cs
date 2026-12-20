using System.Text.Json;
using Lyric.Compiler;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>--timings</c> (spec 14 §1.1): the time of each phase and of the modules, said once at the end
/// of <c>check</c>, <c>build</c> and <c>test</c>, as text on the standard error or as one
/// <c>timings</c> event with <c>--json</c>; and nothing at all without the switch.
/// </summary>
[Collection("console")]
public class TimingsTests
{
    private const string Main = "import app.util { twice };\nfn main(): void {\n    let _ = twice(2);\n}\n";
    private const string Util = "pub fn twice(n: int): int {\n    return n * 2;\n}\n";

    private static string Two() =>
        Package(("lyric.toml", AppManifest), ("src/main.lyr", Main), ("src/util.lyr", Util));

    /// <summary>The phases the text lists, in the order it lists them.</summary>
    private static List<string> PhasesOf(string error) =>
        error.Split('\n').SkipWhile(l => l != "Timings:").Skip(1)
            .TakeWhile(l => l.StartsWith("  ") && !l.StartsWith("  modules checked") && !l.StartsWith("  slowest"))
            .Select(l => l.Trim().Split(' ')[0]).ToList();

    [Fact]
    public void Check_with_timings_says_each_phase_once_and_the_modules_checked()
    {
        var root = Two();
        var (exit, _, error) = RunRaw("check", "-C", root, "--timings");
        Assert.Equal(0, exit);
        var phases = PhasesOf(error);
        foreach (var phase in new[] { "read", "parse", "load", "resolve", "check", "lower" })
            Assert.Equal(1, phases.Count(p => p == phase));
        Assert.Equal(phases.Count, phases.Distinct().Count());
        // 'check' stops before the C
        Assert.DoesNotContain("cc", phases);
        Assert.DoesNotContain("link", phases);
        Assert.Matches(@"\n  modules checked: [1-9]\d*\n", error);
        Assert.Contains("app.util", error);
    }

    [Fact]
    public void Without_the_switch_nothing_is_said()
    {
        var root = Two();
        var (exit, _, error) = RunRaw("check", "-C", root);
        Assert.Equal(0, exit);
        Assert.DoesNotContain("modules checked", error);
        Assert.DoesNotContain("slowest modules", error);
        Assert.DoesNotContain("\nTimings:", "\n" + error);
        var (_, json, _) = RunRaw("check", "-C", root, "--json");
        Assert.DoesNotContain("\"type\":\"timings\"", json);
    }

    [Fact]
    public void Json_has_one_timings_event_before_the_summary()
    {
        var root = Two();
        var (exit, output, _) = RunRaw("check", "-C", root, "--json", "--timings");
        Assert.Equal(0, exit);
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        var timings = lines.Where(l => l.GetProperty("type").GetString() == "timings").ToList();
        Assert.Single(timings);
        Assert.Equal("summary", lines[^1].GetProperty("type").GetString());
        Assert.True(lines.IndexOf(timings[0]) < lines.Count - 1);
        Assert.True(timings[0].GetProperty("phases").TryGetProperty("check", out _));
        Assert.True(timings[0].GetProperty("modulesChecked").GetInt32() >= 2);
        Assert.Contains(timings[0].GetProperty("modules").EnumerateArray(), m => m.GetProperty("module").GetString() == "app.util");
    }

    /// <summary>The time of the modules is part of the time of their phase: what a module took to
    /// parse is inside what loading and parsing took, what it took to check inside the check.</summary>
    [Fact]
    public void The_modules_times_do_not_exceed_their_phase()
    {
        var root = Two();
        var project = Lyric5.Build.Project.ProgramsOf(root)![0];
        var profile = Lyric5.Build.Pipeline.Check(project).Profile ?? throw new InvalidOperationException("no profile");
        var parse = profile.Modules.Aggregate(TimeSpan.Zero, (sum, m) => sum + m.Parse);
        var check = profile.Modules.Aggregate(TimeSpan.Zero, (sum, m) => sum + m.Check);
        Assert.True(parse <= profile.TimeOf("parse") + profile.TimeOf("load") + profile.TimeOf("macros"), $"{parse} > parse + load");
        Assert.True(check <= profile.TimeOf("check"), $"{check} > {profile.TimeOf("check")}");
        Assert.Equal(profile.Phases.Count, profile.Phases.Select(p => p.Phase).Distinct().Count());
        Assert.Equal(profile.Modules.Count(m => m.Check > TimeSpan.Zero), profile.ModulesChecked);
        Assert.Contains(profile.Modules, m => m.Module == "app.util");
    }
}
