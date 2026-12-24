using System.Text;
using Lyric.AST;
using Lyric.Core;

namespace Lyric.Sema;

/// <summary>
/// A node as text: its kind and every public property, in a fixed order, but not the spans — so that two trees that differ only in
/// where they stand, or in the comments and layout between, are the same text. Written by reflection over the node records, because
/// the tree has some hundred kinds of node and a new one must not be one that a comparison forgets.
/// </summary>
public static class NodeText
{
    /// <summary>The whole tree.</summary>
    public static string Of(Node node) => Write(node, bodies: true);

    /// <summary>The tree with the bodies of functions left out (whether there is one is kept): the declarations of a module and what stands
    /// between them. Two modules with the same skeleton declare the same things in the same order, whatever their functions do.</summary>
    public static string Skeleton(Node node) => Write(node, bodies: false);

    /// <summary>Every node a node holds, by what it is: not by a list of the kinds that hold nodes, which a new kind would be missing from.
    /// In the order of <see cref="Of"/>.</summary>
    public static IEnumerable<Node> Children(Node node)
    {
        foreach (var property in Properties.GetOrAdd(node.GetType(), PropertiesOf))
        {
            var value = property.GetValue(node);
            if (value is Node one) yield return one;
            else if (value is System.Collections.IEnumerable list and not string)
                foreach (var item in list)
                    if (item is Node n) yield return n;
        }
    }

    private static System.Reflection.PropertyInfo[] PropertiesOf(Type t) =>
        t.GetProperties().Where(p => p.GetIndexParameters().Length == 0 && p.GetMethod is not null
                                     && p.PropertyType != typeof(Span) && p.PropertyType != typeof(Span?))
            .OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();

    /// <summary>Whether a function of the tree has a body other modules hold an expansion of: it is expanded where it is used, and what the
    /// use holds is made of the nodes of this body — <c>inline</c>, a macro, the default bodies that build on their conformer (the checker knows
    /// them; an interface's default that writes compile-time code counts whether or not it has).</summary>
    public static bool HasExpanded(Node tree, Func<FunctionDecl, bool> metaDefault)
    {
        var stack = new Stack<Node>();
        stack.Push(tree);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (n is FunctionDecl fn && IsExpanded(fn, metaDefault)) return true;
            if (n is InterfaceDecl i && i.Members.Any(m => m.Body is { } body && Write(body, bodies: true).Contains("Comptime", StringComparison.Ordinal))) return true;
            foreach (var c in Children(n)) stack.Push(c);
        }
        return false;
    }

    private static bool IsExpanded(FunctionDecl fn, Func<FunctionDecl, bool>? metaDefault = null) =>
        fn.IsInline || fn.IsMacro || metaDefault?.Invoke(fn) == true;

    private static string Write(Node node, bool bodies)
    {
        var sb = new StringBuilder();
        Tree(node, sb, new HashSet<object>(ReferenceEqualityComparer.Instance), bodies);
        return sb.ToString();
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, System.Reflection.PropertyInfo[]> Properties = new();

    private static void Tree(object? value, StringBuilder sb, HashSet<object> path, bool bodies)
    {
        switch (value)
        {
            case null: sb.Append('~'); return;
            case string str: sb.Append('"').Append(str.Length).Append(':').Append(str).Append('"'); return;
            case Span: return;
            case Array or System.Collections.IList:
                sb.Append('[');
                foreach (var item in (System.Collections.IEnumerable)value) { Tree(item, sb, path, bodies); sb.Append(','); }
                sb.Append(']');
                return;
            case Node node:
                // a node that holds its own declaration again (an extern block lists the functions it came with) is written once
                if (!path.Add(node)) { sb.Append('^'); return; }
                sb.Append(node.GetType().Name).Append('(');
                foreach (var property in Properties.GetOrAdd(node.GetType(), PropertiesOf))
                {
                    if (property.PropertyType == typeof(Span) || property.PropertyType == typeof(Span?)) continue;
                    sb.Append(property.Name).Append('=');
                    if (!bodies && node is FunctionDecl && property.Name == "Body") sb.Append(property.GetValue(node) is null ? "~" : "{}");
                    else Tree(property.GetValue(node), sb, path, bodies);
                    sb.Append(';');
                }
                sb.Append(')');
                path.Remove(node);
                return;
            case IFormattable f: sb.Append(f.ToString(null, System.Globalization.CultureInfo.InvariantCulture)); return;
            default: sb.Append(value); return;
        }
    }
}
