using Lyric.Core;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Sema;

/// <summary>
/// What a module's check says has the module as its home. A module taken out of a checked result takes its diagnostics back
/// with it, and the checker that goes on says them again: what comes out is what the whole check said, and what the other
/// modules said is not touched.
/// </summary>
public class DiagnosticHomeTests
{
    private static string[] Rendered(DiagnosticEngine de) =>
        de.SortedSnapshot().Select(d => $"{d.Code} {d.Span.File.Value}:{d.Span.Start} {d.Message}").ToArray();

    [Fact]
    public void A_diagnostic_is_kept_with_the_module_whose_check_said_it()
    {
        var (comp, de, modules) = ScopedCheckTests.Program();
        new TypeChecker(comp, comp.Resolve(), de).Check();
        var byFile = modules.Values.ToDictionary(m => comp.AstOf(m).Span.File, m => m.FullName);
        var homed = 0;
        for (var i = 0; i < de.Count; i++)
        {
            var d = de.Diagnostics[i];
            if (d.Severity != Severity.Error || !byFile.TryGetValue(d.Span.File, out var module)) continue;
            Assert.Equal(module, de.HomeAt(i));
            homed++;
        }
        Assert.Equal(ScopedCheckTests.Cases.Length, homed);
    }

    [Theory]
    [MemberData(nameof(ScopedCheckTests.Passes), MemberType = typeof(ScopedCheckTests))]
    public void A_module_taken_out_takes_its_diagnostics_and_says_them_again(string pass)
    {
        var (comp, de, modules) = ScopedCheckTests.Program();
        var binding = comp.Resolve();
        var whole = new TypeChecker(comp, binding, de).Check();
        var said = Rendered(de);
        var others = de.Diagnostics.Where((_, i) => de.HomeAt(i) != pass).ToArray();
        var module = modules[pass];

        whole.RemoveFrom(module);
        var taken = de.TakeBack(pass);
        Assert.True(taken > 0, "the module said something");
        Assert.Equal(others, de.Diagnostics);      // nothing else was touched, in the same order
        Assert.DoesNotContain(Enumerable.Range(0, de.Count), i => de.HomeAt(i) == pass);

        new TypeChecker(comp, binding, de, scope: new HashSet<ModuleSymbol> { module }, continuing: whole).Check();
        Assert.Equal(said, Rendered(de));
    }

    [Fact]
    public void Every_module_taken_out_at_once_says_again_what_the_whole_check_said()
    {
        var (comp, de, modules) = ScopedCheckTests.Program();
        var binding = comp.Resolve();
        var whole = new TypeChecker(comp, binding, de).Check();
        var said = Rendered(de);
        var set = ScopedCheckTests.Cases.Select(c => modules[c.Pass]).ToHashSet();
        foreach (var module in set) { whole.RemoveFrom(module); de.TakeBack(module.FullName); }
        Assert.Empty(de.Diagnostics.Where(d => d.Severity == Severity.Error));
        new TypeChecker(comp, binding, de, scope: set, continuing: whole).Check();
        Assert.Equal(said, Rendered(de));
    }

    [Fact]
    public void A_diagnostic_two_modules_say_has_both_and_goes_when_neither_does()
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var id = sm.AddVirtual("x.lyr", "let x = 1;");
        string? now = null;
        de.HomeOf = () => now;
        void Say(string? module, string code) { now = module; de.Report(code, Severity.Error, new Span(id, 0, 1), "said"); }

        Say("a", "LYR-X1");
        Say("b", "LYR-X1");     // the same, at the same place: once, with two homes
        Say("a", "LYR-X2");
        Say(null, "LYR-X3");    // outside any module's check
        Say("a", "LYR-X3");
        Assert.Equal(3, de.Count);
        Assert.Equal(["a", "b"], de.HomesAt(0));

        Assert.Equal(1, de.TakeBack("a"));          // X2 was only a's; X1 stays for b; X3 stays, nobody's
        Assert.Equal(["LYR-X1", "LYR-X3"], de.Diagnostics.Select(d => d.Code));
        Assert.Equal(["b"], de.HomesAt(0));
        Assert.Equal(1, de.TakeBack("b"));
        Assert.Equal(["LYR-X3"], de.Diagnostics.Select(d => d.Code));
        Assert.Equal(0, de.TakeBack("a"));
    }
}
