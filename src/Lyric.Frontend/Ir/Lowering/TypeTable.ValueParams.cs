using Lyric.AST;
using Lyric.Core;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Ir.Lowering;

/// <summary>Value parameters below the checker: a declaration writes <c>T[N]</c> and
/// <c>Vec&lt;8&gt;</c>, and the instance says the numbers.</summary>
internal sealed partial class TypeTable
{
    /// <summary>The length of <c>T[N]</c> in the instance being lowered; <c>null</c> where the
    /// node names no value parameter.</summary>
    private int? ValueLength(ArrayType node)
    {
        if (node.LengthName is not { Path: [var name] } || _binding.Resolve(node) is not GenericParamSymbol) return null;
        if (_substitutions.Count > 0 && _substitutions.Peek().TryGetValue(name, out var given) && given is ValueArg value)
            return checked((int)value.Value);
        throw new InternalCompilationException($"the value of '{name}' is not known where 'T[{name}]' is lowered");
    }

    /// <summary>The value an argument is: a number, or a constant's name.</summary>
    private LyrType? ValueArgument(TypeNode node)
    {
        if (node is ValueTypeNode { Value: IntLiteralExpr literal }) return new ValueArg((long)literal.Value);
        if (node is not NamedType { IsArgument: true } named) return null;
        var constant = _binding.Resolve(named) switch
        {
            GlobalSymbol { Declaration: GlobalBindingDecl { Binding.IsConst: true } global } => global.Binding,
            GlobalSymbol { Declaration: StaticBindingDecl { Binding.IsConst: true } member } => member.Binding,
            LocalSymbol { Declaration: BindingStmt { IsConst: true } local } => local,
            _ => null,
        };
        return constant?.FoldedNumber is { } number ? new ValueArg(number) : null;
    }
}
