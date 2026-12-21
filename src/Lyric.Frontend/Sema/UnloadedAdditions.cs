using System.Collections.Concurrent;
using Lyric.AST;
using Lyric.Core;
using Lyric.Parsing;

namespace Lyric.Sema;

/// <summary>
/// Which module adds which method to which kind of type, read from the files of modules the
/// program does not load. Asked only where a report is about to say that a type has no such
/// member and no module of the program explains it: the files of a directory are parsed then, once
/// per file and as long as the file does not change, and nothing of them enters the compilation.
/// A target is told by its name, or <c>[]</c> for an array, a view and the like — a hint for the
/// reader, not a proof that the block applies.
/// </summary>
internal static class UnloadedAdditions
{
    private sealed record FileFacts(DateTime Stamp, long Length, (string Method, string Target)[] Added);

    private static readonly ConcurrentDictionary<string, FileFacts> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The files of one directory tree that make up a program's limit on this question.</summary>
    private const int MostFiles = 400;

    /// <summary>The first module under <paramref name="directory"/> that is not <paramref name="loaded"/> and holds
    /// a public method named <paramref name="method"/> in a block on <paramref name="target"/>; its name is
    /// <paramref name="prefix"/> and the file's path under the directory, <c>lib</c> at the top being the prefix alone.</summary>
    public static string? Find(string directory, string prefix, string method, string target, Func<string, bool> loaded)
    {
        if (!Directory.Exists(directory)) return null;
        var seen = 0;
        foreach (var file in Directory.EnumerateFiles(directory, "*.lyr", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            if (++seen > MostFiles) return null;
            var relative = Path.GetRelativePath(directory, file)[..^".lyr".Length]
                .Replace(Path.DirectorySeparatorChar, '.').Replace(Path.AltDirectorySeparatorChar, '.');
            if (relative.Split('.').Any(s => s.Length == 0 || s[0] == '.' || s is "out" or "tests" or "__tests__")) continue;
            var module = relative == "lib" ? prefix : prefix + "." + relative;
            if (loaded(module)) continue;
            if (FactsOf(file).Added.Any(a => a.Method == method && a.Target == target)) return module;
        }
        return null;
    }

    /// <summary>How a type is told in <see cref="Find"/>: <c>[]</c> for an array or a view, else its name.</summary>
    public static string? TargetOf(TypeNode type, ExtendDecl block) => type switch
    {
        ArrayType => "[]",
        NamedType { Path.Length: 1 } named when block.Generics.All(g => g.Name != named.Path[0]) => named.Path[0],
        _ => null,
    };

    private static FileFacts FactsOf(string file)
    {
        var info = new FileInfo(file);
        if (Cache.TryGetValue(file, out var known) && known.Stamp == info.LastWriteTimeUtc && known.Length == info.Length) return known;
        var added = new List<(string, string)>();
        try
        {
            var sources = new SourceManager();
            var diagnostics = new DiagnosticEngine(sources);
            var parsed = ParsedModule.Parse(sources, sources.AddFromDisk(file), diagnostics);
            foreach (var block in parsed.Ast.Declarations.OfType<ExtendDecl>())
                if (TargetOf(block.Target, block) is { } target)
                    foreach (var method in block.Methods.Where(m => m.IsPublic))
                        added.Add((method.Name, target));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return Cache[file] = new FileFacts(info.LastWriteTimeUtc, info.Length, [.. added]);
    }
}
