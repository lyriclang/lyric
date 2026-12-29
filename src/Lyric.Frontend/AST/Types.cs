using Lyric.Core;

namespace Lyric.AST;

// Type expressions.
// Built-in type names have no node of their own: the lexer tokenizes them as identifiers and they
// are represented as a NamedType with a single-element path. Whether a name is a built-in or a
// user type is decided by the sema.
public abstract record TypeNode(Span Span) : Node(Span);

public sealed record NullableType(TypeNode Inner, Span Span) : TypeNode(Span);                         // ?T

/// <summary><c>*T</c>, a raw pointer that reads, and <c>*mut T</c>, one that writes too. The star
/// binds as <c>?</c> does: <c>*uint8[16]</c> points at an array.</summary>
public sealed record PointerType(TypeNode Inner, bool Mutable, Span Span) : TypeNode(Span);
/// <remarks><c>a.b.C&lt;...&gt;</c>. <see cref="NameSpan"/> is the LAST path segment — the name
/// the type's symbol answers for; the segments before it qualify. INVALID (default) on the nodes
/// <see cref="Lyric.Resolver.BuiltinTypes"/> synthesizes, which stand in no text.</remarks>
public sealed record NamedType(string[] Path, TypeNode[] TypeArguments, Span Span) : TypeNode(Span)
{
    /// <summary>Whether the name stands in an argument list, the one place where it may name a
    /// value: a constant or a value parameter.</summary>
    public bool IsArgument { get; init; }

    public required Span NameSpan { get; init; }

    /// <summary>The module a <c>quote</c> wrote this type name in, as
    /// <see cref="IdentifierExpr.QuotedFrom"/>.</summary>
    public string? QuotedFrom { get; init; }

    /// <summary><c>Iterator&lt;Item = int&gt;</c>: the associated type an
    /// argument fixes, by argument index, <c>null</c> where the argument is positional; <c>null</c>
    /// as a whole when none is named.</summary>
    public string?[]? ArgumentNames { get; init; }

    /// <summary><c>Slice&lt;mut T&gt;</c>: the view is written through (edition 5.4).</summary>
    public bool WritableView { get; init; }
}
/// <summary><c>T[]</c>, the length a property of the value; or <c>T[N]</c>, the inline array — a
/// value of N elements, the length a number or the name of a constant.</summary>
public sealed record ArrayType(TypeNode Element, Span Span) : TypeNode(Span)
{
    private readonly int? _length;

    /// <summary>The written number, or the value of the constant once the resolver folded it.</summary>
    public int? Length
    {
        get => _length ?? LengthName?.Value;
        init => _length = value;
    }

    /// <summary>The constant the brackets name, <c>T[size]</c>; <c>null</c> where they hold a number
    /// or nothing.</summary>
    public NamedLength? LengthName { get; init; }
}

/// <summary>A length written as a name. Its value is the program's and not the text's, so it is
/// filled in by every resolution anew.</summary>
public sealed class NamedLength(string[] path, Span span, Span[] pathSpans)
{
    public string[] Path { get; } = path;

    /// <summary>Where each name of the path stands.</summary>
    public Span[] PathSpans { get; } = pathSpans;
    public Span Span { get; } = span;
    public int? Value { get; set; }

    /// <summary>The constant of a module or a type the name is; <c>null</c> for one of a block.</summary>
    public object? Symbol { get; set; }

    /// <summary>The binding the value was read from.</summary>
    public BindingStmt? Constant { get; set; }
}

/// <remarks><c>Coroutine&lt;int&gt; throws Exception</c> — throwability as part of the TYPE, so it
/// survives a field, an optional and a parameter. <see cref="Thrown"/> is the set as written, one
/// type or several in brackets, and empty for the typeless form (<c>throws</c> alone), which stands
/// for the root <c>Error</c>; the absence of this node means the coroutine cannot throw. Only a
/// coroutine or a task type may carry it (<c>LYR-SEM0084</c>): everything else runs at its call,
/// where the function's own clause already says so.</remarks>
public sealed record ThrowingType(TypeNode Inner, TypeNode[] Thrown, Span Span) : TypeNode(Span);
/// <summary><c>(A, B)</c>, or with labels <c>(x: A, y: B)</c>: a label
/// names an element for <c>.x</c> beside <c>.0</c> and is no part of the type's identity.</summary>
public sealed record TupleType(TypeNode[] Elements, Span Span) : TypeNode(Span)                        // (A, B[, C])
{
    public string?[]? Labels { get; init; }
}
/// <summary><c>fn(A, B) -&gt; R</c>, and with a thrown set <c>fn(A) -&gt; R throws E</c>:
/// <see cref="Throws"/> is the TYPE's set, written after its return
/// type. Where that return type could carry the set itself — a function type, a task, a
/// coroutine — parentheses say whose it is:
/// <c>fn() -&gt; (fn() -&gt; int throws E)</c> returns a throwing function,
/// <c>fn() -&gt; (fn() -&gt; int) throws E</c> throws itself. Null when the type throws nothing.</summary>
public sealed record FunctionType(TypeNode[] Parameters, TypeNode ReturnType, Span Span) : TypeNode(Span)
{
    public ThrowsClause? Throws { get; init; }

    /// <summary>Whether the return type is written in parentheses, <c>fn() -&gt; (Task&lt;int&gt;) throws E</c>.
    /// A grouping leaves no node in a type, and behind a return type that may carry a set its
    /// parentheses carry meaning: the <c>throws</c> after them is this type's.</summary>
    public bool ReturnGrouped { get; init; }

    /// <summary><c>fn(&amp;int) -&gt; void</c>: which parameters take a
    /// place, by position; empty when none does.</summary>
    public bool[] Places { get; init; } = [];

    /// <summary><c>fn(keep Slice&lt;int&gt;) -&gt; void</c>: which parameters the function may keep
    /// a view of, by position; empty when none.</summary>
    public bool[] Kept { get; init; } = [];

    /// <summary><c>extern "C" fn(int) -&gt; int</c>: a pointer to a C function, its ABI; <c>null</c>
    /// for a Lyric function type.</summary>
    public string? Abi { get; init; }

    /// <summary>Where the ABI's string literal stands, for the formatter.</summary>
    public Span AbiSpan { get; init; }
}

// Recovery placeholder, set when ParseType cannot continue, so later stages do not meet a null.
// The counterpart of ErrorExpr.
public sealed record ErrorType(Span Span) : TypeNode(Span);

/// <summary><c>T.[f]</c> in a type's place: the type of
/// the field the variable <c>f</c> of a round over <c>fields&lt;T&gt;()</c> names — <c>Owner</c> the
/// type the round walks, as <c>e.[f]</c> reads that field of a value.</summary>
public sealed record FieldTypeByInfo(TypeNode Owner, string Info, Span InfoSpan, Span Span) : TypeNode(Span);
