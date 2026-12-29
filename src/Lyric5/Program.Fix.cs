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
        List<Func<Lyric.Compiler.CompileResult>> checks;
        // the package as it stands, for '--edition' from the first edition: what already fails
        // there is not to be migrated
        List<Func<Lyric.Compiler.CompileResult>> asWritten = [];
        Func<string, bool> ours;
        string root;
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
                checks = [() => Pipeline.Check(project)];
                var manifest = project.Manifest;
                ours = path => string.Equals(path, file, comparison) || manifest is not null && Under(manifest.SourceRoot, path, comparison);
                root = manifest?.Root ?? Path.GetDirectoryName(file)!;
            }
            else
            {
                if (Project.ProgramsOf(baseDirectory, offline, locked: false) is not { } package)
                {
                    Say.Error(Console.Error, "LYR-CLI0004", "no lyric.toml here or above", "lyric fix <file.lyr> fixes one file alone");
                    return 2;
                }
                var programs = package.Select(p => p with { LintArgs = lints, AsEdition = nextEdition }).ToList();
                checks = [.. programs.Select(p => (Func<Lyric.Compiler.CompileResult>)(() => Pipeline.Check(p)))];
                if (nextEdition is not null && programs[0].Manifest!.Edition == Lyric.Resolver.Editions.Five)
                    asWritten = [.. programs.Select(p => (Func<Lyric.Compiler.CompileResult>)(() => Pipeline.Check(p with { AsEdition = null })))];
                var manifest = programs[0].Manifest!;
                ours = path => Under(manifest.SourceRoot, path, comparison);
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
            checks = [() => Pipeline.Check(library, lints, nextEdition)];
            if (nextEdition is not null && library.Manifest.Edition == Lyric.Resolver.Editions.Five)
                asWritten = [() => Pipeline.Check(library, lints)];
            ours = path => Under(library.Manifest.SourceRoot, path, comparison);
            root = library.Manifest.Root;
        }
        if (nextEdition is null) return FixRun.Run(checks, ours, root, dryRun, Console.Out, Console.Error);

        foreach (var check in asWritten)
        {
            var result = check();
            if (!result.Diagnostics.Diagnostics.Any(d => d.Severity == Lyric.Core.Severity.Error)) continue;
            result.Render(Console.Error);
            Console.Error.WriteLine("       Nothing changed: the package does not build in its own edition; fix that first");
            return 1;
        }

        // moving to the next edition takes the changes it asks for, which in any other run are
        // the reader's to decide
        var exit = FixRun.Run(checks, ours, root, dryRun, Console.Out, Console.Error,
            (code, change) => change.Text == "mut " && code is "LYR-SEM0019" or "LYR-SEM0247" or "LYR-SEM0156");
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
