using Lyric.Compiler;
using Lyric.Sema;
using Xunit.Abstractions;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

public class WatchMemoryTests(ITestOutputHelper output)
{
    [Fact]
    public void The_model_of_a_build_kept_in_its_process_does_not_grow_with_the_edits_taken_in_it()
    {
        var files = new Dictionary<string, string>
        {
            ["lyric.toml"] = AppManifest,
            ["src/main.lyr"] = "import std.io { println };\nimport app.util { twice };\n\nfn main(): void {\n    println(f\"{twice(3)}\");\n}\n",
            ["src/util.lyr"] = "pub fn twice(n: int): int {\n    return n * 2;\n}\n",
        };
        var root = Package(files.Select(f => (f.Key, f.Value)).ToArray());
        var project = Lyric5.Build.Project.ProgramsOf(root)![0];
        var options = Lyric5.Build.Pipeline.CheckOptions(project);
        var stopped = SourceCompiler.Lower(ScriptSource.FromDisk(project.Source, project.Module), options with { Carry = true });
        var model = stopped.Model!;
        long Heap() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); return GC.GetTotalMemory(true) / 1024; }
        var atStart = Heap();
        long afterTen = 0;
        var util = model.Compilation.Modules.First(m => m.FullName == "app.util");
        var types = model.Types;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 1; i <= 60; i++)
        {
            var text = $"pub fn twice(n: int): int {{\n    return n * {i + 2};\n}}\n";
            var applied = IncrementalCheck.Apply(model.Compilation, model.Binding, stopped.Diagnostics, types, util, text, "watch", warnings: false);
            Assert.True(applied.Done, applied.Fallback);
            types = applied.Types;
            model = model with { Types = types };
            var lowered = SourceCompiler.LowerChecked(model, stopped.Sources, stopped.Diagnostics.Fork(), options, warnings: true);
            Assert.NotNull(lowered.Ir);
            if (i == 10) afterTen = Heap();
            if (i == 60)
            {
                var afterAll = Heap();
                output.WriteLine($"after the check {atStart} KiB, after 10 edits {afterTen} KiB, after 60 {afterAll} KiB, {clock.ElapsedMilliseconds / i} ms per edit");
                // what an edit leaves behind would show in the heap by the sixtieth: the model is as large as it was, with a little for what the work leaves
                Assert.True(afterAll <= afterTen * 1.25 + 4096, $"the heap grew from {afterTen} to {afterAll} KiB over 50 edits");
            }
        }
    }
}
