using Lyric5.Toolchain;

namespace Lyric5.Tests;

/// <summary>
/// A child process that does not redirect its standard input inherits the caller's. In a language
/// server that is the transport pipe with a read pending: the child — git, reading a package —
/// stalls until the client writes a byte, and the package it was reading counts as missing. Every
/// process the toolchain starts therefore gets a standard input of its own, except where handing
/// the caller's over is the point.
/// </summary>
public class ChildStdinGuardTests
{
    private static readonly string Root = RuntimeLayout.FindRoot(AppContext.BaseDirectory);

    /// <summary>The starts that inherit on purpose, by file: how many, and why.</summary>
    private static readonly Dictionary<string, (int Count, string Reason)> Inheriting = new(StringComparer.Ordinal)
    {
        ["src/Lyric5.Toolchain/CCompiler.cs"] =
            (2, "lyric run: RunInherited runs a program on the caller's own console, which includes its input, and"
                + " RunRelayed hands a file or a pipe on to a program without a console"),
        ["src/Lyric5/Program.Switch.cs"] =
            (1, "HandOn passes the whole command line to the toolchain of another version, input included"),
    };

    /// <summary>The text of a <c>new ProcessStartInfo</c> expression: from its keyword to the
    /// semicolon of its statement, outside every bracket.</summary>
    private static string Statement(string text, int start)
    {
        var depth = 0;
        for (var i = start; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '(' or '{' or '[': depth++; break;
                case ')' or '}' or ']': depth--; break;
                case ';' when depth <= 0: return text[start..i];
            }
        }
        return text[start..];
    }

    private static IEnumerable<(string File, int Line, bool Redirects)> Starts()
    {
        foreach (var path in Directory.EnumerateFiles(Path.Combine(Root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(Root, path).Replace(Path.DirectorySeparatorChar, '/');
            if (relative.Contains("/obj/", StringComparison.Ordinal) || relative.Contains("/bin/", StringComparison.Ordinal)) continue;
            var text = File.ReadAllText(path);
            for (var at = text.IndexOf("new ProcessStartInfo", StringComparison.Ordinal); at >= 0;
                 at = text.IndexOf("new ProcessStartInfo", at + 1, StringComparison.Ordinal))
            {
                var line = text.AsSpan(0, at).Count('\n') + 1;
                yield return (relative, line, Statement(text, at).Contains("RedirectStandardInput = true", StringComparison.Ordinal));
            }
        }
    }

    [Fact]
    public void Every_process_the_toolchain_starts_has_an_input_of_its_own_unless_it_is_listed()
    {
        var starts = Starts().ToList();
        Assert.NotEmpty(starts);

        var open = starts.Where(s => !s.Redirects).GroupBy(s => s.File).ToDictionary(g => g.Key, g => g.ToList());
        var unlisted = open.Where(o => !Inheriting.ContainsKey(o.Key) || o.Value.Count > Inheriting[o.Key].Count)
            .SelectMany(o => o.Value.Select(s => $"{s.File}:{s.Line}")).ToList();
        Assert.True(unlisted.Count == 0,
            "these start a process that inherits the caller's standard input; set RedirectStandardInput and close it, "
            + "or list the start with its reason: " + string.Join(", ", unlisted));

        var stale = Inheriting.Where(i => !open.TryGetValue(i.Key, out var found) || found.Count != i.Value.Count)
            .Select(i => i.Key).ToList();
        Assert.True(stale.Count == 0, "listed, but they no longer start a process that inherits: " + string.Join(", ", stale));
    }

    [Fact]
    public void The_guard_sees_a_start_that_inherits()
    {
        const string text = "var a = new ProcessStartInfo(\"x\") { RedirectStandardOutput = true };\nvar b = new ProcessStartInfo(\"y\") { RedirectStandardInput = true };";
        var first = Statement(text, text.IndexOf("new ProcessStartInfo", StringComparison.Ordinal));
        var second = Statement(text, text.LastIndexOf("new ProcessStartInfo", StringComparison.Ordinal));
        Assert.DoesNotContain("RedirectStandardInput = true", first);
        Assert.Contains("RedirectStandardInput = true", second);
    }
}
