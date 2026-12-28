using Lyric.AST;
using Lyric.Compiler;
using Lyric.Core;
using Lyric.Resolver;
using Lyric.Sema;
using Lyric5.Build;
using Lyric5.Compiler;

namespace Lyric5.Tests;

/// <summary>
/// A module taken out of a checked package and checked again leaves the package as it was — the proof of
/// <see cref="CheckAgainTests"/> at whole packages, for a module at the edge (nobody imports it), one that many import, and one with an
/// <c>extend</c> block, and for two taken out together. Verified in the C, the ordered lists, the table sizes, what was said,
/// and the places a recheck puts entries back to (<see cref="TypeResult.SeatBreaks"/> is <c>0</c>).
/// <c>LYRIC_PROOF_PACKAGES</c> adds packages: directories (and a program's name after a <c>|</c>) separated by <c>;</c>.
/// </summary>
public class PackageProofTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    /// <summary>The directory of the program: made once for the process, and written once, so that the test classes that open it at once never write
    /// a file another reads; the program's path is the same wherever it is asked, as the C it is in says. It goes when the process does.</summary>
    private static readonly Lazy<string> StdDir = new(() =>
    {
        var dir = Path.Combine(Path.GetTempPath(), "lyric5-tests", "proof-std-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } };
        return dir;
    });

    /// <summary>The program of the standard library: every module of it, for what the package imports.</summary>
    private static string StdPackage()
    {
        var dir = StdDir.Value;
        var modules = Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "stdlib5"), "*.lyr", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal);
        lock (StdDir) if (!File.Exists(Path.Combine(dir, "main.lyr")))
            File.WriteAllText(Path.Combine(dir, "main.lyr"), string.Concat(modules.Select(m => $"import std.{m};\n")) + "fn main(): void { }\n");
        return dir + "|main";
    }

    public static IEnumerable<object[]> Packages()
    {
        yield return [Path.Combine(RepoRoot(), "examples", "jsonserver")];
        yield return ["std"];
        foreach (var package in (Environment.GetEnvironmentVariable("LYRIC_PROOF_PACKAGES") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            yield return [package];
    }

    private sealed record Made(string C, string[] Lists, int SeatBreaks, string[] Modules);

    internal static Project OpenForTests(string package) => Open(package);

    /// <summary>The directory a package is in, and the program in it after a <c>|</c> when it has one.</summary>
    internal static string RootOf(string package) => (package == "std" ? StdPackage() : package).Split('|')[0];

    private static Project Open(string package)
    {
        if (package == "std") package = StdPackage();
        var (dir, bin) = package.Contains('|') ? (package[..package.IndexOf('|')], package[(package.IndexOf('|') + 1)..]) : (package, null);
        if (!File.Exists(Path.Combine(dir, "lyric.toml"))) return Project.ForFile(Path.Combine(dir, bin + ".lyr"), offline: true);
        var programs = Project.ProgramsOf(dir, offline: true)!;
        return bin is null ? programs[0] : programs.OrderBy(p => p.Name == bin ? 0 : 1).First(p => p.Name == bin || p.Module.EndsWith("." + bin));
    }

    private static string[] ListsOf(TypeResult types, DiagnosticEngine de) =>
    [
        string.Join("|", types.ComptimeSites.Select(s => $"{s.Span.File.Value}:{s.Span.Start}")),
        string.Join("|", types.Exports.Select(e => e.Symbol)),
        string.Join("|", types.CHeaderTypes.Select(t => t.Split('\n')[0])),
        string.Join("|", types.ReparsedRoots.Select(n => $"{n.Span.File.Value}:{n.Span.Start}")),
        string.Join("|", de.SortedSnapshot().Select(d => $"{d.Code}@{d.Span.File.Value}:{d.Span.Start}")),
        // the registry of block conformances is demand-driven: the passes after the check ask it questions in the order of the modules, so a program
        // checked in another order, or in part, has other entries in it that nothing reads (the lowering asks again); its size is not compared
        string.Join("|", types.OriginReport().Where(e => e.Key != "_blockConformances").OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}={e.Value.Entries}")),
    ];

    /// <summary>The modules of the package that are worth taking out, by what they are in the program: the first that nobody imports (the program's own entry is none of them),
    /// the one most imported, the first with an <c>extend</c> block.</summary>
    private static string[] Chosen(Compilation comp, string entry)
    {
        var own = comp.Modules.Where(m => !comp.IsCached(m) && m.FullName != entry).ToArray();
        var packageOwn = own.Where(m => !m.FullName.StartsWith("std.")).ToArray();
        if (packageOwn.Length >= 3) own = packageOwn;
        var imported = own.ToDictionary(m => m.FullName, _ => 0);
        foreach (var m in comp.Modules)
            foreach (var path in Compilation.AllImports(comp.AstOf(m)).Select(i => string.Join('.', i.Path)).Distinct())
                if (imported.ContainsKey(path) && path != m.FullName) imported[path]++;
        var leaf = own.Where(m => imported[m.FullName] == 0).Select(m => m.FullName).Order(StringComparer.Ordinal).FirstOrDefault();
        var many = own.OrderByDescending(m => imported[m.FullName]).ThenBy(m => m.FullName, StringComparer.Ordinal).First().FullName;
        var extending = own.Where(m => m.FullName != leaf && m.FullName != many && comp.AstOf(m).Declarations.OfType<ExtendDecl>().Any())
            .Select(m => m.FullName).Order(StringComparer.Ordinal).FirstOrDefault();
        return new[] { leaf, many, extending }.Where(n => n is not null).Select(n => n!).Distinct().ToArray();
    }

    private static Made Compile(string package, params string[] again)
    {
        var project = Open(package);
        string[]? lists = null, modules = null;
        var seatBreaks = 0;
        var counts = (Checked: 0, Total: 0);
        var options = Lyric5.Build.Pipeline.CheckOptions(project) with
        {
            CheckAgain = (comp, binding, de, types) =>
            {
                modules = Chosen(comp, project.Module);
                if (again.Length > 0)
                {
                    var set = again.Select(a => comp.Modules.Single(m => m.FullName == a)).ToArray();
                    foreach (var module in set) { types.RemoveFrom(module); de.TakeBack(module.FullName); }
                    var checker = new TypeChecker(comp, binding, de, scope: set.ToHashSet(), continuing: types);
                    types = checker.Check();
                    // the passes after the check are given back and run again over the whole program, as the editor's edit has them
                    Semantics.AfterTheCheckAgain(comp, binding, de, types, checker);
                }
                lists = ListsOf(types, de);
                seatBreaks = types.SeatBreaks;
                return types;
            },
        };
        var result = SourceCompiler.Lower(ScriptSource.FromDisk(project.Source, project.Module), options);
        var rendered = new StringWriter();
        result.Diagnostics.RenderText(rendered);
        Assert.True(result.Ir is not null, $"taken out and checked again: [{string.Join(", ", again)}]\n" + rendered);
        return new Made(CEmitter.Join(CEmitter.Emit(result.Ir!, result.Sources, options.StdlibRoot!)), lists!, seatBreaks, modules!);
    }

    /// <summary>The package with one module read again from edited text: the module's file given a last line, which no declaration of the module
    /// notices; the module is given its new tree, and checked alone with whatever pointed into it.</summary>
    // a comment written above the first declaration, but below the module's own documentation: a module without that is told so, and the text it says that of is the first lines
    private static string AfterTheDocumentation(string text)
    {
        var at = 0;
        while (at < text.Length)
        {
            var end = text.IndexOf('\n', at);
            if (end < 0) end = text.Length - 1;
            var line = text[at..(end + 1)].TrimStart('\uFEFF', ' ', '\t');
            if (!line.StartsWith("//!", StringComparison.Ordinal) && line.Trim().Length > 0) break;
            at = end + 1;
        }
        return text.Insert(at, "\n\n// edited\n");
    }

    private static (Made Made, string? Refused, int Checked, int Total) CompileEdited(string package, string module, bool top)
    {
        var project = Open(package);
        string[]? lists = null, modules = null;
        string? refused = null;
        var seatBreaks = 0;
        var counts = (Checked: 0, Total: 0);
        var options = Lyric5.Build.Pipeline.CheckOptions(project) with
        {
            CheckAgain = (comp, binding, de, types) =>
            {
                modules = Chosen(comp, project.Module);
                var m = comp.Modules.Single(x => x.FullName == module);
                var file = comp.AstOf(m).Span.File;
                var text = comp.Sources.GetText(file);
                var done = IncrementalCheck.Apply(comp, binding, de, types, m, top ? AfterTheDocumentation(text) : text + "\n// edited\n", "test");
                refused = done.Fallback;
                if (refused is not null) { lists = ListsOf(types, de); return types; }
                Assert.Empty(comp.StaleSymbols(m));
                types = done.Types;
                counts = (done.Checked, done.Total);
                lists = ListsOf(types, de);
                seatBreaks = types.SeatBreaks;
                return types;
            },
        };
        var result = SourceCompiler.Lower(ScriptSource.FromDisk(project.Source, project.Module), options);
        var rendered = new StringWriter();
        result.Diagnostics.RenderText(rendered);
        Assert.True(result.Ir is not null, $"edited: {module}\n" + rendered);
        return (new Made(CEmitter.Join(CEmitter.Emit(result.Ir!, result.Sources, options.StdlibRoot!)), lists!, seatBreaks, modules!), refused, counts.Checked, counts.Total);
    }

    [Theory]
    [MemberData(nameof(Packages))]
    public void A_module_given_a_last_line_is_replaced_in_place_and_leaves_the_package_as_it_was(string package)
    {
        var whole = Compile(package);
        var replaced = 0;
        foreach (var module in whole.Modules)
        {
            foreach (var top in new[] { false, true })
            {
                var (edited, refused, nChecked, nTotal) = CompileEdited(package, module, top);
                if (refused is not null) { output.WriteLine($"{module}: refused: {refused}"); continue; }
                replaced++;
                output.WriteLine($"{module}: checked {nChecked} of {nTotal}");
                Assert.True(nChecked <= nTotal / 2, $"{module}: {nChecked} of {nTotal}");
                Same(whole, edited, module + (top ? " (edited at the top)" : " (edited at the end)"), lines: !top);
            }
        }
        Assert.True(replaced > 0, "at least one of the chosen modules could be replaced in place");
    }

    // text added above the code moves the lines the C says it comes from: for such an edit the numbers of the #line marks are left out of the comparison
    private static string NoOffsets(string messages) => System.Text.RegularExpressions.Regex.Replace(messages, @"(@\d+):\d+", "$1");

    private static string NoLines(string c) => System.Text.RegularExpressions.Regex.Replace(c, @"#line \d+", "#line");

    private static void Same(Made whole, Made again, string what, bool lines = true)
    {
        Assert.True(again.SeatBreaks == 0, $"{what}: entries do not stand together ({again.SeatBreaks})");
        if ((lines ? whole.C != again.C : NoLines(whole.C) != NoLines(again.C)) && Environment.GetEnvironmentVariable("LYRIC_COST_OUT") is { } dump)
        {
            File.WriteAllText(Path.Combine(dump, "whole.c"), whole.C);
            File.WriteAllText(Path.Combine(dump, "again.c"), again.C);
        }
        Assert.True(lines ? whole.C == again.C : NoLines(whole.C) == NoLines(again.C), $"{what}: the C differs");
        for (var i = 0; i < whole.Lists.Length; i++)
        {
            // text added above the code moves where the messages stand: for such an edit they are compared by their codes and files
            if (!lines && i == 4 && NoOffsets(whole.Lists[i]) == NoOffsets(again.Lists[i])) continue;
            if (whole.Lists[i] == again.Lists[i]) continue;
            var (w, a) = (whole.Lists[i].Split('|'), again.Lists[i].Split('|'));
            var at = Enumerable.Range(0, Math.Min(w.Length, a.Length)).FirstOrDefault(k => w[k] != a[k], Math.Min(w.Length, a.Length));
            string Near(string[] l) => string.Join(" | ", l.Skip(Math.Max(0, at - 1)).Take(4));
            Assert.Fail($"{what}: list {i} differs ({w.Length} against {a.Length} entries) from entry {at}:\n whole: {Near(w)}\n again: {Near(a)}");
        }
    }

    [Theory]
    [MemberData(nameof(Packages))]
    public void Modules_of_a_package_taken_out_and_checked_again_leave_it_as_it_was(string package)
    {
        var whole = Compile(package);
        Assert.NotEmpty(whole.Modules);
        foreach (var module in whole.Modules) Same(whole, Compile(package, module), module);
        if (whole.Modules.Length >= 2) Same(whole, Compile(package, whole.Modules[0], whole.Modules[1]), string.Join("+", whole.Modules.Take(2)));
    }
}
