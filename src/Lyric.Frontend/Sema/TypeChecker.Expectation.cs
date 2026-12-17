using Lyric.AST;
using Lyric.Resolver;

namespace Lyric.Sema;

public sealed partial class TypeChecker
{
    /// <summary>The text an editor put at its cursor (<see cref="Lyric.Compiler.CompilerOptions.QueryMarker"/>);
    /// <c>null</c> in every compilation that is not a query, which then notes nothing.</summary>
    private readonly string? _marker;

    /// <summary>The type the position of the marked name expects, the node it was noted at and the
    /// module that was being checked: what <see cref="OfferExpectation"/> hands out.</summary>
    private (LyrType Type, Expr At, ModuleSymbol? Module)? _marked;

    /// <summary>Whether a type is being weighed for an editor rather than for the program: nothing is
    /// recorded or reported then.</summary>
    private bool _probing;

    /// <summary>
    /// Notes what a position expects where the marked name stands. A position may be checked more
    /// than once — an argument before and after the call's type arguments are known — and the last
    /// answer that is a type is the most specific one.
    /// </summary>
    private void NoteMarkerPosition(Expr expr, LyrType? expected)
    {
        if (expected is null) return;
        var name = expr switch { IdentifierExpr id => id.Name, MemberExpr member => member.Member, _ => null };
        if (name is null || !name.Contains(_marker!, StringComparison.Ordinal)) return;
        _marked = (expected, expr, _currentModule);
    }

    /// <summary>
    /// Hands the expectation noted for the marker to the result, when it says something a ranking
    /// can use. Nothing is offered for a type that is unresolved or holds an error, <c>never</c>,
    /// <c>void</c>, the empty interface (everything fits it), or one that still holds a type
    /// parameter — the checker's own rule for an argument whose type the inference has yet to
    /// answer, which it does not pass down as an expectation either.
    /// </summary>
    internal void OfferExpectation(TypeResult types)
    {
        if (_marked is not { } marked) return;
        var type = marked.Type;
        if (type.IsError || ContainsError(type) || MentionsTypeParam(type)) return;
        if (type is NeverType or NullType or NonValueType || type is PrimitiveType { Kind: PrimitiveKind.Void }) return;
        if (IsAny(type)) return;

        types.Expectation = new MarkerExpectation(type, (symbol, receiver, owner) => FitOf(marked, symbol, receiver, owner));
    }

    private ExpectedFit FitOf((LyrType Type, Expr At, ModuleSymbol? Module) marked, Symbol symbol, LyrType? receiver, TypeSymbol? owner)
    {
        var (savedModule, savedProbing, savedTypes) = (_currentModule, _probing, t_activeTypes);
        (_currentModule, _probing, t_activeTypes) = (marked.Module, true, _result);
        try
        {
            return FitOfSymbol(marked, symbol, receiver, owner);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // A type that cannot be read is no reason to fail a list of names.
            return ExpectedFit.None;
        }
        finally
        {
            (_currentModule, _probing, t_activeTypes) = (savedModule, savedProbing, savedTypes);
        }
    }

    private ExpectedFit FitOfSymbol((LyrType Type, Expr At, ModuleSymbol? Module) marked, Symbol symbol, LyrType? receiver, TypeSymbol? owner)
    {
        while (symbol is ImportBindingSymbol { Target: { } target }) symbol = target;

        var map = receiver is GenericInstance instance ? SubstMap(instance) : null;
        LyrType InReceiver(LyrType type) => map is null ? type : Substitute(type, map, _result);

        // What the name is as a value, and what calling it gives: the two ways it can be what the
        // position expects.
        LyrType? value = null, called = null;
        switch (symbol)
        {
            case ParameterSymbol parameter: value = parameter.Type; break;
            case LocalSymbol local: value = local.Type; break;
            case GlobalSymbol global: value = _result.TypeOfGlobal(global); break;
            case FieldSymbol { Declaration: FieldDecl } field: value = InReceiver(FieldType(field)); break;

            case FunctionSymbol { IsMacro: false, Declaration: FunctionDecl declaration } function:
                // The result alone is read: the parameters are only needed where a function is a value.
                called = InReceiver(declaration.ReturnType is { } written
                    ? ValueTypeAt(ResolveType(written, _comp.Builtins), null) : LyrType.Void);
                if (function.Generics.Length == 0 && Wants<FnType>(marked.Type))
                    value = InReceiver(FnTypeOf(function));
                break;

            case EnumVariantSymbol { Declaration: EnumVariant variant } when owner is { Kind: TypeSymbolKind.Enum, Generics.Length: 0 }:
                if (variant is { TupleFields.Length: > 0 } or { StructFields.Length: > 0 }) called = new NamedRef(owner);
                else value = new NamedRef(owner);
                break;
        }

        if (value is not null && FitOfType(marked, value) is var asValue and not ExpectedFit.None) return asValue;

        // A value that can be called counts by its result, behind the values that are what is wanted.
        if (value is FnType { } fn) called = fn.Return;
        return called is not null && FitOfType(marked, called) != ExpectedFit.None ? ExpectedFit.Callable : ExpectedFit.None;
    }

    private ExpectedFit FitOfType((LyrType Type, Expr At, ModuleSymbol? Module) marked, LyrType from)
    {
        if (from.IsError || from is NeverType || ContainsError(from)) return ExpectedFit.None;
        if (LyrType.Equal(from, marked.Type)) return ExpectedFit.Exact;
        if (MentionsTypeParam(from) && !MentionsTypeParam(marked.Type)) return ExpectedFit.None;
        return IsAssignable(marked.At, from, marked.Type) ? ExpectedFit.Assignable : ExpectedFit.None;
    }

    /// <summary>Whether a type, or the optional of it, is a <typeparamref name="T"/>.</summary>
    private static bool Wants<T>(LyrType type) where T : LyrType => type is T || type is Optional { Inner: T };
}
