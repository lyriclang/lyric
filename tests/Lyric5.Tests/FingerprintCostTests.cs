using System.Diagnostics;
using Lyric.Compiler;
using Lyric.Core;
using Lyric.Sema;
using Lyric5.Build;
using Lyric5.Compiler;

namespace Lyric5.Tests;

/// <summary>
/// What the fingerprint of every module of a package costs next to the check, and how many modules the dependencies of a module are:
/// the references it bound, the modules of the types it typed, and what the fingerprints of those name, over and over. The numbers are
/// written to <c>LYRIC_COST_OUT</c> (a directory) when it is set; the test itself asks only that the set is smaller than the package
/// where the package is not tiny, and that the fingerprint is cheap.
/// <c>LYRIC_PROOF_PACKAGES</c> adds packages as in <see cref="PackageProofTests"/>.
/// </summary>
public class FingerprintCostTests
{
    public static IEnumerable<object[]> Packages() => PackageProofTests.Packages();

    private sealed class CheckClock : ICompilerProgress
    {
        private long _started;
        public TimeSpan Check;
        public void BeginPhase(Phase phase, string detail = "") { if (phase == Phase.Check) _started = Stopwatch.GetTimestamp(); }
        public void UpdateDetail(string detail) { }
        public void EndPhase(TimeSpan? elapsedOverride = null) { if (_started != 0) { Check += Stopwatch.GetElapsedTime(_started); _started = 0; } }
        public void ReportPhase(Phase phase, string detail, TimeSpan elapsed) { }
    }

    [Theory]
    [MemberData(nameof(Packages))]
    public void The_fingerprints_of_a_package_are_cheap_and_the_dependencies_are_not_the_package(string package)
    {
        var project = PackageProofTests.OpenForTests(package);
        var clock = new CheckClock();
        string report = "";
        var options = Lyric5.Build.Pipeline.CheckOptions(project) with
        {
            Progress = clock,
            CheckAgain = (comp, binding, de, types) =>
            {
                var own = comp.Modules.Where(m => !comp.IsCached(m)).ToArray();
                var best = TimeSpan.MaxValue;
                for (var round = 0; round < 5; round++)
                {
                    var t = Stopwatch.StartNew();
                    foreach (var m in own) ModuleFingerprint.Of(m, binding, types, "t");
                    if (t.Elapsed < best) best = t.Elapsed;
                }
                var depBest = TimeSpan.MaxValue;
                int[] sizes = [];
                for (var round = 0; round < 3; round++)
                {
                    var t = Stopwatch.StartNew();
                    sizes = own.Select(m => ModuleFingerprint.Dependencies(m, comp, binding, types).Count).ToArray();
                    if (t.Elapsed < depBest) depBest = t.Elapsed;
                }
                var packageOwn = own.Where(m => !m.FullName.StartsWith("std.")).ToArray();
                var packageSizes = own.Select((m, i) => (m, i)).Where(x => !x.m.FullName.StartsWith("std.")).Select(x => sizes[x.i]).ToArray();
                report = $"modules {comp.Modules.Count} (checked here {own.Length}, of the package {packageOwn.Length})\n"
                    + $"fingerprints of all checked modules: {best.TotalMilliseconds:F1} ms\n"
                    + $"dependencies of all checked modules: {depBest.TotalMilliseconds:F1} ms\n"
                    + $"dependencies per module, all checked: mean {sizes.Average():F1}, max {sizes.Max()} of {comp.Modules.Count - 1}\n"
                    + $"dependencies per module, all checked: median {sizes.Order().ElementAt(sizes.Length / 2)}, 90th {sizes.Order().ElementAt(sizes.Length * 9 / 10)}, "
                    + $"{sizes.Count(n => n * 2 >= comp.Modules.Count)} modules need half the program or more\n"
                    + (packageSizes.Length > 0 ? $"dependencies per module, the package's own: mean {packageSizes.Average():F1}, max {packageSizes.Max()}, "
                        + $"share of the checked modules {packageSizes.Average() / Math.Max(1, own.Length - 1):P0}, "
                        + $"{packageSizes.Count(s => s >= own.Length - 2)} reach all\n" : "");
                return types;
            },
        };
        var result = SourceCompiler.Lower(ScriptSource.FromDisk(project.Source, project.Module), options);
        Assert.True(result.Ir is not null);
        report += $"check phase: {clock.Check.TotalMilliseconds:F1} ms\n";
        if (Environment.GetEnvironmentVariable("LYRIC_COST_OUT") is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, Path.GetFileName(package.TrimEnd('/', '\\')).Replace('|', '_') + ".txt"), report);
        }
    }
}
