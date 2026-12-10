using Lyric.Compiler;
using Lyric5.Build;

namespace Lyric.Lsp.Analysis;

/// <summary>
/// A package as the editor analyses it: the nearest <c>lyric.toml</c> above a file, and every
/// module under its <c>src/</c> and <c>tests/</c> in one compilation — the compilation
/// <c>lyric test</c> reads, so the editor and the command line answer the same question.
///
/// <para>The graph is read the way a build reads it, with two differences: packages from git come
/// from the user's cache alone, and <c>lyric.lock</c> is left as it is. A keystroke fetches
/// nothing and writes nothing.</para>
/// </summary>
public sealed class PackageUnit
{
    /// <summary>What finds the package of a file: <see cref="Find"/>, or what a test puts in its place.</summary>
    public delegate PackageUnit? Finder(string path, out Refusal? refused);

    public const string ManifestName = "lyric.toml";
    public const string LockName = "lyric.lock";

    private readonly Manifest _manifest;

    private PackageUnit(Manifest manifest, string testRoot, IReadOnlyList<(string File, string Module)> files,
        CompilerOptions options)
    {
        _manifest = manifest;
        TestRoot = testRoot;
        Files = files;
        Options = options;
    }

    /// <summary>The directory of the manifest: the unit's key.</summary>
    public string Root => _manifest.Root;

    /// <summary>The package's manifest, as read.</summary>
    public Manifest Manifest => _manifest;

    public string ManifestFile => _manifest.File;

    public string SourceRoot => _manifest.SourceRoot;

    public string TestRoot { get; }

    /// <summary>The modules on disk, by file and module path.</summary>
    public IReadOnlyList<(string File, string Module)> Files { get; }

    /// <summary>What the unit is checked under, without the editor's buffers.</summary>
    public CompilerOptions Options { get; }

    /// <summary>Why a package could not be loaded, and where the fault is: the file the
    /// manifest's exception names — usually <c>lyric.toml</c> — at its line and column.</summary>
    /// <param name="Transient">The cause is the moment's — git did not finish in time, or is not
    /// there —, not the package's: asking again may succeed, so the refusal is not to be
    /// remembered.</param>
    public sealed record Refusal(string File, int Line, int Column, int EndLine, int EndColumn, string Code,
        string Message, bool Transient)
    {
        /// <summary>The refusal as one line of a log.</summary>
        public string Text => $"{File}:{Line}:{Column}: {Code}: {Message}";
    }

    /// <summary>
    /// The package of a file, or <c>null</c> where no manifest lies above it or the manifest cannot
    /// be loaded; <paramref name="refused"/> then says why, for a manifest that is there. The
    /// caller puts that on the file that is at fault, and does not analyse the file as if it stood
    /// alone: it would report the names of a dependency that could not be loaded as unknown, in a
    /// file that is not at fault.
    /// </summary>
    public static PackageUnit? Find(string path, out Refusal? refused)
    {
        refused = null;
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (directory is null || Project.FindManifest(directory) is null) return null;
        try
        {
            if (Project.TestsOf(directory, offline: true, write: false) is not { } tests) return null;
            var (files, options) = TestRun.PackageUnit(tests);
            return new PackageUnit(tests.Manifest!, tests.TestRoot!, files, options);
        }
        catch (ManifestException broken)
        {
            refused = new Refusal(broken.File, broken.Line, broken.Column, broken.EndLine, broken.EndColumn,
                broken.Code, broken.Message, broken.Transient);
            return null;
        }
    }

    /// <summary>The module path of a file of this package — under <c>src/</c> or <c>tests/</c> —,
    /// saved or not; <c>null</c> for any other file, which is not one of its modules.</summary>
    public string? ModuleOf(string path)
    {
        var full = Path.GetFullPath(path);
        if (!full.EndsWith(".lyr", StringComparison.Ordinal)) return null;
        if (Project.ModulePathOf(_manifest, full) is { } module) return module;
        return IsUnder(full, TestRoot) ? TestRun.TestModuleOf(_manifest, TestRoot, full) : null;
    }

    /// <summary>Whether the editor leaves a file as it is: a package read from git lives in the
    /// user's cache and is the same for every project, std is the toolchain's.</summary>
    public static bool IsReadOnly(string path)
    {
        var full = Path.GetFullPath(path);
        return IsUnder(full, Path.Combine(Lyric5.Toolchain.UserCache.Root, "git")) || IsUnder(full, Pipeline.StdlibRoot);
    }

    /// <summary>Whether a change to this file changes what the unit is: its manifest or its lock.</summary>
    public static bool IsManifest(string path) =>
        Path.GetFileName(path) is ManifestName or LockName;

    /// <summary>The module a file outside every package is: named after the file, as
    /// <c>lyric check</c> names it — its warnings are then the program's own, not a dependency's
    /// the lints keep quiet.</summary>
    public static string SingleFileModule(string path) => Path.GetFileNameWithoutExtension(path);

    /// <summary>The options a file outside every package is checked under: the file alone, with
    /// std, as <c>lyric check</c> checks it.</summary>
    public static CompilerOptions SingleFileOptions(string path)
    {
        var full = Path.GetFullPath(path);
        var stem = Path.GetFileNameWithoutExtension(full);
        return Pipeline.CheckOptions(new Project(full, stem, stem, Path.GetDirectoryName(full)!, null));
    }

    private static bool IsUnder(string full, string directory)
    {
        var relative = Path.GetRelativePath(directory, full);
        return !relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }
}
