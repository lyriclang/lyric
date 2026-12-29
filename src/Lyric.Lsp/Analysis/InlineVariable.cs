using Lyric.AST;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Lsp.Analysis;

/// <summary>
/// Inline variable: replaces each use of a local <c>let</c> by its initializer and deletes the
/// declaration.
///
/// <para>The initializer moves from where it is declared to where it is used, so the same question
/// as in <see cref="ExtractVariable"/> runs the other way: does anything evaluated in between
/// trade places with it, and is it still evaluated exactly as often as before? An initializer that
/// reads nothing that can change and does nothing (<see cref="Effects.Free"/>) can go anywhere; one
/// that is merely pure may go into a branch; one that acts, or can panic, must land in the one place
/// it is evaluated once, with only what commutes with it in between.</para>
///
/// <para>A comment above the declaration stays: it may describe more than the name. One at the end
/// of the declaration's own line goes with it.</para>
/// </summary>
internal static class InlineVariable
{
    private sealed record Use(IdentifierExpr Node, List<Node> Trail);

    private sealed record Declaration(string Name, int Start, Node Scope);

    public static Outcome Offer(RefactorFacts f, int offset)
    {
        var path = NodeFinder.PathAt(f.Root, f.File, offset);
        Symbol? symbol = null;
        var onDeclaration = false;
        for (var i = path.Count - 1; i >= 0 && symbol is null; i--)
        {
            switch (path[i])
            {
                case IdentifierExpr id when f.SymbolOf(id) is LocalSymbol local:
                    symbol = local;
                    break;
                case BindingStmt b when offset >= b.NameSpan.Start && offset <= b.NameSpan.End && f.SymbolOf(b) is LocalSymbol local:
                    symbol = local;
                    onDeclaration = true;
                    break;
                case ForInStmt loop when offset >= loop.NameSpan.Start && offset <= loop.NameSpan.End && f.SymbolOf(loop) is LocalSymbol bound:
                    symbol = bound;
                    onDeclaration = true;
                    break;
                case CatchClause clause when offset >= clause.NameSpan.Start && offset <= clause.NameSpan.End && f.SymbolOf(clause) is LocalSymbol bound:
                    symbol = bound;
                    onDeclaration = true;
                    break;
                case BindingPattern pattern when f.SymbolOf(pattern) is LocalSymbol bound:
                    symbol = bound;
                    onDeclaration = true;
                    break;
            }
        }

        if (symbol is not LocalSymbol variable)
            return Outcome.Refused("put the cursor on a local variable", candidate: false);

        return Of(f, variable, onDeclaration);
    }

    private static Outcome Of(RefactorFacts f, LocalSymbol variable, bool onDeclaration)
    {
        Outcome Refuse(string reason) => Outcome.Refused(reason, onDeclaration);

        if (variable.Declaration is not BindingStmt declaration)
            return Refuse($"'{variable.Name}' is bound by a pattern, a loop or a catch, not by a plain 'let' with a value to put in its place");
        if (declaration.Span.File != f.File) return Refuse("its declaration is in another file");
        if (declaration.IsConst) return Refuse($"'{variable.Name}' is a 'const': it is evaluated while translating, and can be a length or a pattern");
        if (declaration.IsMutable) return Refuse($"'{variable.Name}' is a 'var': it may have another value at a use than it had when it was declared");
        if (declaration.LocalFunction) return Refuse($"'{variable.Name}' is a local function");
        if (declaration.Initializer is not { } initializer) return Refuse($"'{variable.Name}' has no initializer");
        if (declaration.Cleanup is not null) return Refuse($"'{variable.Name}' has a 'defer' of its own that runs when it goes out of scope");

        var declarationPath = RefactorFacts.PathTo(f.Root, declaration);
        if (declarationPath.Count < 2 || declarationPath[^2] is not Block block)
            return Refuse($"'{variable.Name}' is not declared directly in a block");
        var index = Array.IndexOf(block.Statements, declaration);

        var uses = new List<Use>();
        var declarations = new List<Declaration>();
        var unreplaceable = false;
        for (var k = index + 1; k < block.Statements.Length; k++)
            Collect(f, variable, block.Statements[k], [block], uses, declarations, ref unreplaceable);

        if (uses.Count == 0) return Refuse($"'{variable.Name}' is never used; remove the declaration instead");
        if (unreplaceable) return Refuse($"'{variable.Name}' is used where an expression cannot be put, in a pattern or a type");

        var fx = f.Of(initializer);
        if (fx.Unknown) return Refuse("its initializer holds something the refactoring does not understand");
        var many = uses.Count > 1;
        if (many && fx.Acts)
            return Refuse($"its initializer does something, and '{variable.Name}' is used {uses.Count} times: each use would do it again");
        if (many && (fx.Allocates || fx.HasLambda))
            return Refuse($"its initializer makes an object, and '{variable.Name}' is used {uses.Count} times: each use would make another");
        if (fx.Leaves) return Refuse("its initializer can leave the function or the loop");

        var initializerType = f.TypeOf(initializer);
        if (declaration.Type is not null
            && (!LyrType.Equal(initializerType, variable.Type) || f.NeedsExpectedType(initializer)))
            return Refuse($"the declared type of '{variable.Name}' decides what its value is; without it the value would mean something else");

        var initializerText = f.TextOf(initializer.Span);
        var captured = Referenced(f, initializer);

        var edits = new List<SourceEdit>();
        foreach (var use in uses)
        {
            if (Misplaced(f, use, block, index, fx) is { } why) return Refuse(why);

            foreach (var other in declarations)
                if (captured.Contains(other.Name) && other.Start > declaration.Span.Start && other.Start < use.Node.Span.Start
                    && other.Scope.Span.File == use.Node.Span.File && other.Scope.Span.Start <= use.Node.Span.Start
                    && other.Scope.Span.End >= use.Node.Span.End)
                    return Refuse($"'{other.Name}' means something else at a use of '{variable.Name}' than in its initializer");

            if (Replacement(f, use, initializer, initializerText) is not { } edit)
                return Refuse($"the initializer cannot be written inside an f-string hole");
            edits.Add(edit);
        }

        edits.Add(Deletion(f, declaration));

        var title = many ? $"Inline variable '{variable.Name}' ({uses.Count} uses)" : $"Inline variable '{variable.Name}'";
        return new Outcome([new Proposal(title, edits)], null, Candidate: true);
    }

    private static HashSet<string> Referenced(RefactorFacts f, Expr initializer)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        void Look(Node node)
        {
            if (node is IdentifierExpr id) names.Add(id.Name);
            foreach (var child in RefactorFacts.Walk(node)) Look(child);
        }

        Look(initializer);
        return names;
    }

    // ------------------------------------------------------------------ the uses

    private static void Collect(
        RefactorFacts f, LocalSymbol variable, Node node, List<Node> trail,
        List<Use> uses, List<Declaration> declarations, ref bool unreplaceable)
    {
        trail.Add(node);

        if (node is IdentifierExpr id && ReferenceEquals(f.SymbolOf(id), variable))
        {
            if (trail.Any(n => n is Pattern or TypeNode)) unreplaceable = true;
            else uses.Add(new Use(id, [.. trail]));
        }

        DeclaredBy(f, node, trail, declarations);

        foreach (var child in RefactorFacts.Walk(node))
            Collect(f, variable, child, trail, uses, declarations, ref unreplaceable);

        trail.RemoveAt(trail.Count - 1);
    }

    private static void DeclaredBy(RefactorFacts f, Node node, List<Node> trail, List<Declaration> declarations)
    {
        switch (node)
        {
            case BindingStmt b:
                declarations.Add(new Declaration(b.Name, b.NameSpan.Start, NearestScope(trail, skipSelf: true)));
                break;
            case LambdaParam p:
                declarations.Add(new Declaration(p.Name, p.NameSpan.Start, NearestScope(trail, skipSelf: false)));
                break;
            case ForInStmt loop:
                declarations.Add(new Declaration(loop.Variable, loop.NameSpan.Start, loop));
                break;
            case CatchClause { BindingName: { } name } clause:
                declarations.Add(new Declaration(name, clause.NameSpan.Start, clause));
                break;
            case BindingPattern pattern:
                declarations.Add(new Declaration(pattern.Name, pattern.Span.Start, NearestScope(trail, skipSelf: true)));
                break;
            case TypePattern { Name: { } name } pattern:
                declarations.Add(new Declaration(name, pattern.NameSpan.Start, NearestScope(trail, skipSelf: true)));
                break;
            case TypeSetPattern { Name: { } name } pattern:
                declarations.Add(new Declaration(name, pattern.NameSpan.Start, NearestScope(trail, skipSelf: true)));
                break;
            case RestPattern { Name: { } name } pattern:
                declarations.Add(new Declaration(name, pattern.NameSpan.Start, NearestScope(trail, skipSelf: true)));
                break;
            case FieldPattern { Pattern: null } field:
                declarations.Add(new Declaration(field.Name, field.Span.Start, NearestScope(trail, skipSelf: true)));
                break;
        }
    }

    /// <summary>The node whose extent a name declared here can be seen in: the closest block,
    /// loop, arm, catch, function value or <c>if</c> around it. Wider than the language's rule in
    /// places, which only makes a refusal wider.</summary>
    private static Node NearestScope(List<Node> trail, bool skipSelf)
    {
        for (var i = trail.Count - (skipSelf ? 2 : 1); i >= 0; i--)
            if (trail[i] is Block or LambdaExpr or MatchArm or CatchClause or IfStmt or WhileStmt or ForInStmt or FunctionDecl)
                return trail[i];
        return trail[0];
    }

    /// <summary>Why the initializer cannot be evaluated where this use is, or null.</summary>
    private static string? Misplaced(RefactorFacts f, Use use, Block block, int declared, Effects fx)
    {
        if (fx.Free) return null;

        var trail = use.Trail;
        for (var i = 0; i + 1 < trail.Count; i++)
        {
            switch (f.Cross(trail[i], trail[i + 1]))
            {
                case Crossing.Deferred or Crossing.Repeated:
                    return "it is used where it would be evaluated later or more than once: " + f.WhyNotOnce(trail[i], trail[i + 1]);
                case Crossing.Conditional when !fx.Pure:
                    return "it would be evaluated only sometimes: " + f.WhyNotOnce(trail[i], trail[i + 1]);
            }
        }

        var between = new List<Node>();
        var at = Array.IndexOf(block.Statements, trail[1]);
        for (var k = declared + 1; k < at; k++) between.Add(block.Statements[k]);
        for (var i = 1; i + 1 < trail.Count; i++) between.AddRange(f.Before(trail[i], trail[i + 1]));

        foreach (var other in between)
            if (!RefactorFacts.Commute(fx, f.Of(other)))
                return $"'{Shorten(f.TextOf(other.Span))}' comes between the declaration and a use, and acts or changes what the initializer reads";

        return null;
    }

    private static string Shorten(string text)
    {
        var line = text.Split('\n')[0].Trim();
        return line.Length > 40 ? line[..37] + "..." : line;
    }

    // ------------------------------------------------------------------ the text

    private static SourceEdit? Replacement(RefactorFacts f, Use use, Expr initializer, string initializerText)
    {
        var parent = use.Trail.Count >= 2 ? use.Trail[^2] : null;

        if (parent is InterpHole && initializerText.Contains('\n')) return null;

        var text = Grouping.NeedsParens(initializer, parent, use.Node, f) && !AlreadyGrouped(f, use.Node)
            ? "(" + initializerText + ")"
            : initializerText;

        // 'P { x }' is short for 'P { x = x }': the field keeps its name, and the value is the initializer.
        if (f.ShorthandName(parent, use.Node) is { } field)
            text = $"{field} = {initializerText}";

        return new SourceEdit(use.Node.Span.Start, use.Node.Span.End, text);
    }

    private static bool AlreadyGrouped(RefactorFacts f, Node use)
    {
        var before = use.Span.Start - 1;
        while (before >= 0 && char.IsWhiteSpace(f.Text[before])) before--;
        var after = use.Span.End;
        while (after < f.Text.Length && char.IsWhiteSpace(f.Text[after])) after++;
        return before >= 0 && after < f.Text.Length && f.Text[before] == '(' && f.Text[after] == ')';
    }

    private static SourceEdit Deletion(RefactorFacts f, BindingStmt declaration)
    {
        var text = f.Text;
        var start = declaration.Span.Start;
        var end = declaration.Span.End;
        if (end < text.Length && text[end] == ';') end++;

        var lineEnd = text.IndexOf('\n', end);
        if (lineEnd < 0) lineEnd = text.Length;
        var rest = text[end..lineEnd].Trim();

        if (f.IndentIfFirstOnLine(start) is { } indent && (rest.Length == 0 || rest.StartsWith("//", StringComparison.Ordinal)))
            return new SourceEdit(start - indent.Length, Math.Min(lineEnd + 1, text.Length), "");

        while (end < text.Length && text[end] is ' ' or '\t') end++;
        return new SourceEdit(start, end, "");
    }
}

/// <summary>Where an expression written in place of a name needs parentheses to keep its grouping.</summary>
internal static class Grouping
{
    private const int Atom = 100;

    private const int Prefix = 30;

    private static int Level(BinaryOp op) => op switch
    {
        BinaryOp.Mul or BinaryOp.Div or BinaryOp.Rem or BinaryOp.MulWrap => 25,
        BinaryOp.Add or BinaryOp.Sub or BinaryOp.AddWrap or BinaryOp.SubWrap => 23,
        BinaryOp.Shl or BinaryOp.Shr => 21,
        BinaryOp.BitAnd => 17,
        BinaryOp.BitXor => 15,
        BinaryOp.BitOr => 13,
        BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge or BinaryOp.In or BinaryOp.NotIn => 11,
        BinaryOp.Eq or BinaryOp.Ne => 9,
        BinaryOp.LogicalAnd => 7,
        BinaryOp.LogicalOr => 5,
        _ => 2,
    };

    /// <summary>The comparisons, the equalities and the ranges do not chain; the rest of the
    /// operators group to the left, except <c>??</c>.</summary>
    private static bool ChainsLeft(int level) => level is not (11 or 9 or 19 or 2);

    private static int LevelOf(Expr expr) => expr switch
    {
        BinaryExpr b => Level(b.Operator),
        CastExpr => 27,
        TypeTestExpr => 11,
        RangeExpr or SliceRangeExpr => 19,
        UnaryExpr => Prefix,
        AssignExpr or IfExpr or MatchExpr or LambdaExpr or TryExpr or ThrowExpr or ComptimeExpr or WithExpr or BlockExpr
            or LoopExpr or ComptimeIfExpr or LetCondExpr => 0,
        _ => Atom,
    };

    public static bool NeedsParens(Expr expr, Node? parent, Expr use, RefactorFacts f)
    {
        var level = LevelOf(expr);

        // A number glued to a dot is a different token: '1.abs()'.
        if (level == Atom)
            return parent is MemberExpr member && ReferenceEquals(member.Target, use) && expr is IntLiteralExpr or FloatLiteralExpr
                || parent is MemberExpr or IndexExpr or WithExpr or PostfixExpr && expr is StructInitExpr or VariantInitExpr;

        switch (parent)
        {
            case BinaryExpr b:
            {
                var outer = Level(b.Operator);
                if (level != outer) return level < outer;
                return !(ChainsLeft(outer) && ReferenceEquals(b.Left, use)) && !(outer == 2 && ReferenceEquals(b.Right, use));
            }

            case CastExpr or TypeTestExpr:
            {
                var outer = parent is CastExpr ? 27 : 11;
                return level < outer || level == outer && outer != 27;
            }

            case RangeExpr or SliceRangeExpr:
                return level <= 19;

            case UnaryExpr:
                return true;

            case PostfixExpr or MemberExpr or IndexExpr or WithExpr or FieldByInfoExpr:
                return !(parent is IndexExpr index && ReferenceEquals(index.Index, use));

            case CallExpr call:
                return ReferenceEquals(call.Callee, use);

            case IfExpr i:
                return !ReferenceEquals(i.Condition, use);

            case InterpHole:
                return level == 0 || f.TextOf(expr.Span).Contains(':', StringComparison.Ordinal);

            default:
                // A binding's value, an argument, an element, a field's value, a return: delimited already.
                return false;
        }
    }
}
