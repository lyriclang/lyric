using System.Text.RegularExpressions;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>What the standard library's containers keep says so with <c>keep</c>: from 5.4 a
/// borrowed view does not go into them, a copy of it does, and in edition 5 nothing differs.</summary>
[Collection("console")]
public partial class BorrowStdTests
{
    // one function per line; those whose name starts with 'kept' hand a borrowed view to something that keeps it
    private const string Source = """
        import std.core { arrayOf };
        import std.collections { List, Map, Deque };
        import std.io { ByteReader };
        import std.sync { Mutex, RwLock };
        import std.task { Channel, ChannelClosed, Cancelled };
        pub fn keptPush(into: List<Slice<int>>, xs: Slice<int>): void { into.push(xs); }
        pub fn keptInsert(into: List<Slice<int>>, xs: Slice<int>): void { into.insert(0, xs); }
        pub fn keptSetIndex(into: List<Slice<int>>, xs: Slice<int>): void { into.setIndex(0, xs); }
        pub fn keptIndexed(into: List<Slice<int>>, xs: Slice<int>): void { into[0] = xs; }
        pub fn keptMapInsert(into: Map<int, Slice<int>>, xs: Slice<int>): void { let _ = into.insert(1, xs); }
        pub fn keptMapIndexed(into: Map<int, Slice<int>>, xs: Slice<int>): void { into[1] = xs; }
        pub fn keptBack(into: Deque<Slice<int>>, xs: Slice<int>): void { into.pushBack(xs); }
        pub fn keptFront(into: Deque<Slice<int>>, xs: Slice<int>): void { into.pushFront(xs); }
        pub fn keptSend(into: Channel<Slice<int>>, xs: Slice<int>): void throws [ChannelClosed, Cancelled] { try into.send(xs); }
        pub fn keptMutex(xs: Slice<int>): void { let _ = Mutex<Slice<int>>.new(xs); }
        pub fn keptRwLock(xs: Slice<int>): void { let _ = RwLock<Slice<int>>.new(xs); }
        pub fn keptReader(xs: Slice<uint8>): void { let _ = ByteReader.new(xs); }
        pub fn keptGeneric<T>(into: List<T>, x: T): void { into.push(x); }
        pub fn copiedGeneric<T>(xs: Slice<T>): List<T> { return xs.iter().toList(); }
        pub fn copiedPush(into: List<Slice<int>>, xs: Slice<int>): void { into.push(arrayOf(xs.length(), (i) => xs[i])); }
        pub fn copiedMap(into: Map<int, Slice<int>>, xs: Slice<int>): void { let _ = into.insert(1, arrayOf(xs.length(), (i) => xs[i])); }
        pub fn copiedReader(xs: Slice<uint8>): void { let _ = ByteReader.new(arrayOf(xs.length(), (i) => xs[i])); }
        pub fn asked(into: List<Slice<int>>, keep xs: Slice<int>): void { into.push(xs); }
        fn main(): void { }
        """;

    [GeneratedRegex(@"main\.lyr:(\d+)")]
    private static partial Regex Line();

    [Theory]
    [InlineData("5.4")]
    [InlineData("5")]
    public void Std_keeps_what_it_says_it_keeps(string edition)
    {
        var dir = Package(
            ("lyric.toml", AppManifest + $"edition = \"{edition}\"\n"),
            ("src/main.lyr", Source + "\n"));

        var (exit, output, error) = RunRaw("check", "-C", dir, "--color", "never", "--max-errors", "0");

        // edition 5 says nothing at all: not an error, and no warning the marks would have brought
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
