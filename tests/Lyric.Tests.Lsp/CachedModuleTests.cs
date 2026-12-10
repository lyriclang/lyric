using Lyric.Compiler;
using Lyric.Lsp.Analysis;
using Lyric.Lsp.Documents;
using Lyric.Parsing;

namespace Lyric.Tests.Lsp;

/// <summary>
/// What the editor's compiles do with modules taken from the standard library snapshot
/// (<see cref="StdlibCache"/>): a macro round in a package, and a global of such a module read from
/// user code.
/// </summary>
public sealed class CachedModuleTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lyric-lsp-cached-" + Guid.NewGuid().ToString("N")[..8]);
    private static readonly StdlibSeed Seed = StdlibSeed.Shared(Lyric5.Build.Pipeline.StdlibRoot);

    public CachedModuleTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "src"));
        File.WriteAllText(Path.Combine(_dir, "lyric.toml"), "[package]\nname = \"app\"\nversion = \"0.1.0\"\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        GC.SuppressFinalize(this);
    }

    private void Write(string module, string text) => File.WriteAllText(Path.Combine(_dir, "src", module + ".lyr"), text);

    /// <summary>The package analysis the server makes, with its cache of the standard library.</summary>
    private CompileResult Analyse()
    {
        var unit = PackageUnit.Find(Path.Combine(_dir, "src", "main.lyr"), out var refused);
        Assert.True(unit is not null, refused?.Text);
        var options = unit!.Options with
        {
            StdlibSeed = Seed,
            StdlibCache = new StdlibCache(),
            Lower = false,
            EditorBudget = AnalysisService.EditorBudget,
            SourceOverlay = new Dictionary<string, string>(DocumentUri.PathComparer),
        };
        return SourceCompiler.CheckProject(
            unit.Files.Select(f => ScriptSource.FromDisk(f.File, f.Module)).ToList(), options);
    }

    private static string[] Errors(CompileResult result) =>
        result.Diagnostics.SortedSnapshot().Where(d => d.Severity == Lyric.Core.Severity.Error)
            .Select(d => d.Code + " " + d.Message).ToArray();

    private static string MacroTools()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "examples", "macros", "src", "tools.lyr")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        // the example's retry and Builder macros; its formula macro is left out
        var lines = File.ReadAllLines(Path.Combine(dir!, "examples", "macros", "src", "tools.lyr"));
        return string.Join('\n', lines.Take(183)) + "\n";
    }

    [Fact]
    public void A_package_with_a_macro_site_is_analysed_with_the_standard_library_cache()
    {
        Write("tools", MacroTools());
        Write("main", "import app.tools { retry };\nfn main(): int {\n    var r = 0;\n    retry!(2) { r = 1; };\n    return r;\n}\n");

        var result = Analyse();

        Assert.Empty(Errors(result));
        Assert.NotNull(result.Model);
    }

    [Fact]
    public void A_constant_of_a_standard_library_type_has_its_type()
    {
        // A value of the error type fits everywhere and is never reported: the mismatch below is
        // the proof that the constant's type is int.
        Write("main", "import std.crypto { Sha256 };\nfn main(): int {\n    let s: string = Sha256.size;\n    return 0;\n}\n");

        var errors = Errors(Analyse());

        Assert.Contains(errors, e => e.StartsWith("LYR-SEM", StringComparison.Ordinal));
    }

    [Fact]
    public void A_module_level_constant_of_the_standard_library_has_its_type()
    {
        Write("main", "import std.core { profile };\nfn main(): int {\n    let s: int = profile;\n    return 0;\n}\n");

        var errors = Errors(Analyse());

        Assert.Contains(errors, e => e.StartsWith("LYR-SEM", StringComparison.Ordinal));
    }
}
