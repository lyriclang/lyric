using Lyric.AST;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Lsp.Analysis;

/// <summary>A change to the text of one file, in offsets of that text.</summary>
internal sealed record SourceEdit(int Start, int End, string Text);

/// <summary>One thing a refactoring offers: what it is called and what it writes.</summary>
internal sealed record Proposal(string Title, IReadOnlyList<SourceEdit> Edits);

/// <summary>
/// What a refactoring made of a request: the proposals, or the reason there are none. A
/// <see cref="Candidate"/> is a request that was clearly aimed at the refactoring — a selection that
/// is one expression, a cursor on a local's name — whether or not it could be done.
/// </summary>
internal sealed record Outcome(IReadOnlyList<Proposal> Proposals, string? Refusal, bool Candidate)
{
    public static Outcome Refused(string reason, bool candidate = true) => new([], reason, candidate);
}

/// <summary>
/// Extract variable: binds the selected expression to a new <c>let</c> just before the statement it
/// is in, and uses the name in its place.
///
/// <para>The new binding is evaluated BEFORE the statement, so the whole question is whether that
/// changes anything: whether the expression is evaluated at all, how often, and in which order
/// against what the statement does before it. Each way it could is a refusal with its reason.
/// What stays unrefused is the case that meaning is the same by construction — the expression is
/// evaluated exactly once, as the statement starts, and everything the statement evaluates before
/// it commutes with it.</para>
///
/// <para>A second proposal replaces every other occurrence of a pure expression too, where each can
/// share the value: it is visible there, nothing it reads is written in between, and sharing it
/// makes no two objects one.</para>
/// </summary>
internal static class ExtractVariable
{
    public static Outcome Offer(RefactorFacts f, int start, int end)
    {
        while (start < end && char.IsWhiteSpace(f.Text[start])) start++;
        while (end > start && char.IsWhiteSpace(f.Text[end - 1])) end--;
        if (start >= end) return Outcome.Refused("select an expression to extract", candidate: false);

        var expr = f.ExprExactly(start, end);
        if (expr is null && f.Text[start] == '(' && f.Text[end - 1] == ')')
        {
            var (innerStart, innerEnd) = (start + 1, end - 1);
            while (innerStart < innerEnd && char.IsWhiteSpace(f.Text[innerStart])) innerStart++;
            while (innerEnd > innerStart && char.IsWhiteSpace(f.Text[innerEnd - 1])) innerEnd--;
            expr = f.ExprExactly(innerStart, innerEnd);
        }

        return expr is null
            ? Outcome.Refused("the selection is not exactly one expression", candidate: false)
            : Of(f, expr);
    }

    private static Outcome Of(RefactorFacts f, Expr expr)
    {
        var path = RefactorFacts.PathTo(f.Root, expr);
        if (path.Count == 0) return Outcome.Refused("the expression is not in this file's own text");

        // The statement the binding goes before: the innermost one that stands in a block.
        var at = -1;
        for (var i = path.Count - 2; i >= 1; i--)
            if (path[i] is Stmt && path[i - 1] is Block) { at = i; break; }
        if (at < 0)
            return Outcome.Refused("it is not inside a statement: a default value, a global or a field has no statement to put a variable before");

        if (path[at] is BindingStmt { IsConst: true })
            return Outcome.Refused("it is part of a 'const', which reads no 'let'");

        var statement = (Stmt)path[at];
        var block = (Block)path[at - 1];
        var down = path.Skip(at).ToList();

        if (down.Any(n => n is TypeNode or Pattern or Decl or Param))
            return Outcome.Refused("it is part of a type, a pattern or a declaration, not an expression the statement evaluates");

        if (expr is AssignExpr or LetCondExpr or ErrorExpr or QuoteExpr or MacroCallExpr or SpliceExpr or AtIdentifierExpr
            or TypePathExpr or FieldByInfoExpr or PayloadByInfoExpr or ComptimeExpr or ComptimeIfExpr or ThrowExpr
            or RangeExpr or SliceRangeExpr or UnaryExpr { Operator: UnaryOp.Place or UnaryOp.FromEnd })
            return Outcome.Refused("this kind of expression is not a value that can be bound to a name");

        var type = f.TypeOf(expr);
        if (type.IsError || f.Model.Types.IsRefused(expr))
            return Outcome.Refused("the compiler reports an error in this expression; fix it first");
        if (type is NeverType)
            return Outcome.Refused("its type is never: it does not produce a value");
        if (LyrType.Equal(type, LyrType.Void))
            return Outcome.Refused("its type is void: it produces no value to bind");
        if (type is NonValueType or RangeOf)
            return Outcome.Refused("it names a type, a module or a range, not a value");

        if (down is [.., ExprStmt wholeStatement, _] && ReferenceEquals(wholeStatement.Expr, expr))
            return Outcome.Refused("it is the whole statement; a bare name would not be one");

        if (f.NotAValueSite(expr, path) is { } place) return Outcome.Refused(place);

        var fx = f.Of(expr);
        if (fx.Unknown) return Outcome.Refused("it holds something the refactoring does not understand (a macro, a quote, or a form it has no rule for)");
        if (fx.Leaves) return Outcome.Refused("it can leave the function or the loop ('return', 'break', 'continue', 'yield' or 'throw'), which a binding before the statement would do too early");

        if (fx.Acts && down.Take(down.Count - 1).Any(n => n is TryExpr))
            return Outcome.Refused("it stands inside a 'try', which would no longer cover it once it is bound before");

        var earlier = new List<Node>();
        for (var i = 0; i + 1 < down.Count; i++)
        {
            if (f.Cross(down[i], down[i + 1]) != Crossing.None)
                return Outcome.Refused("it would be evaluated even when it is not now: " + f.WhyNotOnce(down[i], down[i + 1]));
            earlier.AddRange(f.Before(down[i], down[i + 1]));
        }

        foreach (var other in earlier)
            if (!RefactorFacts.Commute(fx, f.Of(other)))
                return Outcome.Refused(
                    $"it would be evaluated before '{Shorten(f.TextOf(other.Span))}', which acts or changes what it reads, and the order is visible");

        if (DeclaredInStatementOutsideIt(f, expr, statement) is { } declared)
            return Outcome.Refused($"it uses '{declared}', which the statement itself introduces");

        string? annotation = null;
        if (f.NeedsExpectedType(expr))
        {
            annotation = f.TypeText(type);
            if (annotation is null)
                return Outcome.Refused("its type comes from where it is used, and that type cannot be written here: write the type by hand");
        }

        var name = FreshName(f, path, at, expr);
        var exprText = f.TextOf(expr.Span);
        var indent = f.IndentIfFirstOnLine(statement.Span.Start);
        var binding = $"let {name}{(annotation is null ? "" : ": " + annotation)} = {exprText};"
            + (indent is null ? " " : f.LineEnding + indent);

        var proposals = new List<Proposal>
        {
            new($"Extract variable '{name}'", Build(f, statement, binding, [(expr, path)], name)),
        };

        var others = Occurrences(f, expr, fx, block, statement, name);
        if (others.Count > 0)
            proposals.Add(new($"Extract variable '{name}', replacing all {others.Count + 1} occurrences",
                Build(f, statement, binding, [(expr, path), .. others], name)));

        return new Outcome(proposals, null, Candidate: true);
    }

    private static string Shorten(string text)
    {
        var line = text.Split('\n')[0].Trim();
        return line.Length > 40 ? line[..37] + "..." : line;
    }

    /// <summary>The name of a symbol the expression reads that the statement declares — in a pattern
    /// of its condition, say — and the binding would then run before.</summary>
    private static string? DeclaredInStatementOutsideIt(RefactorFacts f, Expr expr, Stmt statement)
    {
        string? found = null;
        void Look(Node node)
        {
            if (found is not null) return;
            if (node is IdentifierExpr id && f.SymbolOf(id) is { Declaration: { } declaration }
                && declaration.Span.File == statement.Span.File
                && declaration.Span.Start >= statement.Span.Start && declaration.Span.End <= statement.Span.End
                && !(declaration.Span.Start >= expr.Span.Start && declaration.Span.End <= expr.Span.End))
                found = id.Name;
            foreach (var child in RefactorFacts.Walk(node)) Look(child);
        }

        Look(expr);
        return found;
    }

    // ------------------------------------------------------------------ the name

    private static string FreshName(RefactorFacts f, IReadOnlyList<Node> path, int at, Expr expr)
    {
        var taken = f.NamesAround(path.Count > 1 ? path[1] : path[at]);
        bool Free(string candidate) =>
            RenameProvider.IsIdentifier(candidate) && !taken.Contains(candidate) && !f.IsTakenOutside(candidate)
            && NamingConvention.Conforms(candidate, NameForm.Camel);

        if (Derived(expr) is { } derived && Free(derived)) return derived;
        if (Free("value")) return "value";
        for (var n = 2; ; n++)
            if (Free("value" + n)) return "value" + n;
    }

    private static string? Derived(Expr expr)
    {
        var raw = expr switch
        {
            CallExpr { Callee: IdentifierExpr id } => id.Name,
            CallExpr { Callee: MemberExpr member } => member.Member,
            MemberExpr member => member.Member,
            _ => null,
        };
        return raw is null ? null : NamingConvention.Suggest(raw.TrimStart('_'), NameForm.Camel);
    }

    // ------------------------------------------------------------------ the other occurrences

    /// <summary>The occurrences of the same pure expression that can share the binding, each with
    /// the path to it. Each is in this block, from the statement on, so the binding is visible; none
    /// is in a loop or a function value, where one value would stand for many evaluations; and
    /// everything evaluated between the binding and it leaves what the expression reads alone.</summary>
    private static List<(Expr, List<Node>)> Occurrences(
        RefactorFacts f, Expr expr, Effects fx, Block block, Stmt statement, string name)
    {
        var found = new List<(Expr, List<Node>)>();
        if (fx.Acts || fx.Allocates || fx.HasLambda || fx.Leaves) return found;

        var first = Array.IndexOf(block.Statements, statement);
        var trail = new List<Node> { block };

        for (var k = first; k < block.Statements.Length; k++)
            Visit(block.Statements[k]);

        return found;

        void Visit(Node node)
        {
            trail.Add(node);

            if (node is Expr candidate && !ReferenceEquals(candidate, expr) && f.SameExpr(candidate, expr)
                && f.NotAValueSite(candidate, trail) is null && Shares())
            {
                found.Add((candidate, [.. trail]));
                trail.RemoveAt(trail.Count - 1);
                return;
            }

            foreach (var child in RefactorFacts.Walk(node))
            {
                if (child is TypeNode or Pattern || ReferenceEquals(child, expr)) continue;
                if (f.Cross(node, child) is Crossing.Repeated or Crossing.Deferred) continue;
                Visit(child);
            }

            trail.RemoveAt(trail.Count - 1);
        }

        // Whether everything evaluated between the binding and the end of the trail leaves alone what
        // the expression reads.
        bool Shares()
        {
            var at = Array.IndexOf(block.Statements, trail[1]);
            for (var k = first; k < at; k++)
                if (RefactorFacts.Disturbs(f.Of(block.Statements[k]), fx)) return false;

            for (var i = 1; i + 1 < trail.Count; i++)
                foreach (var other in f.Before(trail[i], trail[i + 1]))
                    if (RefactorFacts.Disturbs(f.Of(other), fx)) return false;

            return true;
        }
    }

    // ------------------------------------------------------------------ the edits

    private static List<SourceEdit> Build(
        RefactorFacts f, Stmt statement, string binding, IEnumerable<(Expr Use, List<Node> Path)> uses, string name)
    {
        var edits = new List<SourceEdit>();
        var at = statement.Span.Start;
        var merged = false;

        foreach (var (use, path) in uses)
        {
            var text = path.Count >= 2 && f.ShorthandName(path[^2], use) is { } field
                ? $"{field} = {name}"
                : name;
            if (use.Span.Start == at)
            {
                edits.Add(new SourceEdit(at, use.Span.End, binding + text));
                merged = true;
            }
            else
            {
                edits.Add(new SourceEdit(use.Span.Start, use.Span.End, text));
            }
        }

        if (!merged) edits.Add(new SourceEdit(at, at, binding));
        return edits;
    }
}
