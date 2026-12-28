using Lyric.AST;
using Lyric.Core;
using Lyric.Resolver;

namespace Lyric.Sema;

/// <summary>What the checker says of a pointer's places: <c>p[i]</c>, the element, and
/// <c>p.x</c>, the field of what it points at — both where the memory lies, without reading the
/// whole value.</summary>
public sealed partial class TypeChecker
{
    /// <summary><c>p.x</c> as the field <c>x</c> of what <c>p</c> points at; <c>null</c> where it is
    /// none. A member the pointer has itself comes first, a method of the library or one a block
    /// adds: the field is then <c>p[0].x</c>.</summary>
    private LyrType? PointeeField(LyrType holder, MemberExpr mem, Span at)
    {
        var optional = mem.IsOptional || holder is Optional;
        var pointer = holder is Optional held ? held.Inner : holder;
        if (!PointerTypes.TryRead(pointer, out var element, out _) || !HasField(element, mem.Member)) return null;
        using (_de.Mute())
            if (InstanceMemberOf(pointer, mem, at) is { IsError: false }) return null;
        if (mem.IsOptional)
            return Report(at, "LYR-SEM0012",
                $"'?.' does not reach a field through a pointer — narrow it first, then write '.{mem.Member}'");
        if (optional) return null; // a '?*T' is narrowed first, said as for every optional
        var type = InstanceMemberOf(element, mem, at) ?? LyrType.Error;
        if (type.IsError) return type;
        _result.MarkPointeeField(mem);
        RequireUnsafeMemory($"'.{mem.Member}' of '{TypeFacts.Display(pointer)}'", element, mem.Span);
        return type;
    }

    /// <summary><c>p[i]</c>: the <c>i</c>th value from where <c>p</c> points.</summary>
    private LyrType CheckPointerIndex(IndexExpr ix, LyrType pointer, LyrType element, SymbolTable scope)
    {
        CheckIndexValue(ix.Index, pointer, scope);
        if (element is PrimitiveType { Kind: PrimitiveKind.Void })
            return Report(ix.Span, "LYR-SEM0007",
                $"'{TypeFacts.Display(pointer)}' points at nothing in particular and has no elements — "
                + "'cast<T>()' says what lies there");
        RequireUnsafeMemory($"'[…]' of '{TypeFacts.Display(pointer)}'", element, ix.Span);
        return element;
    }

    /// <summary>A memory operation that is written as an access: in an <c>unsafe</c> block, on what
    /// C holds.</summary>
    private void RequireUnsafeMemory(string operation, LyrType moved, Span span)
    {
        for (var i = 0; i < _unsafeOperations.Count; i++) _unsafeOperations[i]++;
        if (_unsafeDepth == 0)
            _de.Report("LYR-SEM0233", Severity.Error, span,
                $"{operation} holds to what the compiler cannot see — that the memory is there and of its type: "
                + "write it in an 'unsafe { … }' block");
        if (!MentionsTypeParam(moved) && CFault(moved, CSite.Field) is { } fault)
            _de.Report("LYR-SEM0099", Severity.Error, span,
                $"{operation} reaches into a '{TypeFacts.Display(moved)}', which C does not hold — {fault}");
    }

    private static bool HasField(LyrType type, string name) =>
        TypeFacts.SymbolOf(type) is { Kind: TypeSymbolKind.Struct } symbol && !PointerTypes.IsPointer(symbol)
        && symbol.Members.LookupLocal(name) is FieldSymbol;

    /// <summary>Where a member a pointer lacks is one of what it points at, how that is
    /// reached.</summary>
    private static DiagnosticNote? PointeeHelp(LyrType holder, string name) =>
        PointerTypes.TryRead(holder, out var element, out _)
        && TypeFacts.SymbolOf(element) is { } symbol && symbol.Members.LookupLocal(name) is not null
            ? DiagnosticNote.Help($"'{name}' is a member of what the pointer points at: 'p[0].{name}', in an 'unsafe' block")
            : null;

    /// <summary>Where <c>p.name</c> gave the pointer's method and the field of the same name was
    /// meant.</summary>
    private DiagnosticNote[] FieldBehindMethod(Expr expr)
    {
        if (expr is not MemberExpr mem || _result.IsPointeeField(mem)
            || _result.TypeOf(mem.Target) is not { } holder
            || !PointerTypes.TryRead(holder, out var element, out _) || !HasField(element, mem.Member)) return [];
        return [DiagnosticNote.Help(
            $"'{mem.Member}' of '{TypeFacts.Display(holder)}' is the pointer's own method; the field is "
            + $"'p[0].{mem.Member}', in an 'unsafe' block")];
    }
}
