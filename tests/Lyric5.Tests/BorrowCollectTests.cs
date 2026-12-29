using System.Text.RegularExpressions;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary><c>keep I.Item</c> at the call, with <c>toList</c> — the standard library's and one
/// rebuilt in the package: elements that hold no view pass, elements of a borrowed source that
/// are views do not, and a managed source meets the clause.</summary>
[Collection("console")]
public partial class BorrowCollectTests
{
    private const string Source = """
        import std.collections { List };
        pub struct Views { var items: Slice<int>, var done: bool, }
        extend Views :: [Iterator] {
            type Item = Slice<int>;
            type Error = never;
            mut fn next(): ?Slice<int> {
                if (this.done) { return null; }
                this.done = true;
                return this.items;
            }
        }
        extend<I :: [Iterator]> I {
            pub fn gather(): List<I.Item> keep I.Item throws I.Error {
                let out = List<I.Item>.new();
                return out;
            }
        }
        pub fn views(keep xs: Slice<int>): Views { return Views { items = xs, done = false }; }
        pub fn plainStd(xs: Slice<int>): List<int> { return xs.iter().toList(); }
        pub fn plainOwn(xs: Slice<int>): List<int> { return xs.iter().gather(); }
        pub fn managed(xs: int[]): List<Slice<int>> { return Views { items = xs, done = false }.toList(); }
        pub fn keptStd(xs: Slice<int>): List<Slice<int>> { return Views { items = xs, done = false }.toList(); }
        pub fn keptOwn(xs: Slice<int>): List<Slice<int>> { return Views { items = xs, done = false }.gather(); }
        pub fn keptFrom(xs: Slice<int>): List<Slice<int>> { return List<Slice<int>>.from(Views { items = xs, done = false }); }
        fn main(): void { }
        """;

    [GeneratedRegex(@"main\.lyr:(\d+)")]
    private static partial Regex Line();

    [Theory]
    [InlineData("5.4")]
    [InlineData("5")]
    public void A_keep_clause_that_names_a_type_is_held_at_the_call(string edition)
    {
        var dir = Package(
            ("lyric.toml", AppManifest + $"edition = \"{edition}\"\n"),
            ("src/main.lyr", Source + "\n"));

        var (exit, output, error) = RunRaw("check", "-C", dir, "--color", "never", "--max-errors", "0");

        if (edition == "5")
        {
            Assert.True(exit == 0 && !(output + error).Contains("warning[", StringComparison.Ordinal), output + error);
            return;
        }

        var expected = Source.Split('\n').Select((text, at) => (text, at))
            .Where(l => l.text.StartsWith("pub fn kept", StringComparison.Ordinal)).Select(l => l.at + 1).ToArray();
        var said = Line().Matches(output + error).Select(m => int.Parse(m.Groups[1].Value)).Distinct().Order().ToArray();
        Assert.True(expected.SequenceEqual(said), $"expected lines {string.Join(", ", expected)}\n{output}{error}");
    }
}
