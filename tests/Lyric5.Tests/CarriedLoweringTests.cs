using Lyric.Sema;
using Lyric5.Compiler;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// The probe for a build that stays in its process and goes on from the check of the one before:
/// the program is checked, an edit is taken in place (<c>IncrementalCheck.Apply</c>, as the editor's
/// server does), and the model is evaluated, lowered and written as C. That C must be the C of a
/// build that reads the edited sources from nothing. Where it is not, the tables a carried check
/// leaves are not what lowering reads, and a watching build cannot be made from the pieces there are.
/// </summary>
[Collection("console")]
public class CarriedLoweringTests
{
    private const string Main = """
        import std.os { args };
        import std.io { println };
        import app.util { twice };
        import app.shapes { Item };
        import app.calc { scale };

        fn main(): void {
            let n = args().length();
            let it = Item { n = n + 1 };
            let c = comptime scale(3);
            println(f"{twice(n)} {it.double()} {c}");
        }
        """;

    private static Dictionary<string, string> Start() => new()
    {
        ["lyric.toml"] = AppManifest,
        ["src/main.lyr"] = Main,
        ["src/util.lyr"] = "pub fn twice(n: int): int {\n    return n * 2;\n}\n",
        ["src/shapes.lyr"] = "pub struct Item { n: int }\n\nextend Item {\n    pub fn double(): int {\n        return this.n * 2;\n    }\n}\n",
        ["src/calc.lyr"] = "pub fn scale(n: int): int {\n    return n * 11;\n}\n",
    };

    [Fact]
    public void A_model_whose_check_was_carried_on_by_edits_lowers_to_the_C_of_a_fresh_build()
    {
        var files = Start();
        var root = Package(files.Select(f => (f.Key, f.Value)).ToArray());
        var project = Lyric5.Build.Project.ProgramsOf(root)![0];
        var first = Lyric5.Build.Pipeline.Check(project);
        Assert.True(first.Ok, "the program does not check");
        var model = first.Model!;
        var options = Lyric5.Build.Pipeline.CheckOptions(project);

        var edits = new (string What, Action<Dictionary<string, string>> Apply, string[] Changed)[]
        {
            ("a body", f => f["src/util.lyr"] = f["src/util.lyr"].Replace("n * 2", "n * 3"), ["src/util.lyr"]),
            ("a signature and its caller", f =>
            {
                f["src/util.lyr"] = "pub fn twice(n: int, k: int): int {\n    return n * 3 + k;\n}\n";
                f["src/main.lyr"] = f["src/main.lyr"].Replace("twice(n)", "twice(n, 10)");
            }, ["src/util.lyr", "src/main.lyr"]),
            ("a field and the place that builds it", f =>
            {
                f["src/shapes.lyr"] = f["src/shapes.lyr"].Replace("pub struct Item { n: int }", "pub struct Item { n: int, k: int }").Replace("this.n * 2", "this.n * 2 + this.k");
                f["src/main.lyr"] = f["src/main.lyr"].Replace("Item { n = n + 1 }", "Item { n = n + 1, k = 4 }");
            }, ["src/shapes.lyr", "src/main.lyr"]),
            ("the function a comptime value is computed by", f => f["src/calc.lyr"] = f["src/calc.lyr"].Replace("n * 11", "n * 12"), ["src/calc.lyr"]),
        };
        foreach (var (what, apply, changed) in edits)
        {
            apply(files);
            foreach (var path in changed) File.WriteAllText(Path.Combine(root, path), files[path]);
            var types = model.Types;
            foreach (var path in changed)
            {
                var name = "app." + Path.GetFileNameWithoutExtension(path);
                var module = model.Compilation.Modules.FirstOrDefault(m => m.FullName == name) ?? model.Compilation.Entry!;
                var applied = IncrementalCheck.Apply(model.Compilation, model.Binding, first.Diagnostics, types, module, files[path], "probe");
                Assert.True(applied.Done, $"{what}: the edit of {path} was not taken in place: {applied.Fallback}");
                types = applied.Types;
            }
            model = model with { Types = types };

            var carried = Lyric.Compiler.SourceCompiler.LowerChecked(model, first.Sources, first.Diagnostics.Fork(), options, warnings: true);
            Assert.True(carried.Ok && carried.Ir is not null, $"{what}: the carried model did not lower");
            var carriedC = CEmitter.Join(CEmitter.Emit(carried.Ir!, carried.Sources, Lyric5.Build.Pipeline.StdlibRoot, overflowChecks: true));

            var error = new StringWriter();
            var freshC = Lyric5.Build.Pipeline.EmitC(Lyric5.Build.Project.ProgramsOf(root)![0], Lyric5.Build.Pipeline.StdlibRoot, error);
            Assert.True(freshC is not null, $"{what}: the fresh build failed:\n{error}");
            Assert.True(freshC == carriedC, $"{what}: the C differs (carried {carriedC.Length} characters, fresh {freshC!.Length}); first difference at {Where(carriedC, freshC)}");
        }
    }

    [Fact]
    public void The_first_lowering_of_a_check_that_stopped_is_the_one_of_a_build_from_nothing()
    {
        var root = Package(Start().Select(f => (f.Key, f.Value)).ToArray());
        var project = Lyric5.Build.Project.ProgramsOf(root)![0];
        var options = Lyric5.Build.Pipeline.CheckOptions(project);
        var stopped = Lyric.Compiler.SourceCompiler.Lower(Lyric.Compiler.ScriptSource.FromDisk(project.Source, project.Module), options with { Carry = true });
        Assert.NotNull(stopped.Model);
        var carried = Lyric.Compiler.SourceCompiler.LowerChecked(stopped.Model!, stopped.Sources, stopped.Diagnostics.Fork(), options, warnings: false);
        var fresh = Lyric5.Build.Pipeline.Compile(project, TextWriter.Null);
        Assert.NotNull(fresh?.Ir);
        Assert.NotNull(carried.Ir);
        string[] Names(Lyric.Ir.IrModule ir) => [.. ir.Functions.Select(f => f.Name).Order(StringComparer.Ordinal)];
        var a = Names(carried.Ir!);
        var b = Names(fresh!.Ir!);
        Assert.True(a.SequenceEqual(b), $"carried only: {string.Join(", ", a.Except(b))}\nfresh only: {string.Join(", ", b.Except(a))}");
    }

    private static string Where(string a, string b)
    {
        var i = 0;
        while (i < a.Length && i < b.Length && a[i] == b[i]) i++;
        string Around(string s) => s.Substring(Math.Max(0, i - 60), Math.Min(160, s.Length - Math.Max(0, i - 60))).Replace("\n", "\\n");
        return $"{i}:\n  carried: {Around(a)}\n  fresh:   {Around(b)}";
    }
}
