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
public class BuildCacheEqualityTests
{
    private const string Main = """
        import std.os { args };
        import std.io { println };
        import app.util { twice };
        import app.shapes { Item };
        import app.gen { pick };

        fn main(): void {
            let n = args().length();
            let it = Item { n = n + 1 };
            println(f"{twice(n)} {it.double()} {pick(n, n + 5)}");
        }
        """;

    private static Dictionary<string, string> Start() => new()
    {
        ["lyric.toml"] = AppManifest,
        ["src/main.lyr"] = Main,
        ["src/util.lyr"] = "pub fn twice(n: int): int {\n    return n * 2;\n}\n",
        ["src/shapes.lyr"] = "pub struct Item { n: int }\n\nextend Item {\n    pub fn double(): int {\n        return this.n * 2;\n    }\n}\n",
        ["src/gen.lyr"] = "pub fn pick<T>(a: T, b: T): T {\n    return a;\n}\n",
    };

    /// <summary>One change to the package and the arguments the build after it takes.</summary>
    private sealed record Step(string What, Action<Dictionary<string, string>> Edit, params string[] Args);

    private static readonly Step[] Steps =
    [
        new("nothing changes", _ => { }),
        new("a body changes", f => f["src/util.lyr"] = f["src/util.lyr"].Replace("n * 2", "n * 3")),
        new("a signature changes with its caller", f =>
        {
            f["src/util.lyr"] = "pub fn twice(n: int, k: int): int {\n    return n * 3 + k;\n}\n";
            f["src/main.lyr"] = f["src/main.lyr"].Replace("twice(n)", "twice(n, 10)");
        }),
        new("the body of a generic function changes", f => f["src/gen.lyr"] = f["src/gen.lyr"].Replace("return a;", "return b;")),
        new("the body of a method in an extend block changes", f => f["src/shapes.lyr"] = f["src/shapes.lyr"].Replace("this.n * 2", "this.n * 5")),
        new("an extend block gains a method", f =>
        {
            f["src/shapes.lyr"] = f["src/shapes.lyr"].Replace("    pub fn double", "    pub fn triple(): int {\n        return this.n * 3;\n    }\n\n    pub fn double");
            f["src/main.lyr"] = f["src/main.lyr"].Replace("{it.double()}", "{it.double()} {it.triple()}");
        }),
        new("a module is added and imported", f =>
        {
            f["src/extra.lyr"] = "pub fn plus(a: int, b: int): int {\n    return a + b;\n}\n";
            f["src/main.lyr"] = f["src/main.lyr"].Replace("import app.gen { pick };", "import app.gen { pick };\nimport app.extra { plus };")
                .Replace("{pick(n, n + 5)}", "{pick(n, n + 5)} {plus(n, 7)}");
        }),
        new("a module is taken away", f =>
        {
            f.Remove("src/extra.lyr");
            f["src/main.lyr"] = f["src/main.lyr"].Replace("\nimport app.extra { plus };", "").Replace(" {plus(n, 7)}", "");
        }),
        new("a binding the program never reads", f => f["src/main.lyr"] = f["src/main.lyr"].Replace("let n = args().length();", "let n = args().length();\n    let unused = n + 1;")),
        new("the same sources, built for release", _ => { }, "--release"),
        new("a body changes, built for release", f => f["src/util.lyr"] = f["src/util.lyr"].Replace("n * 3 + k", "n * 4 + k"), "--release"),
        new("and back to debug", _ => { }),
    ];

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
    private static (int Exit, string Findings, string Key, string Units, string Printed) Built(string dir, string[] args, string? key)
    {
        var (exit, _, error) = Run(["build", "-C", dir, .. args]);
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

    [Fact]
    public void A_build_that_reuses_its_cache_gives_what_a_build_from_nothing_gives_after_every_change()
    {
        var files = Start();
        var kept = Package(files.Select(f => (f.Key, f.Value)).ToArray());
        foreach (var step in Steps)
        {
            step.Edit(files);
            Write(kept, files);
            var fresh = Package(files.Select(f => (f.Key, f.Value)).ToArray());
            var scratch = Built(fresh, step.Args, null);
            var reused = Built(kept, step.Args, scratch.Key);

            Assert.True(scratch.Exit == 0, $"{step.What}: the build from nothing failed:\n{scratch.Findings}");
            Assert.Equal(scratch.Exit, reused.Exit);
            Assert.True(reused.Key == scratch.Key, $"{step.What}: the cache has no list of units under the key {scratch.Key}");
            Assert.True(scratch.Findings == reused.Findings, $"{step.What}: the findings differ\n--- from nothing\n{scratch.Findings}\n--- reusing the cache\n{reused.Findings}");
            Assert.True(scratch.Units == reused.Units, $"{step.What}: the units of C differ\n--- from nothing\n{scratch.Units}\n--- reusing the cache\n{reused.Units}");
            Assert.True(scratch.Printed == reused.Printed, $"{step.What}: the program prints otherwise\n--- from nothing\n{scratch.Printed}\n--- reusing the cache\n{reused.Printed}");
            Assert.NotEmpty(scratch.Units);
            Assert.StartsWith("0: ", scratch.Printed);
        }
    }
}
