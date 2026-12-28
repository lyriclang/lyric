using System.Text.RegularExpressions;
using Lyric5.Compiler;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// A counted loop up to an array's own length proves its index: <c>xs[i]</c> in
/// <c>for (i in 0..xs.length())</c> needs no check, and no counted loop checks its own step for
/// overflow. The shape recognized is narrow, and every other one keeps its check — the checks are
/// what stands between a wrong index and a memory fault.
/// </summary>
[Collection("console")]
public class CountedLoopTests
{
    private const string Program = """
        fn sink(n: int): void { }

        // --- the shape that is proven ---
        fn fillParam(xs: int[]): void { for (i in 0..xs.length()) { xs[i] = 0; } }
        fn readParam(xs: int[]): void { for (i in 0..xs.length()) { sink(xs[i]); } }
        fn readLet(): void { let xs = [1, 2, 3]; for (i in 0..xs.length()) { sink(xs[i]); } }
        fn readVar(): void {
            var xs = [1, 2, 3];
            for (i in 0..xs.length()) { sink(xs[i]); }
            xs = [4];
        }
        fn bump(xs: int[]): void { for (i in 0..xs.length()) { xs[i] += 1; } }
        fn nested(xs: int[], ys: int[]): void {
            for (i in 0..xs.length()) { for (j in 0..ys.length()) { sink(xs[i] + ys[j]); } }
        }
        fn each(xs: int[]): void { for (x in xs) { sink(x); } }
        fn eachIndexed(xs: int[]): void { for (i in 0..3) { sink(i); } }

        // --- every other shape keeps its check ---
        fn reassigned(xs: int[], ys: int[]): void {
            var zs = xs;
            for (i in 0..zs.length()) { zs = ys; sink(zs[i]); }
        }
        fn another(xs: int[], ys: int[]): void { for (i in 0..xs.length()) { sink(ys[i]); } }
        fn otherLength(xs: int[], ys: int[]): void { for (i in 0..ys.length()) { sink(xs[i]); } }
        fn inclusive(xs: int[]): void { for (i in 0..=xs.length()) { sink(xs[i]); } }
        fn counted(xs: int[], n: int): void { for (i in 0..n) { sink(xs[i]); } }
        fn fromName(xs: int[], lo: int): void { for (i in lo..xs.length()) { sink(xs[i]); } }
        fn fromNegative(xs: int[]): void { for (i in -1..xs.length()) { sink(xs[i]); } }
        fn shifted(xs: int[]): void { for (i in 0..xs.length()) { sink(xs[i + 1]); } }
        fn place(&xs: int[]): void { for (i in 0..xs.length()) { sink(xs[i]); } }
        fn swap(&a: int[], b: int[]): void { a = b; }
        fn handedOut(xs: int[], ys: int[]): void {
            var zs = xs;
            for (i in 0..zs.length()) { swap(&zs, ys); sink(zs[i]); }
        }
        fn closure(xs: int[], ys: int[]): void {
            var zs = xs;
            let reset = () => { zs = ys; };
            for (i in 0..zs.length()) { reset(); sink(zs[i]); }
        }
        fn sliced(xs: int[]): void { for (i in 0..xs.length()) { sink(xs[i .. i + 1].length()); } }

        fn main(): void {
            var a = [1, 2, 3];
            var b = [4, 5, 6];
            fillParam(a); readParam(a); readLet(); readVar(); bump(a); nested(a, b); each(a); eachIndexed(a);
            reassigned(a, b); another(a, b); otherLength(a, b); inclusive(a); counted(a, 2);
            fromName(a, 1); fromNegative(a); shifted(a); place(&a); handedOut(a, b); closure(a, b); sliced(a);
        }
        """;

    private static string Emitted(string source)
    {
        var result = TestCompiler.Lower("loops.lyr", source);
        var rendered = new StringWriter();
        result.Diagnostics.RenderText(rendered);
        Assert.True(result.Ok && result.Ir is not null, rendered.ToString());
        return CEmitter.Join(CEmitter.Emit(result.Ir!, result.Sources, TestCompiler.Stdlib));
    }

    /// <summary>The C of one function of the program, from its head to its closing brace.</summary>
    private static string Function(string c, string name)
    {
        var head = Regex.Match(c, $@"^[^\n#]*\blyr__app_main_{name}\([^\n]*\) \{{\r?$", RegexOptions.Multiline);
        Assert.True(head.Success, $"no function {name}");
        var end = c.IndexOf("\n}", head.Index, StringComparison.Ordinal);
        return c.Substring(head.Index, end - head.Index);
    }

    private static int Count(string text, string what) => Regex.Matches(text, Regex.Escape(what)).Count;

    [Theory]
    [InlineData("fillParam")]
    [InlineData("readParam")]
    [InlineData("readLet")]
    [InlineData("readVar")]
    [InlineData("bump")]
    [InlineData("nested")]
    [InlineData("each")]
    public void The_counted_shape_has_no_index_check(string name)
    {
        var body = Function(Emitted(Program), name);
        Assert.Equal(0, Count(body, "LYR_CHECK_INDEX"));
    }

    [Theory]
    [InlineData("reassigned")]
    [InlineData("another")]
    [InlineData("otherLength")]
    [InlineData("inclusive")]
    [InlineData("counted")]
    [InlineData("fromName")]
    [InlineData("fromNegative")]
    [InlineData("shifted")]
    [InlineData("place")]
    [InlineData("handedOut")]
    [InlineData("closure")]
    public void Every_other_shape_keeps_its_index_check(string name)
    {
        var body = Function(Emitted(Program), name);
        Assert.True(Count(body, "LYR_CHECK_INDEX") >= 1, body);
    }

    /// <summary>No step of a counted loop adds one to a cursor at the top of its type: the sum is
    /// not checked, whatever the loop's shape. The only additions left are the program's own.</summary>
    [Theory]
    [InlineData("fillParam", 0)]
    [InlineData("readParam", 0)]
    [InlineData("each", 0)]
    [InlineData("eachIndexed", 0)]
    [InlineData("inclusive", 0)]
    [InlineData("counted", 0)]
    [InlineData("another", 0)]
    [InlineData("shifted", 1)]
    [InlineData("bump", 1)]
    [InlineData("nested", 1)]
    public void A_counted_loop_does_not_check_its_step(string name, int programsOwn)
    {
        var body = Function(Emitted(Program), name);
        Assert.Equal(programsOwn, Count(body, "LYR_CHECKED_ADD"));
    }

    /// <summary>What was not proven still stops a wrong index, and what was proven reads right.</summary>
    [Fact]
    public void A_loop_that_changes_its_array_still_panics_and_a_proven_one_reads_right()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };

            fn swap(&a: int[], b: int[]): void { a = b; }

            fn total(xs: int[]): int {
                var s = 0;
                for (i in 0..xs.length()) { s = s + xs[i]; }
                for (x in xs) { s = s + x; }
                return s;
            }

            fn shorter(xs: int[], ys: int[]): int {
                var zs = xs;
                var s = 0;
                for (i in 0..zs.length()) {
                    s = s + zs[i];
                    if (i == 1) { swap(&zs, ys); }
                }
                return s;
            }

            fn main(): void {
                var xs = [1, 2, 3];
                for (i in 0..xs.length()) { xs[i] += 10; }
                println(f"{total(xs)}");
                println(f"{shorter([1, 2, 3, 4], [5, 6, 7, 8])}");
                println(f"{shorter([1, 2, 3, 4], [5])}");
            }
            """));
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.True(exit == 0, error);
        var host = Lyric5.Toolchain.Target.Host;
        var exe = Path.Combine(dir, "out", "debug", host.Triple, "app" + host.ExecutableSuffix);
        var ran = Lyric5.Toolchain.ProcessRunner.Run(exe, [], TimeSpan.FromMinutes(1));
        Assert.Equal("72\n18\n", ran.Stdout.Replace("\r\n", "\n"));
        Assert.Equal(101, ran.ExitCode);
        Assert.Contains("index 2 out of bounds for length 1", ran.Stderr);
    }
}
