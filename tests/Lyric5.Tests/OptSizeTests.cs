using Lyric5.Toolchain;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>opt = "size"</c>: the C compiler optimizes for a small binary. The switches other
/// languages have for that — <c>strip</c>, <c>panic</c> — say what Lyric has instead.
/// </summary>
[Collection("console")]
public class OptSizeTests
{
    private const string Hello = "import std.io { println };\n\nfn main(): void {\n    println(\"small\");\n}\n";

    private static string AppPackage(string extraManifest = "") =>
        Package(("lyric.toml", AppManifest + extraManifest), ("src/main.lyr", Hello));

    private static List<string> Compiles(string error) => error.Split('\n')
        .Where(l => l.StartsWith("running: ", StringComparison.Ordinal) && l.Contains(" cc ", StringComparison.Ordinal)
            && l.Contains(" -c ", StringComparison.Ordinal))
        .ToList();

    /// <summary>The bytes of <c>__text</c> in a 64-bit Mach-O: the program's code.</summary>
    private static long MachOText(string dir, string profile)
    {
        var bytes = File.ReadAllBytes(Path.Combine(dir, "out", profile, Target.Host.Triple, "app"));
        Assert.Equal(0xfeedfacfu, BitConverter.ToUInt32(bytes, 0));
        var command = 32;
        for (var i = 0; i < BitConverter.ToInt32(bytes, 16); i++)
        {
            // LC_SEGMENT_64: its sections follow it, 80 bytes each, the size at 40
            if (BitConverter.ToUInt32(bytes, command) == 0x19)
                for (var s = 0; s < BitConverter.ToInt32(bytes, command + 64); s++)
                {
                    var section = command + 72 + s * 80;
                    if (System.Text.Encoding.ASCII.GetString(bytes, section, 16).TrimEnd('\0') == "__text")
                        return BitConverter.ToInt64(bytes, section + 40);
                }
            command += BitConverter.ToInt32(bytes, command + 4);
        }
        Assert.Fail("no __text section");
        return 0;
    }

    private static long Size(string dir, string profile)
    {
        var host = Target.Host;
        return new FileInfo(Path.Combine(dir, "out", profile, host.Triple, "app" + host.ExecutableSuffix)).Length;
    }

    [Fact]
    public void The_flag_optimizes_every_unit_for_size_and_the_binary_is_smaller()
    {
        if (CCompiler.Locate() is not { Kind: CCompilerKind.Zig }) return;
        var dir = AppPackage();
        var (exit, _, error) = Run("build", "-C", dir, "--release", "--no-debug-info", "--color", "never");
        Assert.True(exit == 0, error);
        var fast = Size(dir, "release");
        var fastCode = OperatingSystem.IsMacOS() ? MachOText(dir, "release") : 0;

        (exit, _, error) = Run("build", "-C", dir, "--release", "--no-debug-info", "--opt", "size", "-v", "--color", "never");
        Assert.True(exit == 0, error);
        Assert.All(Compiles(error), c => Assert.Contains(" -Os ", c));
        Assert.Contains("opt size", error);
        // the runtime is most of a small program: optimized for size it is well under two thirds.
        // A Mach-O file this small is pages and tables, and the tables grow with the functions left
        // out of line: there the code is what shrinks
        if (OperatingSystem.IsMacOS())
            Assert.True(MachOText(dir, "release") < fastCode, $"__text {MachOText(dir, "release")} against {fastCode}");
        else
            Assert.True(Size(dir, "release") < fast * 2 / 3, $"{Size(dir, "release")} against {fast}");
        var host = Target.Host;
        var ran = ProcessRunner.Run(Path.Combine(dir, "out", "release", host.Triple, "app" + host.ExecutableSuffix), [], TimeSpan.FromMinutes(1));
        Assert.True(ran.ExitCode == 0 && ran.Stdout.Contains("small", StringComparison.Ordinal), ran.Stderr);
    }

    [Fact]
    public void A_profile_names_it_inherits_it_and_a_level_takes_it_back()
    {
        var manifest = "\n[profile.small]\ninherits = \"release\"\nopt = \"size\"\n"
            + "\n[profile.smaller]\ninherits = \"small\"\ndebugInfo = false\n"
            + "\n[profile.fast]\ninherits = \"small\"\nopt = 3\n";
        var dir = AppPackage(manifest);
        string Opt(params string[] arguments)
        {
            var (exit, output, error) = Run(["env", "-C", dir, .. arguments, "--color", "never"]);
            Assert.True(exit == 0, error);
            return output.Split('\n').Single(l => l.StartsWith("profile.opt ", StringComparison.Ordinal))
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)[1];
        }
        Assert.Equal("size", Opt("--profile", "small"));
        Assert.Equal("size", Opt("--profile", "smaller"));
        Assert.Equal("3", Opt("--profile", "fast"));
        Assert.Equal("1", Opt("--profile", "small", "--opt", "1"));
        Assert.Equal("size", Opt("--profile", "fast", "--opt", "size"));
    }

    [Theory]
    [InlineData("opt = \"speed\"", "LYR-PKG0002", "a level from 0 to 3 or \"size\"")]
    [InlineData("strip = true", "LYR-PKG0003", "debugInfo = false")]
    [InlineData("panic = \"abort\"", "LYR-PKG0003", "a panic ends the program at once")]
    public void What_there_is_no_switch_for_is_said(string line, string code, string says)
    {
        var (exit, _, error) = Run("build", "-C", AppPackage($"\n[profile.release]\n{line}\n"), "--color", "never");
        Assert.NotEqual(0, exit);
        Assert.Contains(code, error);
        Assert.Contains(says, error);
    }

    [Theory]
    [InlineData("--strip", "--no-debug-info")]
    [InlineData("--panic", "a panic ends the program at once")]
    public void A_flag_there_is_none_of_says_what_there_is(string flag, string says)
    {
        var (exit, _, error) = Run("build", "-C", AppPackage(), flag, "--color", "never");
        Assert.Equal(2, exit);
        Assert.Contains(says, error);
    }

    [Fact]
    public void The_flag_refuses_another_word()
    {
        var (exit, _, error) = Run("build", "-C", AppPackage(), "--opt", "s", "--color", "never");
        Assert.Equal(2, exit);
        Assert.Contains("a level from 0 to 3 or size", error);
    }
}
