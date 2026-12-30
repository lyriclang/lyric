using Lyric.Core;

namespace Lyric.AST;

// Statements. Every node carries its span. A block is required where the grammar demands one, so a
// branch is never a loose statement.

public abstract record Stmt(Span Span) : Node(Span);

public sealed record Block(Stmt[] Statements, Span Span) : Stmt(Span)
{
    /// <summary>The tail expression of a VALUE block — the last statement, written without a ';',
    /// whose value the block delivers (§6.9). Only a block in value position (a match arm, a block
    /// lambda's body) may carry one; the parser produces it nowhere else.</summary>
    public TailExprStmt? Tail => Statements.Length > 0 ? Statements[^1] as TailExprStmt : null;

    /// <summary><c>unsafe { … }</c>: where the word stands before the block, within which
    /// <c>std.ffi</c>'s memory operations may be called; <c>null</c> for every other block.</summary>
    public Span? Unsafe { get; init; }
}

/// <summary>The tail of a value block: an expression standing last, with no ';'. Never anywhere
/// but as the last statement of a <see cref="Block"/> in value position.</summary>
public sealed record TailExprStmt(Expr Expr, Span Span) : Stmt(Span);

/// <summary>A block-scoped <c>import</c> statement inside <c>{ ... }</c>: binds its names and
/// extension visibility into the enclosing block from this statement until the closing brace.</summary>
public sealed record ImportStmt(ImportDecl Import, Span Span) : Stmt(Span);

// let (immutable) / var (mutable); type and initializer each optional.
public sealed record BindingStmt(bool IsMutable, string Name, TypeNode? Type, Expr? Initializer, Span Span) : Stmt(Span), INamedDecl
{
    public required Span NameSpan { get; init; }

    /// <summary>The <c>let</c> or <c>var</c>; <c>default</c> for a binding the parser wrote from something else.</summary>
    public Span KeywordSpan { get; init; }

    /// <summary><c>using let f = open(p);</c>: the
    /// <c>defer try f.close();</c> the binding owes its scope, written by the parser at the
    /// keyword — one LIFO list with the scope's other defers. <c>null</c> for a plain binding.</summary>
    public DeferStmt? Cleanup { get; init; }

    /// <summary><c>const x = e;</c>: a value of the translation, never mutable. <see cref="KeywordSpan"/>
    /// is the word <c>const</c>.</summary>
    public bool IsConst { get; init; }

    /// <summary>The number a constant of a module or a type folds to from the declarations alone,
    /// filled in by every resolution anew; <c>null</c> where it is none. What a length of another
    /// module can depend on.</summary>
    public long? FoldedNumber { get; set; }

    /// <summary>The site a <c>const</c>'s initializer is evaluated at, the same object each time it is
    /// asked for: the evaluation is that of <c>comptime e</c>, which the program does not write.
    /// <c>null</c> without an initializer.</summary>
    public ComptimeExpr? ConstSite =>
        !IsConst || Initializer is not { } initializer ? null
        : ConstSites.GetValue(this, static b => new ComptimeExpr(b.Initializer!, b.Initializer!.Span));

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<BindingStmt, ComptimeExpr> ConstSites = new();

    /// <summary>A local <c>fn</c>, which the parser writes as this
    /// binding: its type the function's, its initializer a lambda of the parameters and the body.
    /// The name is bound before the lambda is checked — the body calls itself — and a closure that
    /// captures it holds a cell, filled once the closure stands.</summary>
    public bool LocalFunction { get; init; }
}

/// <summary>
/// <c>let (a, b) = pair;</c> — binds several names from a tuple.
///
/// <para>Its own statement rather than a variant of <see cref="BindingStmt"/>: there one name
/// stands, here several, and the initializer is required. The difference in type makes the two
/// impossible to confuse.</para>
///
/// <para>There is no element access (<c>t.0</c>); this is the way to the elements.</para>
/// </summary>
public sealed record DestructuringStmt(bool IsMutable, TuplePattern Pattern, TypeNode? Type,
    Expr Initializer, Span Span) : Stmt(Span);

/// <summary>
/// <c>let Pattern = Expr;</c> with any pattern, and <c>let Pattern = Expr else { … };</c> when it
/// can fail. The names the pattern binds live in the block around the statement; the else block
/// runs when the pattern does not match and has to leave (return, throw, break, continue or
/// panic), so afterwards the names are bound on every path (§7.7).
/// </summary>
public sealed record LetPatternStmt(bool IsMutable, Pattern Pattern, TypeNode? Type,
    Expr Initializer, Block? Else, Span Span) : Stmt(Span);

// Else is a block, an IfStmt (else-if) or null.
public sealed record IfStmt(Expr Condition, Block Then, Stmt? Else, Span Span) : Stmt(Span)
{
    /// <summary><c>comptime if</c>: <see cref="Condition"/> is a
    /// <c>comptime</c> site; both branches are checked, the one it chooses is lowered.</summary>
    public bool Comptime { get; init; }
}

// A loop may carry a label ('outer: while (…) { … }'), the target of 'break outer' and
// 'continue outer'. Labels are no symbols: they live beside the value namespace, scoped to the
// body of the loop they name.
public sealed record WhileStmt(Expr Condition, Block Body, Span Span) : Stmt(Span)
{
    public string? Label { get; init; }
    public Span LabelSpan { get; init; }
}
public sealed record DoWhileStmt(Block Body, Expr Condition, Span Span) : Stmt(Span)
{
    public string? Label { get; init; }
    public Span LabelSpan { get; init; }
}
/// <remarks>The loop variable is a declaration of its own; <see cref="INamedDecl.Name"/> is
/// implemented explicitly so the node keeps calling it what it is.</remarks>
public sealed record ForInStmt(string Variable, Expr Iterable, Block Body, Span Span) : Stmt(Span), INamedDecl
{
    public required Span NameSpan { get; init; }
    public string? Label { get; init; }
    public Span LabelSpan { get; init; }

    /// <summary><c>for ((k, v) in …)</c>: an irrefutable pattern over the element instead of a
    /// name. <see cref="Variable"/> is then <c>_</c> — the element still gets a slot, and the
    /// pattern takes it apart at the top of every iteration.</summary>
    public Pattern? Pattern { get; init; }

    /// <summary><c>comptime for</c>: <see cref="Iterable"/> is a
    /// <c>comptime</c> site holding an array; the body is checked once and lowered once for each
    /// element, the variable that element's value.</summary>
    public bool Comptime { get; init; }

    string INamedDecl.Name => Variable;
}

// Label == null means the innermost loop.
public sealed record BreakStmt(Span Span) : Stmt(Span)
{
    public string? Label { get; init; }
    public Span LabelSpan { get; init; }

    /// <summary><c>break value;</c>: the value the loop it leaves gives —
    /// only a <c>loop</c> takes one.</summary>
    public Expr? Value { get; init; }
}
public sealed record ContinueStmt(Span Span) : Stmt(Span)
{
    public string? Label { get; init; }
    public Span LabelSpan { get; init; }
}
public sealed record ReturnStmt(Expr? Value, Span Span) : Stmt(Span);
public sealed record YieldStmt(Expr? Value, Span Span) : Stmt(Span);
// A coroutine is pulled with 'co.next()'; Lyric 4's 'resume' is gone.

// The body is a block or an ExprStmt.
public sealed record DeferStmt(Stmt Body, Span Span) : Stmt(Span);

public sealed record ThrowStmt(Expr Value, Span Span) : Stmt(Span);

public sealed record MatchStmt(Expr Scrutinee, MatchArm[] Arms, Span Span) : Stmt(Span);

public sealed record TryStmt(Block Body, CatchClause[] Catches, Span Span) : Stmt(Span);

// BindingName == null means '_', no binding.
// BindingType: 'catch (e: T)', a typed clause; BindingTypes: 'catch (e in [A, B])', the set form;
// neither: 'catch (e)', the clause that takes everything (TakesAll).
/// <remarks>
/// The grammar gives a catch binding exactly one token, <c>_</c> included, so
/// <see cref="INamedDecl.NameSpan"/> covers it in either form and <see cref="INamedDecl.Name"/>
/// reports the text that stands there.
///
/// <para>A <c>_</c> binds nothing and the sema creates no symbol for it, so no symbol's declaration
/// ever points at a clause in that form.</para>
/// </remarks>
public sealed record CatchClause(string? BindingName, TypeNode? BindingType, Block Body, Span Span) : Node(Span), INamedDecl
{
    public required Span NameSpan { get; init; }

    /// <summary>A clause of the expression form written without braces, <c>catch (e) v</c>: the
    /// <see cref="Body"/> is the value block <c>{ v }</c> the parser made of it, and the formatter
    /// writes it back bare.</summary>
    public bool ExpressionBody { get; init; }

    /// <summary>The set form's types, <c>catch (e in [A, B])</c>:
    /// the clause takes a value of any of them, and the binding carries the set. Empty for the
    /// other forms.</summary>
    public TypeNode[] BindingTypes { get; init; } = [];

    /// <summary><c>catch (e)</c>: no type and no set — the clause takes everything.</summary>
    public bool TakesAll => BindingType is null && BindingTypes.Length == 0;

    string INamedDecl.Name => BindingName ?? "_";
}

// Only calls and assignments are semantically valid; the parser accepts expressions generically here
// and the sema restricts them.
public sealed record ExprStmt(Expr Expr, Span Span) : Stmt(Span);

public sealed record ErrorStmt(Span Span) : Stmt(Span); // recovery placeholder

/// <summary><c>comptime assert(condition, "text")</c>: a condition of the translation, asked once
/// for each instance where it names what an instance decides.</summary>
public sealed record ComptimeAssertStmt(ComptimeExpr Condition, StringLiteralExpr Text, Span Span) : Stmt(Span);
