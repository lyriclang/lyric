using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using Lyric.AST;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Sema;

/// <summary>The containers a <see cref="TypeResult"/> keeps its per-module tables in, read by reflection: every table of
/// every container, each entry as the node it was filed by — the key itself, or the declaration of a key that is a symbol.</summary>
internal static class ResultContainers
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public static IEnumerable<(string Module, IReadOnlyList<(string Table, Node Node)> Entries)> Of(TypeResult result)
    {
        var index = typeof(TypeResult).GetField("_modules", Any)!.GetValue(result)!;
        var containers = (IEnumerable)index.GetType().GetMethod("InOrder", Any)!.Invoke(index, null)!;
        foreach (var container in containers)
        {
            var module = (ModuleSymbol?)container.GetType().GetProperty("Module", Any)!.GetValue(container);
            var entries = new List<(string, Node)>();
            foreach (var table in container.GetType().GetFields(Any).Where(f => !f.Name.StartsWith('<')))
                foreach (var entry in (IEnumerable)table.GetValue(container)!)
                {
                    var key = entry!.GetType() is { IsGenericType: true } t && t.GetGenericTypeDefinition() == typeof(KeyValuePair<,>)
                        ? t.GetProperty("Key")!.GetValue(entry)! : entry;
                    if (key is ITuple tuple) key = tuple[0]!;
                    if ((key as Node ?? (key as Symbol)?.Declaration) is { } node) entries.Add((table.Name, node));
                }
            yield return (module?.FullName ?? "", entries);
        }
    }

    /// <summary>Every entry of every table of every container, as the table, the key and the value the table holds for it (null for a set),
    /// to say whether a later check wrote the entry again.</summary>
    public static IEnumerable<(string Module, string Table, object Key, object? Value)> Held(TypeResult result)
    {
        var index = typeof(TypeResult).GetField("_modules", Any)!.GetValue(result)!;
        var containers = (IEnumerable)index.GetType().GetMethod("InOrder", Any)!.Invoke(index, null)!;
        foreach (var container in containers)
        {
            var module = (ModuleSymbol?)container.GetType().GetProperty("Module", Any)!.GetValue(container);
            foreach (var table in container.GetType().GetFields(Any).Where(f => !f.Name.StartsWith('<')))
                foreach (var entry in (IEnumerable)table.GetValue(container)!)
                {
                    var pair = entry!.GetType() is { IsGenericType: true } t && t.GetGenericTypeDefinition() == typeof(KeyValuePair<,>);
                    yield return (module?.FullName ?? "", table.Name,
                        pair ? entry.GetType().GetProperty("Key")!.GetValue(entry)! : entry,
                        pair ? entry.GetType().GetProperty("Value")!.GetValue(entry) : null);
                }
        }
    }
}
