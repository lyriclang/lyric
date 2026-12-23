using Lyric.Core;
using Lyric.Parsing;
using Lyric.AST;
using System.Reflection;
using Lyric.Sema;

namespace Lyric.Tests.Sema;

/// <summary>
/// <see cref="AstChildren.Of"/> is the walk every pass of the compiler and the editor makes over the tree. A node that holds a node and is not
/// walked is a node nothing sees; this reads the whole library and the examples and says which are left out.
/// </summary>
public class AstChildrenCoverageTests
{
    // Left out on purpose: a back-pointer, quoted code (a template, no part of the program), and a cleanup the parser writes
    // that the block lists with its other defers.
    private static readonly HashSet<string> Intended =
    [
        "ExternSpec -> ExternBlock", "QuoteExpr -> BindingStmt", "QuoteExpr -> TailExprStmt", "BindingStmt -> DeferStmt",
    ];

    private static IEnumerable<Node> HeldBy(Node node)
    {
        foreach (var p in node.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.GetIndexParameters().Length != 0 || p.PropertyType == typeof(Span) || p.PropertyType == typeof(Span?)) continue;
            var value = p.GetValue(node);
            if (value is Node one) yield return one;
            else if (value is System.Collections.IEnumerable list and not string)
                foreach (var item in list)
                    if (item is Node n) yield return n;
        }
    }

    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    [Fact]
    public void Every_node_a_node_holds_is_one_the_walk_comes_to()
    {
        var root = RepoRoot();
        var files = Directory.EnumerateFiles(Path.Combine(root, "stdlib5"), "*.lyr", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "examples"), "*.lyr", SearchOption.AllDirectories)).ToList();
        Assert.NotEmpty(files);
        var missed = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var sm = new SourceManager();
            var de = new DiagnosticEngine(sm);
            var module = new Parser(sm, sm.AddVirtual(file, File.ReadAllText(file)), de).ParseModule();
            var stack = new Stack<Node>();
            stack.Push(module);
            while (stack.Count > 0)
            {
                var node = stack.Pop();
                var walked = AstChildren.Of(node).ToHashSet(ReferenceEqualityComparer.Instance);
                foreach (var held in HeldBy(node))
                    if (!walked.Contains(held) && !Intended.Contains(node.GetType().Name + " -> " + held.GetType().Name)) missed.TryAdd(node.GetType().Name + " -> " + held.GetType().Name, Path.GetFileName(file));
                foreach (var held in AstChildren.Of(node)) stack.Push(held);
            }
        }
        Assert.True(missed.Count == 0, "left out of the walk:\n" + string.Join("\n", missed.Select(m => $"{m.Key} (in {m.Value})")));
    }
}
