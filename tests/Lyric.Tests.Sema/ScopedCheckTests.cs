using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Sema;

/// <summary>
/// A checker given a set of modules checks those and no others. Each of the program-wide passes of the checker is shown
/// with a module that makes it say something: it says it when the module is in the set, and not when only another is.
/// Five passes read tables a fresh result holds nothing of another module in: the flow analysis, the first loop of the inline check
/// (the references of the result), the expansion of inherited defaults, the probe of implicit blocks, and the asked conformances.
/// A result that is carried on holds the other modules' tables, so every pass is shown a second time: the whole program is checked, the
/// modules of the set are taken out of the result, and the checker that goes on says (to an engine of its own) only what lies in them.
/// </summary>
public class ScopedCheckTests
{
    internal static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    /// <summary>The module of each pass, and the code that pass gives it.</summary>
    internal static readonly (string Pass, string Source, string Code)[] Cases =
    [
        ("body", "fn f(): int { return \"s\"; }", "LYR-SEM0001"),
        ("bounds", "struct Sth { x: int }\ninterface Bad { type A :: [Sth]; }", "LYR-SEM0078"),
        ("answers_of_a_type", "interface Container { type Item; }\nstruct Box :: Container { v: int }", "LYR-SEM0128"),
        ("answers_of_a_block", "interface Container { type Item; }\nstruct Box { v: int }\nextend Box :: [Container] { }", "LYR-SEM0128"),
        ("words_of_a_block", "interface Show { fn s(): int; }\nstruct Box { v: int }\npub extend Box :: [Show] { fn s(): int { return 1; } }", "LYR-SEM0150"),
        ("coherence", "interface Show { fn s(): int; }\nstruct Box { v: int }\nextend Box :: [Show] { fn s(): int { return 1; } }\nextend Box :: [Show] { fn s(): int { return 2; } }", "LYR-SEM0133"),
        ("method_sets", "struct Box { x: int }\nextend Box { fn tag(): int { return 1; } }\nextend Box { fn tag(): int { return 2; } }", "LYR-SEM0121"),
        ("static_sets", "struct Box { x: int }\nextend Box { static let x = 1; }", "LYR-SEM0121"),
        ("inline_functions", "inline fn twice(): int { return 2; }\nfn g(): int { let f = twice; return 1; }", "LYR-SEM0183"),
        ("inline_shapes", "interface Walk { inline fn step(): int; }", "LYR-SEM0184"),
        ("flow", "fn f(): int { let x: int; return x; }", "LYR-SEM0018"),
    ];

    public static IEnumerable<object[]> Passes => Cases.Select(c => new object[] { c.Pass });

    internal static (Compilation Comp, DiagnosticEngine De, Dictionary<string, ModuleSymbol> Modules) Program()
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de) { ModuleLoader = StdlibLoader.ForRoot(Path.Combine(RepoRoot(), "stdlib5"), sm, de) };
        foreach (var (pass, source, _) in Cases)
            comp.AddModule(new Parser(sm, sm.AddVirtual(pass + ".lyr", source), de).ParseModule(), pass);
        comp.AddModule(new Parser(sm, sm.AddVirtual("main.lyr", "fn main(): void { }"), de).ParseModule(), "main");
        return (comp, de, comp.Modules.ToDictionary(m => m.FullName));
    }

    private static List<(string Module, string Code)> Said(string[]? scope, bool carriedOn = false)
    {
        var (comp, de, modules) = Program();
        IReadOnlySet<ModuleSymbol>? set = scope is null ? null : scope.Select(n => modules[n]).ToHashSet();
        var binding = comp.Resolve();
        if (carriedOn)
        {
            var whole = new TypeChecker(comp, binding, de).Check();
            foreach (var module in set!) whole.RemoveFrom(module);
            de = new DiagnosticEngine(comp.Sources);
            new TypeChecker(comp, binding, de, scope: set, continuing: whole).Check();
        }
        else new TypeChecker(comp, binding, de, scope: set).Check();
        var byFile = modules.Values.ToDictionary(m => comp.AstOf(m).Span.File, m => m.FullName);
        return de.Diagnostics.Where(d => d.Severity == Severity.Error && byFile.ContainsKey(d.Span.File))
            .Select(d => (byFile[d.Span.File], d.Code)).ToList();
    }

    [Fact]
    public void Without_a_set_every_pass_has_something_to_say()
    {
        var said = Said(null);
        foreach (var (pass, _, code) in Cases)
            Assert.Contains((pass, code), said);
    }

    [Theory]
    [MemberData(nameof(Passes))]
    public void A_pass_says_what_it_finds_in_a_module_of_the_set_and_in_no_other(string pass)
    {
        var code = Cases.Single(c => c.Pass == pass).Code;
        var said = Said([pass]);
        Assert.Contains((pass, code), said);
        Assert.DoesNotContain(said, s => s.Module != pass);
    }

    [Fact]
    public void A_module_that_says_nothing_leaves_every_pass_silent()
    {
        Assert.Empty(Said(["main"]));
    }

    [Theory]
    [MemberData(nameof(Passes))]
    public void A_pass_of_a_result_carried_on_says_what_it_finds_in_a_module_of_the_set_and_in_no_other(string pass)
    {
        var code = Cases.Single(c => c.Pass == pass).Code;
        var said = Said([pass], carriedOn: true);
        Assert.Contains((pass, code), said);
        Assert.DoesNotContain(said, s => s.Module != pass);
    }

    [Fact]
    public void A_module_that_says_nothing_leaves_every_pass_of_a_result_carried_on_silent()
    {
        Assert.Empty(Said(["main"], carriedOn: true));
    }

    /// <summary>What no pass of the set may touch: of every module out of the set, each entry of each table is still the one it was
    /// — the same key, and a value that is the same object — after the checker that goes on has finished.</summary>
    [Theory]
    [MemberData(nameof(Passes))]
    public void A_checker_that_goes_on_does_not_write_again_what_lies_outside_its_set(string pass)
    {
        var (comp, de, modules) = Program();
        var binding = comp.Resolve();
        var whole = new TypeChecker(comp, binding, de).Check();
        var set = new HashSet<ModuleSymbol> { modules[pass] };
        foreach (var module in set) whole.RemoveFrom(module);
        var before = ResultContainers.Held(whole).Where(e => e.Module != pass).ToList();
        new TypeChecker(comp, binding, new DiagnosticEngine(comp.Sources), scope: set, continuing: whole).Check();
        var after = ResultContainers.Held(whole).Where(e => e.Module != pass).ToList();

        Assert.NotEmpty(before);
        Assert.Equal(before.Count, after.Count);
        // nodes are records, equal where their text is: the entries are compared one by one, in the order the tables keep
        for (var i = 0; i < before.Count; i++)
        {
            var (module, table, key, value) = before[i];
            Assert.True(after[i].Module == module && after[i].Table == table && ReferenceEquals(after[i].Key, key), $"{module}.{table} lost an entry");
            Assert.True(value is null || (value.GetType().IsValueType ? Equals(value, after[i].Value) : ReferenceEquals(value, after[i].Value)),
                $"{module}.{table}: an entry outside the set was written again");
        }
    }
}
