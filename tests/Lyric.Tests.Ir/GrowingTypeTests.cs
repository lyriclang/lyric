using Lyric.Compiler;
using Lyric.Core;

namespace Lyric.Tests.Ir;

/// <summary>
/// A program whose types grow without end is refused (<c>LYR-SEM0197</c>), however fast they grow:
/// a type that doubles at every step never reaches the chain of 128 instances, so the size of a type
/// argument is bounded as well.
/// </summary>
public class GrowingTypeTests
{
    private const string Tuple = """
        fn mk<T>(x: T, n: int): void {
            if (n > 0) {
                mk<(T, T)>((x, x), n - 1);
            }
        }

        fn main(): void {
            mk("a", 2);
        }
        """;

    private const string Mutual = """
        fn one<T>(x: T, n: int): void { if (n > 0) { two((x, 1), n - 1); } }
        fn two<T>(x: T, n: int): void { if (n > 0) { one((x, x), n - 1); } }
        fn main(): void { one("a", 2); }
        """;

    private const string Method = """
        class Holder<T> {
            var v: T,
            fn grow(n: int): void {
                if (n > 0) {
                    let h = Holder<(T, T)> { v = (this.v, this.v) };
                    h.grow(n - 1);
                }
            }
        }
        fn main(): void { let h = Holder<string> { v = "a" }; h.grow(2); }
        """;

    private const string FieldThatDoubles = """
        class Node<T> { var v: T, var next: ?Node<(T, T)> = null }
        fn main(): void { let n = Node<string> { v = "a" }; let _ = n.next; }
        """;

    private const string FieldThatNests = """
        struct W<T> { var v: T }
        class Node<T> { var v: T, var next: ?Node<W<T>> = null }
        fn main(): void { let n = Node<string> { v = "a" }; let _ = n.next; }
        """;

    private const string Comptime = """
        fn mk<T>(x: T, n: int): int {
            if (n > 0) { return mk<(T, T)>((x, x), n - 1); }
            return 0;
        }
        fn main(): void { let k: int = comptime mk("a", 2); let _ = k; }
        """;

    private const string FiveAtOnce = """
        fn mk<T>(x: T): void {
            let a = (x, x); let b = (a, a); let c = (b, b); let d = (c, c); let e = (d, d);
            mk(e);
        }
        fn main(): void { mk(1); }
        """;

    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    /// <summary>The errors of a check that lowers, which must end: before the bound it did not.</summary>
    private static IReadOnlyList<Diagnostic> Errors(string source)
    {
        var check = Task.Run(() => SourceCompiler.Check(
            ScriptSource.FromBuffer(Path.Combine(RepoRoot(), "app.lyr"), source, "app"),
            new CompilerOptions { StdlibRoot = Path.Combine(RepoRoot(), "stdlib5"), RootPackage = "app", Lower = true }));
        Assert.True(check.Wait(TimeSpan.FromSeconds(60)), "the check did not end");
        return [.. check.Result.Diagnostics.Diagnostics.Where(d => d.Severity == Severity.Error)];
    }

    [Theory]
    [InlineData(Tuple, "mk<string> → mk<(string, string)> → mk<((string, string), (string, string))>")]
    [InlineData(Mutual, "one<string> → two<(string, int)> → one<((string, int), (string, int))>")]
    [InlineData(Method, "Holder<string>")]
    [InlineData(FieldThatDoubles, "Node<string> → Node<(string, string)>")]
    [InlineData(FieldThatNests, "Node<string> → Node<W<string>>")]
    [InlineData(Comptime, "mk<string> → mk<(string, string)>")]
    [InlineData(FiveAtOnce, "mk<int>")]
    public void A_type_that_grows_without_end_is_refused_with_its_chain(string source, string chain)
    {
        var refusal = Assert.Single(Errors(source));
        Assert.Equal("LYR-SEM0197", refusal.Code);
        Assert.Contains("does not end", refusal.Message);
        Assert.Contains(chain, refusal.Message);
        Assert.True(refusal.Message.Length < 600, $"{refusal.Message.Length} characters");
    }

    [Fact]
    public void An_inline_function_that_grows_is_refused_as_every_inline_recursion_is()
    {
        var refusal = Assert.Single(Errors("""
            inline fn mk<T>(x: T, n: int): void {
                if (n > 0) { mk<(T, T)>((x, x), n - 1); }
            }
            fn main(): void { mk("a", 2); }
            """));
        Assert.Equal("LYR-SEM0182", refusal.Code);
    }

    [Fact]
    public void A_large_type_a_program_writes_is_no_growth()
    {
        // Far past what real programs were counted to use: 400 elements, and 40 boxes in each other.
        var wide = "(" + string.Join(", ", Enumerable.Range(0, 400).Select(i => i.ToString())) + ")";
        var deep = "1";
        for (var i = 0; i < 40; i++) deep = $"W {{ v = {deep} }}";
        Assert.Empty(Errors($$"""
            struct W<T> { v: T, }
            fn take<T>(x: T): void { let _ = x; }
            fn main(): void {
                take({{wide}});
                take({{deep}});
            }
            """));
    }
}
