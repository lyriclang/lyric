using Lyric.AST;
using Lyric.Core;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Ir.Lowering;

/// <summary>
/// Which float permissions stand where in the source. A permission covers the operations written in
/// a function, its lambdas with them, so it is asked of an operation's own place in the text: a
/// body set in place brings its own, and a lifted lambda has its function's.
/// </summary>
internal sealed class FloatPermissions
{
    private readonly Dictionary<FileId, List<(int Start, int End, FloatPermits Permits)>> _functions = [];
    private readonly HashSet<FileId> _std = [];

    /// <param name="compilation">The modules of the program.</param>
    /// <param name="types">Which struct or interface an attribute names.</param>
    /// <param name="byDefault">Whether a module belongs to the package the profile's
    /// <c>fastMath</c> speaks of.</param>
    public static FloatPermissions? Of(Compilation compilation, TypeResult types, Func<ModuleSymbol, bool>? byDefault)
    {
        var floats = compilation.FindModule(["std", "core"])?.Members.LookupLocal("Float");
        var found = new FloatPermissions();
        var open = new Stack<Node>();
        foreach (var module in compilation.Modules)
        {
            if (module.Declaration is not { } root) continue;
            var std = module.Path is ["std", ..];
            if (std) found._std.Add(root.Span.File);
            var own = !std && byDefault?.Invoke(module) == true;
            open.Push(root);
            while (open.Count > 0)
            {
                var node = open.Pop();
                if (node is not FunctionDecl function)
                {
                    foreach (var child in AstChildren.Of(node))
                        if (child is Decl) open.Push(child);
                    continue;
                }
                var written = function.Attributes.FirstOrDefault(a => a.Cases is not null
                    && ReferenceEquals(types.RefOf(a), floats));
                var permits = written is null ? (own ? FloatPermits.All : FloatPermits.None) : Named(written.Cases!);
                if (permits == FloatPermits.None) continue;
                if (!found._functions.TryGetValue(function.Span.File, out var list))
                    found._functions[function.Span.File] = list = [];
                list.Add((function.Span.Start, function.Span.End, permits));
            }
        }
        return found._functions.Count == 0 ? null : found;
    }

    private static FloatPermits Named(string[] cases)
    {
        var permits = FloatPermits.None;
        foreach (var name in cases)
            permits |= name switch
            {
                "reassociate" => FloatPermits.Reassociate,
                "fuse" => FloatPermits.Fuse,
                "reciprocal" => FloatPermits.Reciprocal,
                _ => FloatPermits.None,
            };
        return permits;
    }

    public FloatPermits At(Span span)
    {
        if (_functions.TryGetValue(span.File, out var list))
            foreach (var (start, end, permits) in list)
                if (start <= span.Start && span.End <= end) return permits;
        return FloatPermits.None;
    }

    /// <summary>Whether a span lies in the standard library, whose vector operations are their
    /// caller's arithmetic.</summary>
    public bool InStd(Span span) => _std.Contains(span.File);
}
