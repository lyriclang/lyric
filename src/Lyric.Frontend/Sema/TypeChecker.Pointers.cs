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
        if (RawFault(moved) is { } fault)
            _de.Report("LYR-SEM0099", Severity.Error, span,
                $"{operation} reaches into a '{TypeFacts.Display(moved)}', which raw memory does not hold — {fault}");
    }

    /// <summary>The marks that stand as a call's argument, where one without a pointer to take
    /// it is a place handed to a value parameter.</summary>
    private readonly HashSet<Expr> _argumentMarks = new(ReferenceEqualityComparer.Instance);

    private static bool PointerExpected(LyrType expected) =>
        PointerTypes.TryRead(expected is Optional held ? held.Inner : expected, out _, out _);

    /// <summary><c>&amp;x</c> as the argument of a parameter that is no place parameter: the
    /// address of <c>x</c> where the parameter is a pointer.</summary>
    private LyrType CheckMarked(UnaryExpr mark, SymbolTable scope, FnType fn, FunctionDecl? decl, int i, LyrType? expected)
    {
        if (i < fn.Parameters.Length && PointerExpected(fn.Parameters[i]))
            return CheckExpr(mark, scope, fn.Parameters[i]);
        if (decl is { CVariadic: not null } && i >= decl.Parameters.Length)
        {
            _result.SetType(mark, LyrType.Error);
            CheckExpr(mark.Operand, scope);
            return Report(mark.Span, "LYR-SEM0157",
                "'&' gives an address only where a parameter is a pointer, and a variadic argument has no parameter — "
                + "'Ptr.of(&x)' in an 'unsafe { … }' block gives one");
        }

        return CheckExpr(mark, scope, expected);
    }

    /// <summary><c>&amp;x</c> where a pointer is expected: a pointer to <c>x</c>, writing where
    /// the expected one writes. Whether <c>x</c> is a place that allows it is asked once
    /// writability is known.</summary>
    private LyrType CheckAddress(UnaryExpr mark, SymbolTable scope, LyrType expected)
    {
        PointerTypes.TryRead(expected is Optional held ? held.Inner : expected, out var element, out var writes);
        var open = element is PrimitiveType { Kind: PrimitiveKind.Void } || MentionsTypeParam(element);
        var operand = CheckExpr(mark.Operand, scope, open ? null : element);
        if (operand.IsError || PointerTypes.Definition(_comp, writes) is not { } definition) return LyrType.Error;
        _result.MarkAddress(mark);
        // a pointer at 'void' says nothing of what lies there, and is how C takes bytes: what it is
        // handed is then what C holds
        var bytes = element is PrimitiveType { Kind: PrimitiveKind.Void };
        if (!MentionsTypeParam(operand) && (bytes ? CFault(operand, CSite.Field) : RawFault(operand)) is { } fault)
            _de.Report("LYR-SEM0099", Severity.Error, mark.Span,
                $"'&' gives the address of a '{TypeFacts.Display(operand)}', which "
                + $"{(bytes ? "C" : "raw memory")} does not hold — {fault}");
        // one outside a call's arguments stands in an 'unsafe' block, or the parser refused it
        if (!_argumentMarks.Contains(mark)) AddressInUnsafe(mark.Span);
        return new GenericInstance(definition, [operand]);
    }

    private void AddressInUnsafe(Span span)
    {
        for (var i = 0; i < _unsafeOperations.Count; i++) _unsafeOperations[i]++;
        if (_unsafeDepth == 0)
            _de.Report("LYR-SEM0233", Severity.Error, span,
                "an address a Lyric function takes may outlive what it names, which the compiler cannot check: "
                + "call it in an 'unsafe { … }' block");
    }

    /// <summary>Whether <paramref name="argument"/> is an array or a view a C function takes as
    /// the pointer <paramref name="parameter"/>: one of the pointee's type, or any where the
    /// pointee is <c>void</c>. A view of a string's bytes only reads.</summary>
    private bool ViewForPointer(Expr argument, LyrType given, LyrType parameter)
    {
        var wanted = parameter is Optional held ? held.Inner : parameter;
        if (!PointerTypes.TryRead(wanted, out var element, out var writes)) return false;
        var holds = given switch
        {
            ArrayOf a => a.Element,
            SliceOf s => s.Element,
            InlineArrayOf ia => ia.Element,
            StringViewType when !writes => new PrimitiveType(PrimitiveKind.Uint8),
            _ => null,
        };
        if (holds is null
            || !LyrType.Equal(holds, element) && element is not PrimitiveType { Kind: PrimitiveKind.Void })
            return false;
        if (!MentionsTypeParam(holds) && CFault(holds, CSite.Field) is { } fault)
            _de.Report("LYR-SEM0099", Severity.Error, argument.Span,
                $"'{TypeFacts.Display(given)}' hands C its elements, and C does not hold a '{TypeFacts.Display(holds)}' — {fault}");
        _result.MarkViewArgument(argument, writes);
        return true;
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
