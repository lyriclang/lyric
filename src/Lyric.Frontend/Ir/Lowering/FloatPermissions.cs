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
    private readonly List<Span> _operations = [];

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
            if (module.Path is ["std", "simd"]) found.FindOperations(root);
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
        foreach (var list in found._functions.Values) list.Sort((a, b) => a.Start.CompareTo(b.Start));
        return found._functions.Count == 0 ? null : found;
    }

    /// <summary>The functions of <c>std.simd</c> that ARE an operation on vectors: the operators of
    /// <c>Vec</c>, its <c>sum</c> and its <c>product</c>. What they compute is their caller's
    /// arithmetic. Named one by one: a function std gains with vector arithmetic of its own computes
    /// as it permits, which without an <c>@Float</c> is as written.</summary>
    private void FindOperations(Node root)
    {
        var open = new Stack<Node>([root]);
        while (open.Count > 0)
        {
            var node = open.Pop();
            var (members, operators) = node switch
            {
                StructDecl { Name: "Vec" } s => (s.Members.OfType<FunctionDecl>(), false),
                ExtendDecl { Target: NamedType { Path: [.., "Vec"] } } e => (e.Methods,
                    e.Interfaces.Any(i => i is NamedType { Path: [.., "Add" or "Sub" or "Mul" or "Div" or "Neg"] })),
                _ => ([], false),
            };
            foreach (var member in members)
                if (member.Name is "sum" or "product" || (operators && member.Name is "add" or "sub" or "mul" or "div" or "neg"))
                    _operations.Add(member.Span);
            foreach (var child in AstChildren.Of(node))
                if (child is Decl and not FunctionDecl) open.Push(child);
        }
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

    /// <summary>The permissions of the function whose text holds <paramref name="span"/>: functions
    /// do not nest, so it is the last one that begins before it, or none.</summary>
    public FloatPermits At(Span span)
    {
        if (!_functions.TryGetValue(span.File, out var list)) return FloatPermits.None;
        int low = 0, high = list.Count - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (list[middle].Start <= span.Start) low = middle + 1;
            else high = middle - 1;
        }
        return high >= 0 && span.End <= list[high].End ? list[high].Permits : FloatPermits.None;
    }

    /// <summary>Whether a span lies in one of the functions that are a vector operation.</summary>
    public bool InOperation(Span span) =>
        _operations.Any(o => span.File == o.File && o.Start <= span.Start && span.End <= o.End);
}
