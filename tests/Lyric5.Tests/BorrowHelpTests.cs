using Lyric5.Build;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>LYR-SEM0246 offers both ways out as changes, and each of them compiles; an argument
/// of an interface of std is refused as one of the program's own is.</summary>
[Collection("console")]
public class BorrowHelpTests
{
    private const string Store = "class Store { var held: Slice<int>, }\n";
    private const string Main = "\nfn main(): void { }\n";

    private static Lyric.Compiler.CompileResult Check(string dir, string source)
    {
        File.WriteAllText(Path.Combine(dir, "src", "main.lyr"), source);
        return Pipeline.Check(Project.ForFile(Path.Combine(dir, "src", "main.lyr")));
    }

    private static string Dir() => Package(("lyric.toml", AppManifest + "edition = \"5.4\"\n"), ("src/main.lyr", Main));

    [Theory]
    [InlineData(Store + "fn f(s: Store, xs: Slice<int>): void { s.held = xs; }")]
    [InlineData(Store + "fn f(s: Store, xs: Slice<int>): void { s.held = xs[1..]; }")]
    [InlineData(Store + "struct W { var items: Slice<int>, }\nfn f(s: Store, w: W): void { s.held = w.items; }")]
    public void Each_way_out_of_a_kept_view_compiles(string source)
    {
        var dir = Dir();
        var whole = source + Main;
        var fixes = Check(dir, whole).Diagnostics.Diagnostics.Single(d => d.Code == "LYR-SEM0246").Notes!
            .Where(n => n.Fix is not null).Select(n => n.Fix!.Value).ToArray();

        Assert.Equal(["keep ", ".iter().toArray()"], fixes.Select(f => f.Text));
        foreach (var fix in fixes)
        {
            var changed = whole[..fix.Span.Start] + fix.Text + whole[fix.Span.End..];
            var errors = Check(dir, changed).Diagnostics.Diagnostics.Where(d => d.Severity == Lyric.Core.Severity.Error).ToArray();
            Assert.True(errors.Length == 0, changed + string.Join(" ", errors.Select(e => e.Code + " " + e.Message)));
        }
    }

    [Theory]
    [InlineData("fn show(d: Display): void { }\nfn f(xs: Slice<int>): void { show(xs); }")]
    public void A_borrowed_view_does_not_become_an_argument_of_an_interface_of_std(string source)
    {
        var codes = Check(Dir(), "import std.core { Display };\n" + source + Main).Diagnostics.Diagnostics
            .Where(d => d.Severity == Lyric.Core.Severity.Error).Select(d => d.Code).ToArray();

        Assert.Equal(["LYR-SEM0246"], codes);
    }

    [Fact]
    public void A_method_that_keeps_more_offers_keep_in_the_interface()
    {
        const string source = "interface Plain { fn put(row: Slice<int>): void; }\n"
            + "class K :: [Plain] { var held: ?Slice<int> = null, fn put(keep row: Slice<int>): void { this.held = row; } }" + Main;
        var dir = Dir();

        var fix = Check(dir, source).Diagnostics.Diagnostics.Single(d => d.Code == "LYR-SEM0246").Notes!.Single().Fix!.Value;
        var changed = source[..fix.Span.Start] + fix.Text + source[fix.Span.End..];

        Assert.Contains("fn put(keep row: Slice<int>): void; }", changed);
        Assert.DoesNotContain(Check(dir, changed).Diagnostics.Diagnostics, d => d.Severity == Lyric.Core.Severity.Error);
    }
}
