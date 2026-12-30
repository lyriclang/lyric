using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// The program header holds the types, the bindings and the tables, and no prototypes: a function
/// whose signature changes changes the units that name it, not the header every unit reads, so the
/// units that do not name it keep their objects. What the header no longer says, a unit says for
/// itself — from the same <c>Signature</c> that writes the definition. The C compiler does not compare a
/// declaration in one unit with the definition in another; the units agree because both texts come from
/// the same <c>Signature</c> in the same build, and a signature that changes changes the text of every unit
/// that names it, so none of them is left with an object made from the old one.
/// </summary>
[Collection("console")]
public class HeadCutTests
{
    // the argument count is not known at the build: nothing folds the calls away
    private const string Main = "import std.os { args };\nimport std.io { println };\nimport app.util { twice };\nimport app.other { unrelated };\n"
        + "fn main(): void {\n    println(f\"{twice(args().length())} {unrelated(args().length())}\");\n}\n";
    private const string Util = "pub fn twice(n: int): int {\n    return n * 2;\n}\n";
    private const string Other = "pub fn unrelated(n: int): int {\n    return n + 100;\n}\n";

    private static IEnumerable<string> NewUnits(string error) =>
        error.Split('\n').Where(l => l.StartsWith("    new: ")).Select(l => l.TrimEnd('\r').Trim()).Order(StringComparer.Ordinal);

    [Fact]
    public void A_signature_that_changes_with_the_cache_kept_gives_the_new_program_and_touches_only_the_units_that_name_it()
    {
        var root = Package(("lyric.toml", AppManifest), ("src/main.lyr", Main), ("src/util.lyr", Util), ("src/other.lyr", Other));
        var before = BuildAndRun(root, "app", "build", "-C", root).Trim();
        var n = int.Parse(before.Split(' ')[0]) / 2;
        Assert.Equal($"{2 * n} {n + 100}", before);

        // the signature of twice grows a parameter, and its caller follows
        File.WriteAllText(Path.Combine(root, "src", "util.lyr"), "pub fn twice(n: int, k: int): int {\n    return n * 3 + k;\n}\n");
        File.WriteAllText(Path.Combine(root, "src", "main.lyr"), Main.Replace("twice(args().length())", "twice(args().length(), 10)"));
        var (exit, _, error) = RunRaw("build", "-C", root, "--timings");
        Assert.Equal(0, exit);

        // the header is the same text, the module that holds nothing of it is untouched
        Assert.Equal(["new: module main", "new: module util"], NewUnits(error));
        Assert.Matches(@"\n  units: [1-9]\d* of C, 2 with text not seen before; 2 of \d+ objects compiled", error);

        // and the program is the new one: the old cache's objects and the new ones agree on the call
        var host = Lyric5.Toolchain.Target.Host;
        var exe = Path.Combine(root, "out", "debug", host.Triple, "app" + host.ExecutableSuffix);
        var ran = Lyric5.Toolchain.ProcessRunner.Run(exe, [], TimeSpan.FromMinutes(1));
        Assert.True(ran.ExitCode == 0, ran.Stderr);
        Assert.Equal($"{3 * n + 10} {n + 100}", ran.Stdout.Replace("\r\n", "\n").Trim());
    }
}
