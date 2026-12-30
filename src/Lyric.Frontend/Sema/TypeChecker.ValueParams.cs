using Lyric.AST;
using Lyric.Core;
using Lyric.Resolver;

namespace Lyric.Sema;

/// <summary>Value parameters, <c>const N: int</c>: the arguments they take and the places a value
/// stands where a type would.</summary>
public sealed partial class TypeChecker
{
    /// <summary>The value a name in an argument list stands for, where it names a constant;
    /// <c>null</c> where it names something else.</summary>
    private LyrType? ConstantArgument(NamedType n, SymbolTable scope)
    {
        if (!n.IsArgument || n.TypeArguments.Length != 0) return null;
        // a declaration's argument the resolver has read already
        var read = _binding.Resolve(n) as Symbol is GlobalSymbol or LocalSymbol ? _binding.Resolve(n) : null;
        var symbol = read ?? scope.Lookup(n.Path[0]) ?? _binding.Resolve(n);
        if (symbol is ImportBindingSymbol first) symbol = first.Target;
        for (var i = 1; i < n.Path.Length && symbol is not null && read is null; i++)
        {
            symbol = symbol switch
            {
                ModuleSymbol module => module.Members.LookupLocal(n.Path[i]),
                TypeSymbol type => type.Members.LookupLocal(n.Path[i]),
                _ => null,
            };
            if (symbol is ImportBindingSymbol import) symbol = import.Target;
        }
        var constant = symbol switch
        {
            GlobalSymbol { Declaration: GlobalBindingDecl { Binding.IsConst: true } global } => global.Binding,
            GlobalSymbol { Declaration: StaticBindingDecl { Binding.IsConst: true } member } => member.Binding,
            LocalSymbol { Declaration: BindingStmt { IsConst: true } local } => local,
            _ => null,
        };
        if (constant is null)
            return symbol is GlobalSymbol or LocalSymbol
                ? Report(n.Span, "LYR-SEM0245",
                    $"'{string.Join('.', n.Path)}' is no 'const': a value argument is known when the program is compiled")
                : null;
        _result.BindRef(n, symbol!);
        if (_binding.Resolve(n) is null) _binding.Bind(n, symbol!);
        return constant.FoldedNumber is { } value
            ? new ValueArg(value)
            : Report(n.Span, "LYR-SEM0245",
                $"'{constant.Name}' cannot be a value argument yet: its value has to be written as a number, "
                + "or as arithmetic over such constants");
    }

    /// <summary>An array literal where <c>T[N]</c> is asked says <c>N</c> by its elements, and
    /// by the first of them <c>T</c> where nothing else has.</summary>
    private void InferFromLiteral(LyrType parameter, Expr argument,
        Dictionary<GenericParamSymbol, LyrType> map, SymbolTable scope)
    {
        if (parameter is not InlineArrayOf { Param: { } length } inline
            || argument is not ArrayLitExpr { Elements.Length: > 0 } literal) return;
        map.TryAdd(length, new ValueArg(literal.Elements.Length));
        if (HasOpenParam(inline.Element, map))
            UnifyInfer(inline.Element, CheckExpr(literal.Elements[0], scope, null), map, literal.Elements[0].Span);
    }

    /// <summary>The written arguments in the order of the parameters: a named one stands at its
    /// parameter, and what is not written is a placeholder.</summary>
    private TypeNode[] InOrder(string owner, GenericParamSymbol[] generics, TypeNode[] written, Span at)
    {
        if (!written.Any(a => a is NamedArgumentNode)) return written;
        var slots = new TypeNode?[generics.Length];
        var next = 0;
        var named = false;
        foreach (var argument in written)
        {
            if (argument is not NamedArgumentNode { Name: var name } given)
            {
                if (named)
                    _de.Report("LYR-SEM0245", Severity.Error, argument.Span, "an argument without a name stands before the named ones");
                else if (next < slots.Length) slots[next++] = argument;
                continue;
            }
            named = true;
            var i = Array.FindIndex(generics, g => g.Name == name && g.ValueType is not null);
            if (i < 0)
                _de.Report("LYR-SEM0245", Severity.Error, given.Span, $"'{owner}' has no value parameter '{name}'");
            else if (slots[i] is not null)
                _de.Report("LYR-SEM0245", Severity.Error, given.Span, $"the value of '{name}' is given twice");
            else slots[i] = given.Value;
        }
        return slots.Select(slot => slot ?? new NamedType(["_"], [], at) { NameSpan = at, IsArgument = true }).ToArray();
    }

    // a written type keeps the names beside its arguments: those of value parameters travel with them from here
    private static TypeNode[] WithValueNames(GenericParamSymbol[] generics, NamedType written)
    {
        if (written.ArgumentNames is not { } names) return written.TypeArguments;
        return written.TypeArguments.Select((a, i) =>
            names[i] is { } name && generics.Any(g => g.Name == name && g.ValueType is not null)
                ? new NamedArgumentNode(name, a, a.Span) : a).ToArray();
    }

    /// <summary>The count of <c>[x] * n</c> where it is fixed when compiling: a number, arithmetic
    /// over numbers and constants, or a value parameter by itself; <c>null</c> otherwise.</summary>
    private (long Number, GenericParamSymbol? Parameter)? FixedCount(Expr count, SymbolTable scope)
    {
        if (CountNamed(count, scope) is GenericParamSymbol { ValueType: not null } parameter) return (0, parameter);
        return FixedNumber(count, scope) is { } number ? (number, null) : null;
    }

    private Symbol? CountNamed(Expr named, SymbolTable scope)
    {
        var symbol = named switch
        {
            IdentifierExpr id => scope.Lookup(id.Name),
            MemberExpr member => CountNamed(member.Target, scope) switch
            {
                ModuleSymbol module => module.Members.LookupLocal(member.Member),
                TypeSymbol type => type.Members.LookupLocal(member.Member),
                _ => null,
            },
            _ => null,
        };
        return symbol is ImportBindingSymbol import ? import.Target : symbol;
    }

    private long? FixedNumber(Expr expr, SymbolTable scope)
    {
        switch (expr)
        {
            case IntLiteralExpr literal:
                return literal.Value <= long.MaxValue ? (long)literal.Value : null;
            case UnaryExpr { Operator: UnaryOp.Neg } negated:
                return FixedNumber(negated.Operand, scope) is { } value && value != long.MinValue ? -value : null;
            case BinaryExpr { Operator: BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Div } binary:
                if (FixedNumber(binary.Left, scope) is not { } left || FixedNumber(binary.Right, scope) is not { } right) return null;
                try
                {
                    return checked(binary.Operator switch
                    {
                        BinaryOp.Add => left + right,
                        BinaryOp.Sub => left - right,
                        BinaryOp.Mul => left * right,
                        _ => left / right,
                    });
                }
                catch (ArithmeticException) { return null; }
            default:
                return CountNamed(expr, scope) switch
                {
                    GlobalSymbol { Declaration: GlobalBindingDecl { Binding: { IsConst: true } global } } => global.FoldedNumber,
                    GlobalSymbol { Declaration: StaticBindingDecl { Binding: { IsConst: true } member } } => member.FoldedNumber,
                    LocalSymbol { Declaration: BindingStmt { IsConst: true } local } => local.FoldedNumber,
                    _ => null,
                };
        }
    }

    /// <summary>The first arithmetic in a fixed count that leaves its own type: the program would
    /// panic there, so it is no count.</summary>
    private (Span Span, string Type)? CountOverflow(Expr expr, SymbolTable scope)
    {
        if (expr is UnaryExpr unary) return CountOverflow(unary.Operand, scope) ?? Leaves();
        if (expr is not BinaryExpr binary) return null;
        return CountOverflow(binary.Left, scope) ?? CountOverflow(binary.Right, scope) ?? Leaves();

        (Span, string)? Leaves()
        {
            if (_result.TypeOf(expr) is not PrimitiveType type || FixedNumber(expr, scope) is not { } value) return null;
            var (min, max) = IntegerRange(TypeFacts.Display(type));
            return value < min || value > max ? (expr.Span, TypeFacts.Display(type)) : null;
        }
    }

    /// <summary>A value parameter takes a value and a type parameter a type.</summary>
    private bool CheckValueArgument(GenericParamSymbol parameter, LyrType argument, Span at)
    {
        if (ContainsError(argument)) return true;
        var given = argument switch
        {
            ValueArg => true,
            TypeParamType { Param.ValueType: not null } => true,
            _ => false,
        };
        if (parameter.ValueType is null)
        {
            if (!given) return true;
            _de.Report("LYR-SEM0245", Severity.Error, at,
                $"'{parameter.Name}' is a type parameter: it takes a type, and '{TypeFacts.Display(argument)}' is a value");
            return false;
        }
        if (!given)
        {
            _de.Report("LYR-SEM0245", Severity.Error, at,
                $"'{parameter.Name}' is a value parameter: it takes a number, a 'const' or a value parameter, "
                + $"not '{TypeFacts.Display(argument)}'");
            return false;
        }
        switch (argument)
        {
            case ValueArg { Value: <= 0 or > int.MaxValue } written when !_de.IsMuted:
                _noLength.Add((parameter, written.Value, at, _result.Writing?.FullName));
                break;
            case TypeParamType forwarded:
                _forwardedValues.Add((forwarded.Param, parameter, _result.Writing));
                break;
        }
        return true;
    }

    // Whether a value is a length is known only when every body is read: values that are none wait, with what was handed on
    private readonly List<(GenericParamSymbol Parameter, long Value, Span At, string? Home)> _noLength = [];
    private readonly List<(GenericParamSymbol From, GenericParamSymbol To, ModuleSymbol? Module)> _forwardedValues = [];

    /// <summary>A value parameter whose value is handed on to a length is one itself; then the
    /// values that are no length are said, each where it is written.</summary>
    private void ReportValuesThatAreNoLength()
    {
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var (from, to, at) in _forwardedValues)
                if (to.UsedAsLength && !from.UsedAsLength)
                {
                    _result.LengthFound(from, at);
                    changed = true;
                }
        }
        var home = _de.HomeOf;
        foreach (var (parameter, value, at, module) in _noLength.Distinct())
        {
            if (!parameter.UsedAsLength) continue;
            _de.HomeOf = () => module;
            _de.Report("LYR-SEM0245", Severity.Error, at,
                $"'{parameter.Name}' is the length of an inline array, which is positive — it cannot be {value}");
        }
        _de.HomeOf = home;
    }
}
