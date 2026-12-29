using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>std says where it writes through a view: every module of it is checked by the rule
/// of edition 5.4, whatever the edition of the package that imports it.</summary>
[Collection("console")]
public class SliceMutStdTests
{
    [Fact]
    public void Every_module_of_std_marks_the_views_it_writes()
    {
        var std = Path.Combine(AppContext.BaseDirectory, "stdlib5", "std");
        var imports = Directory.EnumerateFiles(std, "*.lyr", SearchOption.AllDirectories)
            .Select(f => "import std." + Path.ChangeExtension(Path.GetRelativePath(std, f), null)
                .Replace(Path.DirectorySeparatorChar, '.') + ";")
            .Order(StringComparer.Ordinal);
        var dir = Package(
            ("lyric.toml", AppManifest),
            ("src/main.lyr", string.Join("\n", imports) + "\nfn main(): void { }\n"));

        var (exit, output, error) = RunRaw("check", "-C", dir, "--color", "never");

        Assert.True(exit == 0, output + error);
    }

    [Theory]
    [InlineData("fn f(xs: Slice<int>): void { xs.sort(); }", true)]
    [InlineData("fn f(xs: Slice<int>): void { xs.reverse(); }", true)]
    [InlineData("fn f(a: Slice<int>, b: Slice<int>): void { a.copyInto(b); }", true)]
    [InlineData("fn f(xs: Slice<mut int>): void { xs.sort(); xs.reverse(); }", false)]
    [InlineData("fn f(xs: Slice<int>): int { let a: int[] = [0, 0]; xs.copyInto(a); a.sort(); return xs.first() ?? 0; }", false)]
    public void The_members_of_std_that_write_ask_for_a_view_that_does(string source, bool refused)
    {
        var dir = Package(("lyric.toml", AppManifest + "edition = \"5.4\"\n"), ("src/main.lyr", source + "\nfn main(): void { }\n"));

        var (exit, output, error) = RunRaw("check", "-C", dir, "--color", "never");

        Assert.True(refused ? (output + error).Contains("error[LYR-SEM0247]", StringComparison.Ordinal) : exit == 0, output + error);
    }
}
