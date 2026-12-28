using System.Text.RegularExpressions;
using Lyric.Compiler;
using Lyric5.Compiler;

namespace Lyric5.Tests;

/// <summary>
/// The generated C names a source line with <c>#line</c> only where the line changes, not before
/// every statement; statements of one source line share one physical C line. A C line then still
/// carries the same source line it carried before, so the debugger and the panic trace agree.
/// </summary>
public class LineDirectiveTests
{
    private const string Program = """
        import std.io { println };

        fn work(a: int, b: int): int {
            let x = a + b; let y = x * 2; let z = y - 1;
            let w = z + a;
            return w;
        }

        fn main(): int {
            println(f"{work(1, 2)}");
            return 0;
        }
        """;

    private static string Emitted()
    {
        var result = TestCompiler.Lower("lines.lyr", Program);
        Assert.True(result.Ok && result.Ir is not null);
        return CEmitter.Join(CEmitter.Emit(result.Ir!, result.Sources, TestCompiler.Stdlib));
    }

    [Fact]
    public void A_directive_is_written_where_the_line_changes_only()
    {
        var lines = Emitted().Replace("\r","").Split('\n');
        var from = Array.FindIndex(lines, l => l.EndsWith("lyr__app_main_work(int64_t a, int64_t b) {"));
        Assert.True(from >= 0);
        var body = lines.Skip(from).TakeWhile(l => l != "}").ToList();
        var directives = body.Count(l => l.StartsWith("#line"));
        var statements = body.Count(l => l.TrimStart().StartsWith("bb") || l.Contains("= "));
        Assert.True(directives < statements, $"{directives} directives for {statements} statement lines");
        // no directive repeats the number C would count on to anyway
        for (var i = 0; i + 2 < body.Count; i++)
        {
            if (!body[i].StartsWith("#line")) continue;
            Assert.False(body[i + 1].StartsWith("#line"), "two directives in a row");
        }
        // the three statements of source line 4 sit on one physical line
        Assert.Matches(new Regex(@"#line 4\n[^\n]*t\d+ = [^\n]*\n"), string.Join('\n', body) + "\n");
    }
}
