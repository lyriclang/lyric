using Lyric5.Build;
using Lyric5.Compiler;
using static Lyric5.Tests.PackageFixture;
using Lyric5.Toolchain;

namespace Lyric5.Tests;

/// <summary>
/// A debug build optimizes the standard library and nothing else (ST22): the units say whose code
/// they hold, and std's instances never share one with the program's.
/// </summary>
[Collection("console")]
public class StdOptimizationTests
{
    private const string Program = """
        import std.collections { List };

        struct P { a: int, }

        fn twice<T>(x: T): List<T> {
            let l = List<T>.new();
            l.push(x);
            l.push(x);
            return l;
        }

        fn main(): void {
            let l = twice(P { a = 1 });
            let n = List<P>.new();
            n.push(P { a = 2 });
            let _ = l.length() + n.length();
        }
        """;

    [Fact]
    public void Std_and_the_program_never_share_a_unit()
    {
        var result = TestCompiler.Lower("app/main.lyr", Program);
        var pieces = CEmitter.Pieces(result.Ir!, result.Sources, TestCompiler.Stdlib)
            .Where(piece => piece.Kind is CEmitter.PieceKind.Module or CEmitter.PieceKind.Instance)
            .ToList();

        var own = pieces.Where(piece => !piece.Std).Select(piece => piece.Text).ToList();
        var std = pieces.Where(piece => piece.Std).Select(piece => piece.Text).ToList();

        // the program's generic function stays the program's, whatever it calls
        Assert.Contains(own, text => Defines(text, "lyr__app_main_twice"));
        Assert.DoesNotContain(std, text => Defines(text, "lyr__app_main_twice"));
        // a list of the program's own type is std's code
        Assert.Contains(std, text => Defines(text, "lyr__std_collections_List"));
        Assert.DoesNotContain(own, text => Defines(text, "lyr__std_collections_List"));
    }

    /// <summary>Whether the unit holds the body of a function whose C name starts so.</summary>
    private static bool Defines(string unit, string prefix) =>
        System.Text.RegularExpressions.Regex.IsMatch(unit, $@"^[^\n;(]*{prefix}[^\n;(]*\([^;\n]*\)\s*\r?\n?\{{", System.Text.RegularExpressions.RegexOptions.Multiline);

    [Theory]
    // a profile that comes from 'debug' gives std 2 at least
    [InlineData("[profile.debug]\nopt = 0", "debug", "2", "-O2")]
    [InlineData("", "debug", "2", "-O2")]
    [InlineData("[profile.debug]\nopt = 1", "debug", "2", "-O2")]
    [InlineData("[profile.debug]\nopt = 3", "debug", "3", null)]
    [InlineData("[profile.debug]\nopt = \"size\"", "debug", "size", null)]
    // below that only 'stdOpt' says it, and it is inherited
    [InlineData("[profile.debug]\nstdOpt = 0", "debug", "0", null)]
    [InlineData("[profile.debug]\nopt = 2\nstdOpt = 1", "debug", "1", "-O1")]
    [InlineData("[profile.debug]\nstdOpt = \"size\"", "debug", "size", "-Os")]
    [InlineData("[profile.mine]\ninherits = \"debug\"", "mine", "2", "-O2")]
    [InlineData("[profile.debug]\nstdOpt = 0\n[profile.mine]\ninherits = \"debug\"", "mine", "0", null)]
    // elsewhere std follows 'opt' unless 'stdOpt' names another
    [InlineData("", "release", "2", null)]
    [InlineData("[profile.release]\nopt = 0", "release", "0", null)]
    [InlineData("[profile.release]\nstdOpt = 3", "release", "3", "-O3")]
    [InlineData("", "asan", "1", null)]
    public void The_level_of_std_follows_the_profile(string tables, string profile, string level, string? flag)
    {
        var manifest = Manifest.Parse("[package]\nname = \"app\"\nversion = \"0.1.0\"\n" + tables + "\n", "lyric.toml");
        var built = Profiles.Resolve(manifest, profile);

        Assert.Equal(level, built.StdOptName);
        Assert.Equal(flag is null ? [] : new[] { flag }, built.StdFlags);
    }

    [Theory]
    [InlineData("stdOpt = 4")]
    [InlineData("stdOpt = true")]
    [InlineData("stdOpt = \"fast\"")]
    public void A_wrong_level_of_std_is_refused(string line)
    {
        var refused = Assert.Throws<ManifestException>(() =>
            Manifest.Parse($"[package]\nname = \"app\"\nversion = \"0.1.0\"\n[profile.debug]\n{line}\n", "lyric.toml"));

        Assert.Contains("'stdOpt' of [profile.debug] is a level from 0 to 3 or \"size\"", refused.Message);
    }

    [Theory]
    [InlineData(Profile.Debug, "-UNDEBUG")]
    [InlineData(Profile.Asan, "-UNDEBUG")]
    [InlineData(Profile.Release, "-DNDEBUG")]
    public void Release_alone_defines_NDEBUG(Profile profile, string flag)
    {
        // zig defines it from -O1 on by itself, and the runtime's headers go by it
        Assert.Contains(flag, BuildProfile.Of(profile).Codegen);
    }

    [Theory]
    [InlineData(CCompilerKind.Zig, "-O1", true)]
    // the level that holds is the last one named: std's behind the program's
    [InlineData(CCompilerKind.Zig, "-O1 -O2", false)]
    [InlineData(CCompilerKind.Zig, "-O0 -O1", true)]
    [InlineData(CCompilerKind.Zig, "-O2", false)]
    [InlineData(CCompilerKind.Clang, "-O1", false)]
    public void Zig_takes_level_1_as_written_only_from_clang(CCompilerKind compiler, string flags, bool added)
    {
        Assert.Equal(added ? ["-Xclang", "-O1"] : Array.Empty<string>(), CBuild.LevelAsWritten(compiler, flags.Split(' ')));
    }

    /// <summary>Std's optimized frames and the program's unoptimized ones stand in one trace, at
    /// every level between: a throw and a panic in a closure std calls, and a panic of std's own.</summary>
    [Theory]
    [InlineData("throw", 1, "error: bad\n", "lyr_app_main_explode (")]
    [InlineData("panic", 101, "panic [LYR-RT0001]: division by zero\n", "lyr_app_main_panics__lambda")]
    [InlineData("std", 101, "panic [LYR-RT0008]: List.insert: index 3 outside 0..=1\n", "lyr_std_collections_List_int__insert")]
    public void A_trace_through_optimized_std_is_complete(string what, int status, string first, string innermost)
    {
        var call = what switch { "throw" => "try thrown()", "panic" => "panics()", _ => "inStd()" };
        var dir = Package(("lyric.toml", "[package]\nname = \"app\"\nversion = \"0.1.0\"\n"), ("src/main.lyr", $$"""
            import std.collections { List };

            class Bad :: Error { fn message(): string { return "bad"; } }

            fn explode(x: int): bool throws Bad {
                throw Bad {};
            }

            fn one(): List<int> {
                let l = List<int>.new();
                l.push(1);
                return l;
            }

            fn thrown(): void throws Bad {
                let _ = try one().removeWhere((x) => try explode(x));
            }

            fn panics(): void {
                let _ = one().removeWhere((x) => x / (x - 1) == 0);
            }

            fn inStd(): void {
                one().insert(3, 1);
            }

            fn main(): void throws {
                {{call}};
            }
            """));
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.True(exit == 0, error);
        var host = Lyric5.Toolchain.Target.Host;
        var ran = Lyric5.Toolchain.ProcessRunner.Run(
            Path.Combine(dir, "out", "debug", host.Triple, "app" + host.ExecutableSuffix), [], TimeSpan.FromSeconds(10));
        var trace = ran.Stderr.Replace("\r\n", "\n");

        Assert.True(ran.ExitCode == status, $"exit {ran.ExitCode}\nstderr:\n{trace}");
        Assert.StartsWith(first + "    at " + innermost, trace);
        Assert.Contains("lyr_app_main_main (", trace);
        if (what != "std") Assert.Contains("lyr_std_collections_List_int__removeWhere", trace);
    }
}
