using Lyric5.Build;
using Lyric5.Toolchain;
using Xunit.Abstractions;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// What a build reuses must be what a build from nothing would make. A package is changed step by
/// step in one directory, whose cache is kept, and after each step the same sources are built in a
/// directory that has never been built: the two must agree on the findings, on the units of C (named
/// by their text, so the same names are the same C) and on what the program prints. A cache that
/// gave an old answer in a rare case would be worse than a slow one, and this is where it would show.
/// </summary>
[Collection("console")]
public class BuildCacheEqualityTests(ITestOutputHelper output)
{
    private const string Main = """
        import std.os { args };
        import std.io { println };
        import app.util { twice };
        import app.shapes { Item };
        import app.gen { pick };
        import app.calc { scale };

        fn main(): void {
            let n = args().length();
            let it = Item { n = n + 1 };
            let c = comptime scale(3);
            println(f"{twice(n)} {it.double()} {pick(n, n + 5)} {c}");
        }
        """;

    private static Dictionary<string, string> Start() => new()
    {
        ["lyric.toml"] = AppManifest,
        ["src/main.lyr"] = Main,
        ["src/util.lyr"] = "pub fn twice(n: int): int {\n    return n * 2;\n}\n",
        ["src/shapes.lyr"] = "pub struct Item { n: int }\n\nextend Item {\n    pub fn double(): int {\n        return this.n * 2;\n    }\n}\n",
        ["src/gen.lyr"] = "pub fn pick<T>(a: T, b: T): T {\n    return a;\n}\n",
        ["src/calc.lyr"] = "pub fn scale(n: int): int {\n    return n * 11;\n}\n",
    };

    /// <summary>One change to the package, the arguments the build after it takes, and whether that build is to fail.</summary>
    private sealed record Step(string What, Action<Dictionary<string, string>> Edit, string[]? Args = null, bool Fails = false, bool Same = false, bool? Carries = null);

    private static readonly Step Nothing = new("nothing changes", _ => { }, Same: true);
    private static readonly Step Body = new("a body changes", f => f["src/util.lyr"] = f["src/util.lyr"].Swap("n * 2", "n * 3"), Carries: true);
    private static readonly Step Signature = new("a signature changes with its caller", f =>
    {
        f["src/util.lyr"] = "pub fn twice(n: int, k: int): int {\n    return n * 3 + k;\n}\n";
        f["src/main.lyr"] = f["src/main.lyr"].Swap("twice(n)", "twice(n, 10)");
    }, Carries: true);

    private static readonly Step[] Functions =
    [
        Nothing, Body, Signature,
    ];

    private static readonly Step[] Generics =
    [
        new("the body of a generic function changes", f => f["src/gen.lyr"] = f["src/gen.lyr"].Swap("return a;", "return b;"), Carries: true),
        new("the function a comptime value is computed by changes in another module", f => f["src/calc.lyr"] = f["src/calc.lyr"].Swap("n * 11", "n * 12"), Carries: true),
    ];

    private static readonly Step[] Types =
    [
        new("the body of a method in an extend block changes", f => f["src/shapes.lyr"] = f["src/shapes.lyr"].Swap("this.n * 2", "this.n * 5"), Carries: true),
        new("an extend block gains a method", f =>
        {
            f["src/shapes.lyr"] = f["src/shapes.lyr"].Swap("    pub fn double", "    pub fn triple(): int {\n        return this.n * 3;\n    }\n\n    pub fn double");
            f["src/main.lyr"] = f["src/main.lyr"].Swap("{it.double()}", "{it.double()} {it.triple()}");
        }, Carries: true),
        new("a struct another module builds gains a field", f =>
        {
            f["src/shapes.lyr"] = f["src/shapes.lyr"].Swap("pub struct Item { n: int }", "pub struct Item { n: int, k: int }").Swap("this.n * 5", "this.n * 5 + this.k");
            f["src/main.lyr"] = f["src/main.lyr"].Swap("Item { n = n + 1 }", "Item { n = n + 1, k = 4 }");
        }, Carries: true),
    ];

    private static readonly Step[] Modules =
    [
        new("a module is added and imported", f =>
        {
            f["src/extra.lyr"] = "pub fn plus(a: int, b: int): int {\n    return a + b;\n}\n";
            f["src/main.lyr"] = f["src/main.lyr"].Swap("import app.gen { pick };", "import app.gen { pick };\nimport app.extra { plus };")
                .Swap("{pick(n, n + 5)}", "{pick(n, n + 5)} {plus(n, 7)}");
        }, Carries: false),
        new("a module is taken away", f =>
        {
            f.Remove("src/extra.lyr");
            f["src/main.lyr"] = f["src/main.lyr"].Swap("\nimport app.extra { plus };", "").Swap(" {plus(n, 7)}", "");
        }),
        new("a binding the program never reads", f => f["src/main.lyr"] = f["src/main.lyr"].Swap("let n = args().length();", "let n = args().length();\n    let unused = n + 1;")),
        new("a module breaks", f => f["src/util.lyr"] = f["src/util.lyr"].Swap("return n * 2;", "return n * missing;"), Fails: true),
        new("and is repaired", f => f["src/util.lyr"] = f["src/util.lyr"].Swap("return n * missing;", "return n * 2;")),
    ];

    /// <summary>What only says things: a deprecated function warns at each place that uses it, with what its mark says.</summary>
    private static readonly Step[] Findings =
    [
        new("a function is marked deprecated", f => f["src/util.lyr"] = "@Deprecated { message = \"use thrice\" }\n" + f["src/util.lyr"], Carries: true),
        new("its message changes", f => f["src/util.lyr"] = f["src/util.lyr"].Swap("use thrice", "use quadruple"), Carries: true),
        new("the mark is taken away", f => f["src/util.lyr"] = f["src/util.lyr"].Swap("@Deprecated { message = \"use quadruple\" }\n", ""), Carries: true),
    ];

    private static readonly Step[] Release =
    [
        new("built for release", _ => { }, ["--release"], Same: true, Carries: false),
        new("a body changes, built for release", f => f["src/util.lyr"] = f["src/util.lyr"].Swap("n * 2", "n * 4"), ["--release"], Carries: true),
        new("and back to debug", _ => { }, Same: true, Carries: false),
    ];

    /// <summary>Which module each unit of a build is: what the build wrote beside its list.</summary>
    private static string Whose(string dir, string key) =>
        string.Join("\n", new DirectoryInfo(Path.Combine(dir, "out")).EnumerateFiles(key + ".shown", SearchOption.AllDirectories)
            .SelectMany(f => File.ReadAllLines(f.FullName)).Select(line => line.Replace(dir, "<dir>")).Order(StringComparer.Ordinal));

    private static void Write(string dir, Dictionary<string, string> files)
    {
        foreach (var path in Directory.EnumerateFiles(Path.Combine(dir, "src"), "*.lyr")) File.Delete(path);
        foreach (var (path, text) in files)
        {
            var full = Path.Combine(dir, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
    }

    /// <summary>What a build of <paramref name="dir"/> gave: its findings, the units of C it ended with and the output of the
    /// program. A build is named by a key of its sources, so the list of units is found by that name: a directory that was never
    /// built holds one list, and the one that kept its cache holds the lists of every build it made — a build that finds the
    /// sources of an earlier one up to date writes none and uses the earlier one.</summary>
    /// <summary>The build of <paramref name="dir"/>: through the command, or — with <paramref name="direct"/> — as a build that stays in its
    /// process makes it, from the model <paramref name="carried"/> keeps (none: from nothing).</summary>
    private static (int Exit, string Findings, string Key, string Units, string Printed) Built(string dir, string[] args, string? key,
        CarriedProgram? carried = null, bool direct = false)
    {
        int exit;
        string error;
        if (!direct) (exit, _, error) = Run(["build", "-C", dir, .. args]);
        else
        {
            var project = Project.ProgramsOf(dir)![0];
            var buildProfile = BuildProfile.Of(args.Contains("--release") ? Profile.Release : Profile.Debug);
            var said = new StringWriter();
            (exit, _) = Pipeline.Build(new BuildRequest(project, buildProfile, Target.Host, CCompiler.Locate()!, Lyric5.Program.DisplayVersion())
                { Carried = carried }, said);
            // the directories differ between the two packages, what they say does not
            error = said.ToString().Replace(dir, "<dir>", StringComparison.OrdinalIgnoreCase);
        }
        var lists = Directory.Exists(Path.Combine(dir, "out"))
            ? new DirectoryInfo(Path.Combine(dir, "out")).EnumerateFiles("*.units", SearchOption.AllDirectories).ToList() : [];
        var list = key is null ? lists.OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault() : lists.FirstOrDefault(f => f.Name == key);
        var units = exit == 0 && list is not null
            ? string.Join("\n", File.ReadAllLines(list.FullName).Select(Path.GetFileName).Order(StringComparer.Ordinal)) : "";
        var profile = args.Contains("--release") ? "release" : "debug";
        var host = Lyric5.Toolchain.Target.Host;
        var exe = Path.Combine(dir, "out", profile, host.Triple, "app" + host.ExecutableSuffix);
        var printed = "";
        if (exit == 0 && File.Exists(exe))
        {
            var ran = Lyric5.Toolchain.ProcessRunner.Run(exe, [], TimeSpan.FromMinutes(1));
            printed = $"{ran.ExitCode}: {ran.Stdout.Replace("\r\n", "\n")}{ran.Stderr}";
        }
        return (exit, error, list?.Name ?? "", units, printed);
    }

    [Fact] public void After_a_change_to_a_function() => Replay(Functions);
    [Fact] public void After_a_change_to_a_generic_function_and_to_what_a_comptime_value_is_computed_by() => Replay(Generics);
    [Fact] public void After_a_change_to_a_type() => Replay(Types);
    [Fact] public void After_a_change_to_the_modules_and_the_findings() => Replay(Modules);
    [Fact] public void After_a_change_built_for_release() => Replay(Release);

    [Fact] public void A_build_kept_in_its_process_after_a_change_to_a_function() => Replay([.. Functions, .. Generics], watched: true);
    [Fact] public void A_build_kept_in_its_process_after_a_change_to_a_type_and_to_the_modules() => Replay([.. Types, .. Modules], watched: true);
    [Fact] public void A_build_kept_in_its_process_says_what_only_says_things_as_a_build_from_nothing_does() => Replay(Findings, watched: true);
    [Fact] public void A_build_kept_in_its_process_after_a_change_built_for_release() => Replay(Release, watched: true);

    private void Replay(Step[] steps, bool watched = false)
    {
        var carried = watched ? new CarriedProgram() : null;
        var files = Start();
        var kept = Package(files.Select(f => (f.Key, f.Value)).ToArray());
        // the first build of the directory that is kept: the later ones reuse what it left
        Assert.Equal(0, Built(kept, [], null, carried, watched).Exit);
        foreach (var step in steps)
        {
            var before = new Dictionary<string, string>(files);
            step.Edit(files);
            var unchanged = before.Count == files.Count && before.All(f => files.TryGetValue(f.Key, out var now) && now == f.Value);
            Assert.True(unchanged == step.Same, $"{step.What}: the edit {(step.Same ? "was to change nothing and changed something" : "changed nothing")}");
            Write(kept, files);
            var fresh = Package(files.Select(f => (f.Key, f.Value)).ToArray());
            var args = step.Args ?? [];
            var scratch = Built(fresh, args, null, null, watched);
            var wholeBefore = carried?.Whole ?? 0;
            var reused = Built(kept, args, scratch.Key, carried, watched);
            if (carried is not null)
            {
                var went = carried.Whole == wholeBefore;
                output.WriteLine($"{step.What}: {(went ? "went on from the model" : "built whole: " + carried.WhyWhole)} ({carried.Edits} edits in the model)");
                if (step.Carries is { } expected)
                    Assert.True(expected == went, $"{step.What}: the build {(went ? "went on from the model" : "was made whole: " + carried.WhyWhole)}");
            }

            Assert.True(step.Fails ? scratch.Exit != 0 : scratch.Exit == 0, $"{step.What}: the build from nothing {(step.Fails ? "was to fail" : "failed")}:\n{scratch.Findings}");
            Assert.Equal(scratch.Exit, reused.Exit);
            Assert.True(scratch.Findings == reused.Findings, $"{step.What}: the findings differ\n--- from nothing\n{scratch.Findings}\n--- reusing the cache\n{reused.Findings}");
            if (step.Fails) continue;
            Assert.True(reused.Key == scratch.Key, $"{step.What}: the cache has no list of units under the key {scratch.Key}");
            Assert.True(scratch.Units == reused.Units, $"{step.What}: the units of C differ\n--- from nothing\n{scratch.Units}\n--- reusing the cache\n{reused.Units}\n--- whose\n{Whose(fresh, scratch.Key)}\n--- whose\n{Whose(kept, reused.Key)}");
            Assert.True(scratch.Printed == reused.Printed, $"{step.What}: the program prints otherwise\n--- from nothing\n{scratch.Printed}\n--- reusing the cache\n{reused.Printed}");
            Assert.NotEmpty(scratch.Units);
            Assert.StartsWith("0: ", scratch.Printed);
        }
    }
}

internal static class TextEdits
{
    /// <summary>A replacement that must find what it replaces: an edit that changes nothing would pass for one that does.</summary>
    public static string Swap(this string text, string from, string to)
    {
        Assert.True(text.Contains(from, StringComparison.Ordinal), $"the text has no '{from}' to replace");
        return text.Replace(from, to);
    }
}
