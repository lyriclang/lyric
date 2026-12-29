using Lyric.AST;
using Lyric.Compiler;
using Lyric.Core;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Lsp.Analysis;

/// <summary>
/// What code does when it is evaluated, as far as moving it is concerned: whether it acts on the
/// world, can only panic, reads or writes state that something else could change, and what it
/// reads and writes by name.
///
/// <para>Deliberately coarse. A call may do anything, so it acts and writes every heap location and
/// every captured variable; a field read reads the heap. The facts answer "may these two be
/// swapped?" with yes only when that is certain.</para>
/// </summary>
internal sealed class Effects
{
    /// <summary>Output, calls, assignments, anything an observer outside the expression could see.</summary>
    public bool Acts;

    /// <summary>The code holds something the analysis does not understand, so nothing may be assumed of it.</summary>
    public bool Unknown;

    /// <summary>Arithmetic that panics on overflow or division by zero, a bounds check, a forced unwrap.</summary>
    public bool Traps;

    /// <summary>Makes an object with an identity of its own: sharing one result between two uses would
    /// make them one object.</summary>
    public bool Allocates;

    public bool ReadsHeap;
    public bool WritesHeap;

    /// <summary>A <c>return</c>, <c>break</c>, <c>continue</c>, <c>yield</c> or <c>throw</c> that leaves the code.</summary>
    public bool Leaves;

    /// <summary>Makes a function value: its body runs when it is called, not when it is made.</summary>
    public bool HasLambda;

    /// <summary>The <c>var</c> locals read and written; a captured one is the heap's, not listed here.</summary>
    public readonly HashSet<Symbol> ReadsLocals = new(ReferenceEqualityComparer.Instance);
    public readonly HashSet<Symbol> WritesLocals = new(ReferenceEqualityComparer.Instance);

    /// <summary>Nothing outside it can tell it was evaluated, and it cannot panic.</summary>
    public bool Pure => !Acts && !Traps;

    /// <summary>Pure, and its value cannot depend on anything that ever changes.</summary>
    public bool Free => Pure && !ReadsHeap && ReadsLocals.Count == 0;
}

/// <summary>How a node's child is reached, where that is not "right here, once".</summary>
internal enum Crossing
{
    None,

    /// <summary>Evaluated only when something else says so.</summary>
    Conditional,

    /// <summary>Evaluated again and again.</summary>
    Repeated,

    /// <summary>Evaluated at another time than where it is written.</summary>
    Deferred,
}

/// <summary>
/// The precondition analysis the refactorings that move code share: which nodes a span holds, which
/// names the code reads, writes and declares, whether it is pure, when it is evaluated, and whether
/// two pieces of code may trade places.
///
/// <para>Every answer is computed from the compiler's tables of ONE compilation of ONE file, and none
/// of them looks at the text beyond what the nodes cannot say (a type's spelling, the layout of a
/// line). A refactoring asks, and says no when an answer is "not certain".</para>
/// </summary>
internal sealed class RefactorFacts
{
    public SemanticModel Model { get; }
    public SourceManager Sources { get; }
    public FileId File { get; }
    public Module Root { get; }
    public string Text { get; }

    public RefactorFacts(AnalysisSnapshot snapshot)
    {
        Model = snapshot.Model;
        Sources = snapshot.Sources;
        File = snapshot.File;
        Root = snapshot.Root;
        Text = snapshot.Text;
    }

    // ------------------------------------------------------------------ the tree

    /// <summary>A node's children as the compiler reads them: the walk of <see cref="AstChildren"/>
    /// and the cleanup a binding carries, which that walk leaves out.</summary>
    public static IEnumerable<Node> Walk(Node node)
    {
        foreach (var child in AstChildren.Of(node)) yield return child;
        if (node is BindingStmt { Cleanup: { } cleanup }) yield return cleanup;
    }

    /// <summary>The nodes from <paramref name="root"/> down to <paramref name="target"/>, both included;
    /// empty when the target is not below the root.</summary>
    public static List<Node> PathTo(Node root, Node target)
    {
        var path = new List<Node>();
        return Descend(root, target, path) ? path : [];
    }

    private static bool Descend(Node node, Node target, List<Node> path)
    {
        path.Add(node);
        if (ReferenceEquals(node, target)) return true;

        foreach (var child in Walk(node))
            if (child.Span.File == target.Span.File && child.Span.Start <= target.Span.Start
                && child.Span.End >= target.Span.End && Descend(child, target, path))
                return true;

        path.RemoveAt(path.Count - 1);
        return false;
    }

    /// <summary>The outermost expression whose span is exactly [start, end), if there is one.</summary>
    public Expr? ExprExactly(int start, int end)
    {
        Node current = Root;
        while (true)
        {
            Node? next = null;
            foreach (var child in Walk(current))
            {
                if (child.Span.File != File || child.Span.Start > start || child.Span.End < end) continue;
                if (child is Expr exact && child.Span.Start == start && child.Span.End == end) return exact;
                next = child;
                break;
            }

            if (next is null) return null;
            current = next;
        }
    }

    /// <summary>The field name when <paramref name="use"/> stands alone as a field of <c>T { v }</c>
    /// under <paramref name="parent"/>, whichever way the parser recorded it; null otherwise.</summary>
    public string? ShorthandName(Node parent, Node use) => parent switch
    {
        StructInitField { IsShorthand: true } field => field.Name,
        LambdaExpr block when IsInitBlock(block) && use is IdentifierExpr id => id.Name,
        _ => null,
    };

    private HashSet<LambdaExpr>? _initBlocks;

    /// <summary>Whether this trailing block is really the field list of <c>T { v }</c>: the parser
    /// cannot tell it from a call with a trailing block, and what the callee names decides. Such a
    /// block is not a function value; its one name is read right here.</summary>
    public bool IsInitBlock(LambdaExpr lambda)
    {
        if (_initBlocks is null)
        {
            var found = new HashSet<LambdaExpr>(ReferenceEqualityComparer.Instance);
            var stack = new Stack<Node>();
            stack.Push(Root);
            while (stack.Count > 0)
            {
                var node = stack.Pop();
                if (node is CallExpr { Arguments: [LambdaExpr { Form: LambdaForm.Trailing, Body: IdentifierExpr } block] } call
                    && Model.Types.ShorthandOf(call) is not null)
                    found.Add(block);
                foreach (var child in Walk(node)) stack.Push(child);
            }

            _initBlocks = found;
        }

        return _initBlocks.Contains(lambda);
    }

    public Symbol? SymbolOf(Node node) => Model.Types.RefOf(node) ?? Model.Binding.Resolve(node);

    public LyrType TypeOf(Expr expr) => Model.Types.TypeOf(expr);

    public string TextOf(Span span) => Text[span.Start..span.End];

    // ------------------------------------------------------------------ effects

    public Effects Of(Node node)
    {
        var effects = new Effects();
        Scan(node, effects);
        return effects;
    }

    private void Scan(Node node, Effects fx)
    {
        switch (node)
        {
            case IntLiteralExpr or FloatLiteralExpr or StringLiteralExpr or ByteStringExpr or CharLiteralExpr
                or BoolLiteralExpr or NullLiteralExpr or ImplicitMemberExpr:
                return;

            case TypeNode:
                return;

            case IdentifierExpr id:
                Read(SymbolOf(id), fx);
                return;

            case ThisExpr:
                fx.ReadsHeap = true;
                return;

            case LambdaExpr block when IsInitBlock(block):
                fx.Allocates = true;
                Scan(block.Body, fx);
                return;

            case LambdaExpr:
                // Making a function value runs none of its body.
                fx.Allocates = true;
                fx.HasLambda = true;
                return;

            case UnaryExpr u:
                Scan(u.Operand, fx);
                switch (u.Operator)
                {
                    case UnaryOp.Neg when !TypeFacts.IsFloat(TypeOf(u)):
                        fx.Traps = true;
                        break;
                    case UnaryOp.PreInc or UnaryOp.PreDec:
                        fx.Acts = true;
                        WriteTo(u.Operand, fx);
                        break;
                    case UnaryOp.Place:
                        WriteTo(u.Operand, fx);
                        break;
                }

                return;

            case PostfixExpr p:
                Scan(p.Operand, fx);
                if (p.Operator == PostfixOp.ForceUnwrap) fx.Traps = true;
                else
                {
                    fx.Acts = true;
                    WriteTo(p.Operand, fx);
                }

                return;

            case BinaryExpr b:
                Scan(b.Left, fx);
                Scan(b.Right, fx);
                BinaryEffects(b, fx);
                return;

            case AssignExpr a:
                Scan(a.Target, fx);
                Scan(a.Value, fx);
                fx.Acts = true;
                WriteTo(a.Target, fx);
                return;

            case CastExpr c:
                Scan(c.Operand, fx);
                fx.Traps = true;
                return;

            case CallExpr call:
                Scan(call.Callee, fx);
                foreach (var argument in call.Arguments) Scan(argument, fx);
                var callee = SymbolOf(call.Callee);
                if (call.Arguments is [LambdaExpr init] && IsInitBlock(init))
                {
                    fx.Allocates = true;
                    return;
                }

                if (callee is EnumVariantSymbol)
                {
                    fx.Allocates = true;
                    return;
                }

                fx.Acts = true;
                fx.WritesHeap = true;
                if (call.Callee is MemberExpr { Target: var receiver } && callee is FunctionSymbol { IsMut: true })
                    WriteTo(receiver, fx);
                return;

            case IndexExpr index:
                Scan(index.Target, fx);
                Scan(index.Index, fx);
                fx.ReadsHeap = true;
                if (Model.Types.OperatorCallOf(index) is not null) fx.Acts = true;
                else fx.Traps = true;
                return;

            case MemberExpr member:
                Scan(member.Target, fx);
                if (SymbolOf(member) is not (EnumVariantSymbol or FunctionSymbol or ModuleSymbol or TypeSymbol))
                    fx.ReadsHeap = true;
                return;

            case ArrayLitExpr array:
                fx.Allocates = true;
                foreach (var element in array.Elements) Scan(element, fx);
                return;

            case StructInitExpr or VariantInitExpr or WithExpr:
                fx.Allocates = true;
                foreach (var child in Walk(node)) Scan(child, fx);
                return;

            case InterpolatedStringExpr text:
                foreach (var segment in text.Segments) Scan(segment, fx);
                return;

            case InterpHole hole:
                Scan(hole.Expr, fx);
                // A value of a type of the program is shown through its own conformance.
                if (!IsTextual(TypeOf(hole.Expr))) fx.Acts = true;
                return;

            case TryExpr or ThrowExpr:
                foreach (var child in Walk(node)) Scan(child, fx);
                fx.Acts = true;
                if (node is ThrowExpr) fx.Leaves = true;
                return;

            case ReturnStmt or YieldStmt or BreakStmt or ContinueStmt or ThrowStmt:
                foreach (var child in Walk(node)) Scan(child, fx);
                fx.Acts = true;
                fx.Leaves = true;
                return;

            case BindingStmt { LocalFunction: true }:
                fx.Allocates = true;
                return;

            case BindingStmt binding:
                if (binding.Initializer is not null) Scan(binding.Initializer, fx);
                if (binding.Cleanup is not null) fx.Acts = true;
                return;

            default:
                // Anything else is looked up: what is not known to be a plain container of its children, or
                // an act, is not assumed to be anything.
                switch (RefactorNodeKinds.Of(node.GetType()))
                {
                    case NodeVerdict.Container:
                        foreach (var child in Walk(node)) Scan(child, fx);
                        return;
                    case NodeVerdict.Acts:
                        foreach (var child in Walk(node)) Scan(child, fx);
                        fx.Acts = true;
                        return;
                    default:
                        fx.Unknown = true;
                        fx.Acts = true;
                        return;
                }
        }
    }

    private void BinaryEffects(BinaryExpr b, Effects fx)
    {
        if (Model.Types.OperatorCallOf(b) is not null)
        {
            fx.Acts = true;
            return;
        }

        var operand = TypeOf(b.Left);
        switch (b.Operator)
        {
            case BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Div or BinaryOp.Rem or BinaryOp.Shl or BinaryOp.Shr:
                if (TypeFacts.IsInteger(operand)) fx.Traps = true;
                else if (!TypeFacts.IsFloat(operand) && !TypeFacts.IsString(operand)) fx.Acts = true;
                break;

            case BinaryOp.AddWrap or BinaryOp.SubWrap or BinaryOp.MulWrap or BinaryOp.BitAnd or BinaryOp.BitXor or BinaryOp.BitOr:
                if (!TypeFacts.IsInteger(operand)) fx.Acts = true;
                break;

            case BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge or BinaryOp.Eq or BinaryOp.Ne:
                if (!Scalar(operand) || !Scalar(TypeOf(b.Right))) fx.Acts = true;
                break;

            case BinaryOp.LogicalAnd or BinaryOp.LogicalOr or BinaryOp.Coalesce:
                break;

            default:
                fx.Acts = true;
                break;
        }
    }

    private static bool Scalar(LyrType type) => type switch
    {
        PrimitiveType p => p.Kind != PrimitiveKind.Void,
        NullType => true,
        Optional o => Scalar(o.Inner),
        _ => false,
    };

    private static bool IsTextual(LyrType type) => type is PrimitiveType { Kind: not PrimitiveKind.Void };

    private void Read(Symbol? symbol, Effects fx)
    {
        switch (symbol)
        {
            case LocalSymbol { IsMutable: true } local:
                if (Model.Types.IsBoxed(local)) fx.ReadsHeap = true;
                else fx.ReadsLocals.Add(local);
                break;
            case LocalSymbol:
            case ParameterSymbol { IsPlace: false }:
            case FunctionSymbol or TypeSymbol or ModuleSymbol or EnumVariantSymbol or ImportBindingSymbol:
                break;
            default:
                // A place parameter, a field read by its bare name, a global that may change, a name nobody resolved.
                fx.ReadsHeap = true;
                break;
        }
    }

    /// <summary>What an assignment, an increment, a <c>&amp;</c> argument or a mutating call does to
    /// what it is aimed at: a plain <c>var</c> is written by name, anything reached through a field,
    /// an index or a reference is the heap's.</summary>
    private void WriteTo(Expr target, Effects fx)
    {
        var root = target;
        while (root is MemberExpr or IndexExpr or PostfixExpr { Operator: PostfixOp.ForceUnwrap })
            root = root switch
            {
                MemberExpr m => m.Target,
                IndexExpr i => i.Target,
                PostfixExpr p => p.Operand,
                _ => root,
            };

        if (root is IdentifierExpr id && SymbolOf(id) is LocalSymbol { IsMutable: true } local && !Model.Types.IsBoxed(local))
            fx.WritesLocals.Add(local);

        if (!ReferenceEquals(root, target) || root is not IdentifierExpr
            || SymbolOf(root) is not LocalSymbol { IsMutable: true } plain || Model.Types.IsBoxed(plain))
            fx.WritesHeap = true;
    }

    /// <summary>Whether a piece of code that is moved (<paramref name="moving"/>) and one it passes
    /// (<paramref name="other"/>) give the same result in either order.</summary>
    public static bool Commute(Effects moving, Effects other)
    {
        if (moving.Unknown || other.Unknown) return false;
        // Two that act cannot trade places, and neither can one that acts and one that may panic: the
        // output before the panic is what tells the orders apart. Two that may only panic can: the
        // program that does is crashing either way, and a refusal here would stop nearly every
        // arithmetic expression.
        if (moving.Acts && other.Acts) return false;
        if (moving.Acts && other.Traps || other.Acts && moving.Traps) return false;
        return !Interferes(moving, other) && !Interferes(other, moving);
    }

    /// <summary>Whether what <paramref name="writer"/> writes is something <paramref name="reader"/> reads.</summary>
    public static bool Disturbs(Effects writer, Effects reader) =>
        writer.Unknown || reader.Unknown || Interferes(writer, reader);

    private static bool Interferes(Effects writer, Effects reader) =>
        reader.ReadsLocals.Overlaps(writer.WritesLocals) || writer.WritesHeap && reader.ReadsHeap;

    // ------------------------------------------------------------------ when a child is evaluated

    public Crossing Cross(Node parent, Node child) => parent switch
    {
        LambdaExpr block when IsInitBlock(block) => Crossing.None,
        LambdaExpr or DeferStmt or ComptimeExpr or ComptimeAssertStmt or QuoteExpr or MacroCallExpr or SpliceExpr or ComptimeIfExpr => Crossing.Deferred,
        WhileStmt or DoWhileStmt or LoopExpr or StructInitRound => Crossing.Repeated,
        ForInStmt f => ReferenceEquals(child, f.Iterable) ? Crossing.None : Crossing.Repeated,
        IfStmt i => ReferenceEquals(child, i.Condition) ? Crossing.None : Crossing.Conditional,
        IfExpr i => ReferenceEquals(child, i.Condition) ? Crossing.None : Crossing.Conditional,
        MatchStmt or MatchExpr => child is MatchArm ? Crossing.Conditional : Crossing.None,
        BinaryExpr { Operator: BinaryOp.LogicalAnd or BinaryOp.LogicalOr or BinaryOp.Coalesce } b
            => ReferenceEquals(child, b.Right) ? Crossing.Conditional : Crossing.None,
        AssignExpr { Operator: BinaryOp.LogicalAnd or BinaryOp.LogicalOr or BinaryOp.Coalesce } a
            => ReferenceEquals(child, a.Value) ? Crossing.Conditional : Crossing.None,
        TryExpr or TryStmt => child is CatchClause ? Crossing.Conditional : Crossing.None,
        LetPatternStmt l => ReferenceEquals(child, l.Else) ? Crossing.Conditional : Crossing.None,
        _ => Crossing.None,
    };

    /// <summary>Why the child of this parent is not evaluated exactly once, here, in words.</summary>
    public string WhyNotOnce(Node parent, Node child) => parent switch
    {
        LambdaExpr => "it is the body of a function value, which has no statement to put the variable before",
        DeferStmt => "it is deferred: a 'defer' runs at the end of the block, not here",
        ComptimeExpr or ComptimeAssertStmt or ComptimeIfExpr or QuoteExpr or MacroCallExpr or SpliceExpr => "it is evaluated when the program is compiled",
        WhileStmt or DoWhileStmt => "it belongs to a loop and is evaluated on every iteration",
        LoopExpr or ForInStmt or StructInitRound => "it belongs to a loop and is evaluated on every iteration",
        IfStmt { Else: IfStmt nested } when ReferenceEquals(child, nested)
            => "the condition of an 'else if' is evaluated only when the conditions before it fail",
        IfStmt or IfExpr => "a branch of an 'if' is evaluated only when its condition says so",
        MatchStmt or MatchExpr => "a match arm is evaluated only when its pattern matches",
        BinaryExpr b => $"the right-hand side of '{OperatorText(b.Operator)}' is evaluated only when the left-hand side asks for it",
        AssignExpr => "the right-hand side of a conditional assignment is evaluated only when the left-hand side asks for it",
        TryExpr or TryStmt => "a 'catch' clause runs only when something is thrown",
        LetPatternStmt => "the 'else' of a 'let' runs only when the pattern fails",
        _ => "it is not evaluated exactly once, here",
    };

    private static string OperatorText(BinaryOp op) => op switch
    {
        BinaryOp.LogicalAnd => "&&",
        BinaryOp.LogicalOr => "||",
        _ => "??",
    };

    /// <summary>The nodes of <paramref name="parent"/> that are evaluated before its child
    /// <paramref name="child"/>, as far as that is known: those written before it, and for the forms
    /// whose order is not the written one, every other operand.</summary>
    public IEnumerable<Node> Before(Node parent, Node child)
    {
        switch (parent)
        {
            case AssignExpr a:
                yield return ReferenceEquals(child, a.Target) ? a.Value : a.Target;
                yield break;

            case BinaryExpr { Operator: BinaryOp.In or BinaryOp.NotIn } b:
                yield return ReferenceEquals(child, b.Left) ? b.Right : b.Left;
                yield break;

            case Block block:
                foreach (var statement in block.Statements)
                {
                    if (ReferenceEquals(statement, child)) yield break;
                    yield return statement;
                }

                yield break;
        }

        // The order of evaluation is the written one only where it is known to be. A call with named
        // arguments, a literal of a struct, a variant or a copy with changes (fields are not
        // necessarily evaluated as written), and a kind the analysis does not know: every other part
        // may come first.
        var anyOrder = parent is CallExpr { ArgumentNames: not null } or StructInitExpr or VariantInitExpr or WithExpr
            || RefactorNodeKinds.Of(parent.GetType()) == NodeVerdict.Opaque;

        // Every part counts, whatever its kind: the holes of an f-string and the fields of a literal
        // are nodes of their own, not expressions, and are no less evaluated for it.
        foreach (var sibling in Walk(parent))
        {
            if (ReferenceEquals(sibling, child))
            {
                if (anyOrder) continue;
                yield break;
            }

            if (sibling is not TypeNode) yield return sibling;
        }
    }

    // ------------------------------------------------------------------ uses of an expression as a place

    /// <summary>Why this expression cannot be replaced by a name for its value, or null: it is
    /// written, or a mutating method is called on it, or its address is passed, or it names what is
    /// called rather than a value.</summary>
    public string? NotAValueSite(Expr expr, IReadOnlyList<Node> path)
    {
        var index = path.Count - 1;
        var current = (Node)expr;
        while (index > 0)
        {
            var parent = path[index - 1];
            switch (parent)
            {
                case MemberExpr m when ReferenceEquals(m.Target, current):
                case IndexExpr i when ReferenceEquals(i.Target, current):
                case PostfixExpr { Operator: PostfixOp.ForceUnwrap }:
                    index--;
                    current = parent;
                    continue;
            }

            break;
        }

        if (index == 0) return null;
        var holder = path[index - 1];
        var reaches = !ReferenceEquals(current, expr);

        switch (holder)
        {
            case AssignExpr a when ReferenceEquals(a.Target, current):
                return "it is written to: a copy of it would be written instead";
            case PostfixExpr { Operator: PostfixOp.Inc or PostfixOp.Dec }:
            case UnaryExpr { Operator: UnaryOp.PreInc or UnaryOp.PreDec }:
                return "it is incremented or decremented: a copy of it would be changed instead";
            case UnaryExpr { Operator: UnaryOp.Place }:
                return "its place is passed by '&': a copy of it would be passed instead";
            case CallExpr call when ReferenceEquals(call.Callee, current):
                if (!reaches) return "it names what is called, not a value";
                break;
        }

        // The receiver of a mutating method: 'a.items.push(x)' changes 'a.items' itself.
        for (var i = index; i >= 1; i--)
        {
            if (path[i] is MemberExpr member && path[i - 1] is CallExpr called && ReferenceEquals(called.Callee, member))
            {
                if (SymbolOf(member) is not FunctionSymbol function) return "it is the receiver of a call whose method is not known";
                if (function.IsMut) return "it is the receiver of a method that changes it: a copy of it would be changed instead";
                break;
            }

            if (path[i] is not (MemberExpr or IndexExpr or PostfixExpr)) break;
        }

        return null;
    }

    // ------------------------------------------------------------------ expected types

    /// <summary>Whether the expression is typed by the place it stands in rather than by itself: a
    /// bare <c>.Red</c>, <c>null</c>, <c>[]</c>, a literal that took the numeric type around it, a
    /// lambda whose parameters are left to be inferred, a call whose type arguments are known only
    /// from where its result goes. Bound to a name of its own, it would have no such place.</summary>
    public bool NeedsExpectedType(Expr expr)
    {
        switch (expr)
        {
            case ImplicitMemberExpr or NullLiteralExpr:
                return true;

            case IntLiteralExpr literal:
                return !LyrType.Equal(TypeOf(literal), literal.Suffix switch
                {
                    IntSuffix.I8 => new PrimitiveType(PrimitiveKind.Int8),
                    IntSuffix.I16 => new PrimitiveType(PrimitiveKind.Int16),
                    IntSuffix.I32 => new PrimitiveType(PrimitiveKind.Int32),
                    IntSuffix.U8 => new PrimitiveType(PrimitiveKind.Uint8),
                    IntSuffix.U16 => new PrimitiveType(PrimitiveKind.Uint16),
                    IntSuffix.U32 => new PrimitiveType(PrimitiveKind.Uint32),
                    IntSuffix.U64 => new PrimitiveType(PrimitiveKind.Uint),
                    _ => LyrType.Int,
                });

            case FloatLiteralExpr literal:
                return !LyrType.Equal(TypeOf(literal),
                    literal.Suffix == FloatSuffix.F32 ? new PrimitiveType(PrimitiveKind.Float32) : LyrType.Float);

            case UnaryExpr { Operator: UnaryOp.Neg } negated:
                return NeedsExpectedType(negated.Operand);

            case BinaryExpr { Operator: BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Div or BinaryOp.Rem } b:
                return NeedsExpectedType(b.Left) && NeedsExpectedType(b.Right);

            case ArrayLitExpr array:
                return array.Elements.Length == 0 || array.Elements.Any(NeedsExpectedType);

            case TupleLitExpr tuple:
                return tuple.Elements.Any(NeedsExpectedType);

            case IfExpr i:
                return NeedsExpectedType(i.Then) && NeedsExpectedType(i.Else);

            case MatchExpr m:
                return m.Arms.Length > 0 && m.Arms.All(a => a.Body is Expr body && NeedsExpectedType(body));

            case BlockExpr { Block.Tail: { } tail }:
                return NeedsExpectedType(tail.Expr);

            case TryExpr t:
                return NeedsExpectedType(t.Value);

            case LambdaExpr lambda:
                return !IsInitBlock(lambda) && lambda.Parameters.Any(p => p.Type is null && p.Pattern is null);

            case StructInitExpr { IsImplicit: true }:
                return true;

            case CallExpr call:
                return CallNeedsExpectedType(call);

            default:
                return false;
        }
    }

    private bool CallNeedsExpectedType(CallExpr call)
    {
        if (call.TypeArguments is { Length: > 0 }) return false;

        // 'Vec.new()': the type's own arguments are left out.
        if (call.Callee is MemberExpr { Target: IdentifierExpr named } && SymbolOf(named) is TypeSymbol { Generics.Length: > 0 })
            return true;

        // A type parameter that only the result mentions can come from nowhere but the context.
        if (SymbolOf(call.Callee) is FunctionSymbol { Declaration: FunctionDecl { Generics.Length: > 0 } declaration })
        {
            var inParameters = new HashSet<string>();
            foreach (var parameter in declaration.Parameters) NamesIn(parameter.Type, inParameters);
            var inResult = new HashSet<string>();
            if (declaration.ReturnType is not null) NamesIn(declaration.ReturnType, inResult);
            return declaration.Generics.Any(g => inResult.Contains(g.Name) && !inParameters.Contains(g.Name));
        }

        return false;
    }

    private static void NamesIn(Node type, HashSet<string> names)
    {
        if (type is NamedType named) foreach (var name in named.Path) names.Add(name);
        foreach (var child in Walk(type)) NamesIn(child, names);
    }

    // ------------------------------------------------------------------ the same expression

    /// <summary>Whether two expressions are the same computation: the same shape, the same literals,
    /// names that mean the same symbols, and the same type at every node. Only the forms that can be
    /// shared are compared; every other form is different from everything.</summary>
    public bool SameExpr(Expr a, Expr b)
    {
        if (a.GetType() != b.GetType() || !LyrType.Equal(TypeOf(a), TypeOf(b))) return false;

        switch (a, b)
        {
            case (IntLiteralExpr x, IntLiteralExpr y): return x.Value == y.Value && x.Suffix == y.Suffix;
            case (FloatLiteralExpr x, FloatLiteralExpr y): return x.Value.Equals(y.Value) && x.Suffix == y.Suffix;
            case (StringLiteralExpr x, StringLiteralExpr y): return x.Value == y.Value;
            case (CharLiteralExpr x, CharLiteralExpr y): return x.CodePoint == y.CodePoint;
            case (BoolLiteralExpr x, BoolLiteralExpr y): return x.Value == y.Value;
            case (ThisExpr, ThisExpr): return true;
            case (IdentifierExpr x, IdentifierExpr y):
                return SymbolOf(x) is { } symbol && ReferenceEquals(symbol, SymbolOf(y));
            case (MemberExpr x, MemberExpr y):
                return x.Member == y.Member && x.IsOptional == y.IsOptional && SameExpr(x.Target, y.Target);
            case (UnaryExpr x, UnaryExpr y):
                return x.Operator == y.Operator && x.Operator is UnaryOp.Not or UnaryOp.Neg or UnaryOp.BitNot
                    && SameExpr(x.Operand, y.Operand);
            case (PostfixExpr x, PostfixExpr y):
                return x.Operator == PostfixOp.ForceUnwrap && y.Operator == PostfixOp.ForceUnwrap && SameExpr(x.Operand, y.Operand);
            case (BinaryExpr x, BinaryExpr y):
                return x.Operator == y.Operator && SameExpr(x.Left, y.Left) && SameExpr(x.Right, y.Right);
            case (IndexExpr x, IndexExpr y):
                return SameExpr(x.Target, y.Target) && SameExpr(x.Index, y.Index);
            case (CastExpr x, CastExpr y):
                return SameExpr(x.Operand, y.Operand) && TextOf(x.Type.Span) == TextOf(y.Type.Span);
            case (TupleLitExpr x, TupleLitExpr y):
                return x.Elements.Length == y.Elements.Length
                    && x.Elements.Zip(y.Elements).All(pair => SameExpr(pair.First, pair.Second));
            default:
                return false;
        }
    }

    // ------------------------------------------------------------------ writing a type

    private ModuleSymbol? _module;

    public ModuleSymbol? ModuleOfFile
    {
        get
        {
            if (_module is not null) return _module;
            foreach (var module in Model.Compilation.Modules)
                if (ReferenceEquals(Model.Compilation.AstOf(module), Root)) return _module = module;
            return null;
        }
    }

    /// <summary>Whether this name, written in this file, means this symbol.</summary>
    public bool NameMeans(string name, Symbol symbol)
    {
        var scope = ModuleOfFile?.Members;
        return scope?.Lookup(name, found => ReferenceEquals(ReferenceProvider.Target(found), symbol)) is not null;
    }

    /// <summary>The type as source can write it where this file stands, or null where it cannot:
    /// a type no source names, or one whose name this file does not have in scope.</summary>
    public string? TypeText(LyrType type)
    {
        if (!Writable(type)) return null;
        var fits = true;
        var text = TypeFacts.Display(type, symbol =>
        {
            if (!NameMeans(symbol.Name, symbol)) fits = false;
            return symbol.Name;
        });
        return fits ? text : null;
    }

    private static bool Writable(LyrType type) => type switch
    {
        PrimitiveType p => p.Kind != PrimitiveKind.Void,
        NamedRef or TypeParamType => true,
        GenericInstance { Fixations: null or { Length: 0 }, Throws: null } g => g.Arguments.All(Writable),
        Optional o => Writable(o.Inner),
        ArrayOf a => Writable(a.Element),
        InlineArrayOf a => Writable(a.Element),
        TupleOf t => t.Elements.All(Writable),
        FnType { IsC: false, Throws.Length: 0 } f => f.Parameters.All(Writable) && (LyrType.Equal(f.Return, LyrType.Void) || Writable(f.Return)),
        _ => false,
    };

    // ------------------------------------------------------------------ names

    /// <summary>Every name a declaration or a use spells inside <paramref name="scope"/>, and the
    /// names that stand at module level or in the prelude: a new local must be none of them, or it
    /// could take the place of one at a use.</summary>
    public HashSet<string> NamesAround(Node scope)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        Collect(scope, names);
        return names;
    }

    private static void Collect(Node node, HashSet<string> names)
    {
        switch (node)
        {
            case IdentifierExpr id: names.Add(id.Name); break;
            case BindingStmt b: names.Add(b.Name); break;
            case LambdaParam p: names.Add(p.Name); break;
            case Param p: names.Add(p.Name); break;
            case ForInStmt f: names.Add(f.Variable); break;
            case CatchClause { BindingName: { } name }: names.Add(name); break;
            case BindingPattern b: names.Add(b.Name); break;
            case TypePattern { Name: { } name }: names.Add(name); break;
            case TypeSetPattern { Name: { } name }: names.Add(name); break;
            case RestPattern { Name: { } name }: names.Add(name); break;
            case FieldPattern f: names.Add(f.Name); break;
            case StructInitField { IsShorthand: true } f: names.Add(f.Name); break;
        }

        foreach (var child in Walk(node)) Collect(child, names);
    }

    /// <summary>Whether this name is already something at module level, in what the module imports,
    /// or in the prelude.</summary>
    public bool IsTakenOutside(string name) => ModuleOfFile?.Members.Lookup(name) is not null;

    // ------------------------------------------------------------------ where text goes

    public string LineEnding => Text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    /// <summary>The whitespace that stands before the offset on its line when nothing else does,
    /// or null when something does.</summary>
    public string? IndentIfFirstOnLine(int offset)
    {
        var lineStart = Text.LastIndexOf('\n', Math.Max(0, offset - 1)) + 1;
        if (offset == 0) lineStart = 0;
        var before = Text[lineStart..offset];
        return before.All(c => c is ' ' or '\t') ? before : null;
    }

    public Protocol.Range RangeOf(int start, int end) => new()
    {
        Start = SpanMapper.ToPosition(Sources, File, start),
        End = SpanMapper.ToPosition(Sources, File, end),
    };
}
