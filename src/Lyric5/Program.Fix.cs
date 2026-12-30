using Lyric5.Build;
using Lyric5.Toolchain;

namespace Lyric5;

public static partial class Program
{
    /// <summary><c>fix</c> (spec 16 §6): the safe changes the findings suggest, made in the package's
    /// own files — the file's, for a file alone —; <c>--dry-run</c> prints them as a diff and writes
    /// nothing.</summary>
    private static int Fix(string[] args, LintArgs lints)
    {
        if (Verbs.Read(Verbs.Find("fix")!, args, Unknown, out var unread) is not { } parsed) return unread;
        if (parsed.Words.Count > 1) return Unknown($"'fix' takes one file, got '{parsed.Words[0]}' and '{parsed.Words[1]}'");
        if (parsed.Rest is not null) return Unknown("unknown option '--' for 'fix'");
        var file = parsed.Words.Count == 1 ? parsed.Words[0] : null;
        var from = parsed.Values.GetValueOrDefault("-C");
        var dryRun = parsed.Flags.Contains("--dry-run");
        if (parsed.Flags.Contains("--from-4"))
        {
            if (Lyric.Core.Rendering.RenderStyle.Current.Events is not null) return Unknown("'--json' does not go with '--from-4'");
            return FixFrom4(file, Path.GetFullPath(from ?? Directory.GetCurrentDirectory()), dryRun);
        }
        var nextEdition = parsed.Flags.Contains("--edition") ? Lyric.Resolver.Editions.FiveFour : null;
        if (nextEdition is not null && file is not null) return Unknown("'--edition' migrates a package: a file alone has no edition to set");
        var offline = parsed.Flags.Contains("--offline");
        var baseDirectory = Path.GetFullPath(from ?? Directory.GetCurrentDirectory());
        if (!Directory.Exists(baseDirectory))
        {
            Say.Error(Console.Error, "LYR-CLI0001", $"no such directory '{baseDirectory}'");
            return 2;
        }
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        static bool Under(string dir, string path, StringComparison comparison) =>
            path.StartsWith(Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison);
        List<Func<Lyric.Compiler.CompileResult>> checks = [];
        Func<Lyric.Compiler.CompileResult?>? together = null;
        // the package's modules under src/ and tests/ as one compilation: what a package with tests
        // is fixed by, so that they are not left behind, and what '--edition' migrates by, which
        // wants every module and each of them once
        Project? whole = null;
        Func<string, bool> ours;
        string root;
        string[] sourceRoots = [];
        // as check does, and once: what a build script writes into gen/ is there for every pass
        int? Scripts(Project project) => ProfileOf([], [], project.Manifest) is not { } profile
            ? 2
            : Pipeline.RunBuildScripts(project, profile, DisplayVersion(), Console.Error);
        try
        {
            if (file is not null)
            {
                file = Path.GetFullPath(file, baseDirectory);
                if (!File.Exists(file))
                {
                    Say.Error(Console.Error, "LYR-CLI0001", $"no such file '{file}'");
                    return 2;
                }
                var project = Project.ForFile(file, offline, locked: false) with { LintArgs = lints };
                if (Scripts(project) is { } stopped) return stopped;
                checks = [() => Pipeline.Check(project)];
                var manifest = project.Manifest;
                // what a script writes is its own, also where it is the file named
                ours = path => (manifest is null || !Under(manifest.GenRoot, path, comparison))
                    && (string.Equals(path, file, comparison) || manifest is not null && Under(manifest.SourceRoot, path, comparison));
                root = manifest?.Root ?? Path.GetDirectoryName(file)!;
            }
            else
            {
                if (Project.ProgramsOf(baseDirectory, offline, locked: false) is not { } package)
                {
                    Say.Error(Console.Error, "LYR-CLI0004", "no lyric.toml here or above", "lyric fix <file.lyr> fixes one file alone");
                    return 2;
                }
                if (Scripts(package[0] with { LintArgs = lints }) is { } stopped) return stopped;
                var programs = package.Select(p => p with { LintArgs = lints }).ToList();
                var manifest = programs[0].Manifest!;
                if (nextEdition is not null || HasTests(manifest.Root))
                    whole = Project.TestsOf(baseDirectory, offline)! with { LintArgs = lints, AsEdition = nextEdition };
                else
                {
                    checks = [.. Pipeline.ChecksOf(programs)];
                    together = () => Pipeline.ReadTogether(programs);
                }
                sourceRoots = [manifest.SourceRoot, Path.Combine(manifest.Root, "tests")];
                ours = path => Under(manifest.SourceRoot, path, comparison) || Under(Path.Combine(manifest.Root, "tests"), path, comparison);
                root = manifest.Root;
            }
        }
        catch (ManifestException refused)
        {
            Say.Manifest(Console.Error, refused);
            return refused.Exit;
        }
        catch (LibraryException library)
        {
            var manifest = library.Manifest;
            if (Scripts(Pipeline.PackageItself(library.Manifest, library.Graph, lints)) is { } stopped) return stopped;
            if (nextEdition is not null || HasTests(manifest.Root))
                whole = Project.TestsOf(baseDirectory, offline)! with { LintArgs = lints, AsEdition = nextEdition };
            else checks = [() => Pipeline.Check(library, lints)];
            sourceRoots = [manifest.SourceRoot, Path.Combine(manifest.Root, "tests")];
            ours = path => Under(manifest.SourceRoot, path, comparison) || Under(Path.Combine(manifest.Root, "tests"), path, comparison);
            root = manifest.Root;
        }
        if (whole is not null) checks = [() => TestRun.Check(whole)];
        if (nextEdition is null) return FixRun.Run(checks, ours, root, dryRun, Console.Out, Console.Error, together);

        // the package in the new edition first; only where that finds what the edition's own rules
        // do not say is it read as it stands too — what already fails there is not to be migrated
        Lyric.Compiler.CompileResult? first = TestRun.Check(whole!);
        if (whole!.Manifest!.Edition == Lyric.Resolver.Editions.Five
            && first.Diagnostics.Diagnostics.Any(d => d.Severity == Lyric.Core.Severity.Error
                                                      && d.Code is not ("LYR-SEM0246" or "LYR-SEM0247" or "LYR-SEM0019" or "LYR-SEM0156")))
        {
            var written = TestRun.Check(whole with { AsEdition = null });
            if (written.Diagnostics.Diagnostics.Any(d => d.Severity == Lyric.Core.Severity.Error))
            {
                written.Render(Console.Error);
                Console.Error.WriteLine("       Nothing changed: the package does not build in its own edition; fix that first");
                return 1;
            }
        }
        checks = [() =>
        {
            var result = first ?? TestRun.Check(whole);
            first = null;
            return result;
        }];

        // moving to the next edition takes the changes it asks for, which in any other run are
        // the reader's to decide
        var before = KeepsWritten(sourceRoots);
        var exit = FixRun.Run(checks, ours, root, dryRun, Console.Out, Console.Error, together,
            // what the edition asks for and nothing else: the rest stays for a run of 'fix' alone,
            // so that the migration reads as one
            (code, change) => change.Text == "mut " && code is "LYR-SEM0019" or "LYR-SEM0156"
                              || code is "LYR-SEM0247" && (change.Text == "mut " || change.Applicability == Lyric.Core.Applicability.Safe)
                              || change.Text is "keep " or " keep this" or "keep this " && code is "LYR-SEM0246");
        var after = KeepsWritten(sourceRoots);
        if (after.All > before.All)
            Console.Error.WriteLine($"       Added {after.All - before.All} 'keep', {after.Public - before.Public} of them in 'pub' signatures: "
                + "those are a promise to callers outside, worth reading");
        // the manifest last: with errors left the package stays in the edition it builds in
        if (dryRun)
            Console.Error.WriteLine($"       The edition is set to {nextEdition} once no error is left");
        else if (exit == 0)
            SetEdition(Path.Combine(root, "lyric.toml"), nextEdition);
        else
            Console.Error.WriteLine($"       The edition stays as it was while errors are left; "
                + $"write 'edition = \"{nextEdition}\"' under [package] yourself to see them in the editor");
        return exit;
    }

    private static bool HasTests(string root)
    {
        var tests = Path.Combine(root, "tests");
        return Directory.Exists(tests) && Directory.EnumerateFiles(tests, "*.lyr", SearchOption.AllDirectories).Any();
    }

    /// <summary>How many <c>keep</c> the sources under <paramref name="directories"/> say, and how
    /// many of them in a <c>pub</c> declaration.</summary>
    private static (int All, int Public) KeepsWritten(string[] directories)
    {
        var all = 0;
        var exported = 0;
        foreach (var path in directories.Where(Directory.Exists)
                     .SelectMany(directory => Directory.EnumerateFiles(directory, "*.lyr", SearchOption.AllDirectories)))
        {
            var sources = new Lyric.Core.SourceManager();
            var module = Lyric.Parsing.ParsedModule.Parse(sources, sources.AddVirtual(path, File.ReadAllText(path)),
                new Lyric.Core.DiagnosticEngine(sources));
            Count(module.Ast, false);
        }
        return (all, exported);

        void Count(Lyric.AST.Node node, bool isPublic)
        {
            isPublic |= node is Lyric.AST.FunctionDecl { Visibility: Lyric.AST.VisibilityWord.Pub }
                or Lyric.AST.InterfaceDecl { Visibility: Lyric.AST.VisibilityWord.Pub };
            var here = node switch
            {
                Lyric.AST.Param { IsKept: true } or Lyric.AST.LambdaParam { IsKept: true } => 1,
                Lyric.AST.FunctionDecl { Keeps.This: true } => 1,
                Lyric.AST.FunctionType type => type.Kept.Count(kept => kept),
                _ => 0,
            };
            all += here;
            if (isPublic) exported += here;
            foreach (var child in Lyric.AST.AstChildren.Of(node)) Count(child, isPublic);
        }
    }

    /// <summary>Writes the edition into <c>[package]</c>.</summary>
    private static void SetEdition(string manifest, string edition)
    {
        var before = File.ReadAllText(manifest);
        var newline = before.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var line = $"edition = \"{edition}\"";
        var lines = before.Split(newline).ToList();
        var table = lines.FindIndex(l => l.Trim() == "[package]");
        if (table < 0) return;
        var end = lines.FindIndex(table + 1, l => l.TrimStart().StartsWith('['));
        if (end < 0) end = lines.Count;
        var written = lines.FindIndex(table + 1, end - table - 1, l => l.TrimStart().StartsWith("edition", StringComparison.Ordinal));
        if (written >= 0) lines[written] = line;
        else
        {
            var at = end;
            while (at > table + 1 && lines[at - 1].Trim().Length == 0) at--;
            lines.Insert(at, line);
        }
        var after = string.Join(newline, lines);
        if (after != before) File.WriteAllText(manifest, after);
    }
}
