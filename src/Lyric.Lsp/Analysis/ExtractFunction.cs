using System.Text;
using Lyric.AST;
using Lyric.Core;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Lsp.Analysis;

/// <summary>
/// Extract function: moves whole statements, or one expression, into a new function and puts a call
/// in their place.
///
/// <para>What the new function takes and gives is what the code does to the names around it. A name
/// declared outside and only read becomes a parameter. A <c>var</c> that is written, or a <c>&amp;</c>
/// parameter, becomes a place parameter, so the writes land where they did. A name declared inside
/// and used after the selection is the result. Everything else the code does is the code itself, so
/// the cases where moving it would change what it means are refusals with a reason: a <c>return</c>
/// or a jump out of the selection, a <c>defer</c> or a cleanup that would run too early, code that
/// needs the compiler's own reading (macros, <c>comptime</c>), a type that source cannot write.</para>
///
/// <para>A selection that uses <c>this</c>, a field or a method of the type around it becomes a
/// method of that type, so those names mean what they meant; any other selection becomes a function
/// of the module.</para>
/// </summary>
internal static class ExtractFunction
{
    private const string BaseName = "extracted";

    public static Outcome Offer(RefactorFacts f, int start, int end)
    {
        while (start < end && char.IsWhiteSpace(f.Text[start])) start++;
        while (end > start && char.IsWhiteSpace(f.Text[end - 1])) end--;
        if (start >= end) return Outcome.Refused("select the statements or the expression to extract", candidate: false);

        if (FindStatements(f.Root, f.File, start, end) is { } run)
            return Statements(f, run, start, end);

        var expr = f.ExprExactly(start, end);
        if (expr is null && f.Text[start] == '(' && f.Text[end - 1] == ')')
        {
            var (innerStart, innerEnd) = (start + 1, end - 1);
            while (innerStart < innerEnd && char.IsWhiteSpace(f.Text[innerStart])) innerStart++;
            while (innerEnd > innerStart && char.IsWhiteSpace(f.Text[innerEnd - 1])) innerEnd--;
            expr = f.ExprExactly(innerStart, innerEnd);
            if (expr is not null) (start, end) = (innerStart, innerEnd);
        }

        if (expr is null && InMacroCall(f, start, end))
            return Outcome.Refused("the selection holds a macro call, which the compiler reads while compiling: what it makes is not text here to move", candidate: false);

        return expr is null
            ? Outcome.Refused("the selection is not whole statements of one block, nor exactly one expression", candidate: false)
            : Expression(f, expr, start, end);
    }

    /// <summary>Whether the selection holds a macro call, <c>name!(…)</c>. The tree has the code the call
    /// expanded to, not the call, so what is selected has no node of its own and the text is what shows
    /// it.</summary>
    private static bool InMacroCall(RefactorFacts f, int start, int end) =>
        System.Text.RegularExpressions.Regex.IsMatch(f.Text[start..end], @"(?<![A-Za-z0-9_])[A-Za-z_][A-Za-z0-9_]*!\s*[({]");

    // ------------------------------------------------------------------ what is selected

    /// <summary>The block whose consecutive statements start and end exactly where the selection does.</summary>
    private static (Block Block, int First, int Last)? FindStatements(Node root, FileId file, int start, int end)
    {
        var stack = new Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node.Span.File != file || node.Span.Start > start || node.Span.End < end) continue;
            if (node is Block block)
            {
                var first = Array.FindIndex(block.Statements, s => s.Span.Start == start);
                if (first >= 0)
                {
                    var last = Array.FindIndex(block.Statements, first, s => s.Span.End == end);
                    if (last >= 0) return (block, first, last);
                }
            }

            foreach (var child in RefactorFacts.Walk(node)) stack.Push(child);
        }

        return null;
    }

    private static Outcome Statements(RefactorFacts f, (Block Block, int First, int Last) run, int start, int end)
    {
        var statements = run.Block.Statements[run.First..(run.Last + 1)];
        if (statements.Any(s => s is TailExprStmt))
            return Outcome.Refused("the selection ends in the value of its block, which a call statement would not give");
        if (statements.Any(s => s is ImportStmt or ErrorStmt))
            return Outcome.Refused("the selection holds an import or code the compiler could not read");

        var path = RefactorFacts.PathTo(f.Root, statements[0]);
        if (path.Count == 0) return Outcome.Refused("the statements are not in this file's own text");

        return Build(f, path, statements, null, start, end);
    }

    private static Outcome Expression(RefactorFacts f, Expr expr, int start, int end)
    {
        var path = RefactorFacts.PathTo(f.Root, expr);
        if (path.Count == 0) return Outcome.Refused("the expression is not in this file's own text");
        if (path.Any(n => n is TypeNode or Pattern or Decl and not FunctionDecl or Param))
        {
            // The body of a function is below a Decl; only what stands in a type, a pattern or a signature is refused.
            var below = path.FindLastIndex(n => n is FunctionDecl);
            if (below < 0 || path.Skip(below + 1).Any(n => n is TypeNode or Pattern or Param))
                return Outcome.Refused("it is part of a type, a pattern or a declaration, not an expression a statement evaluates");
        }

        if (expr is AssignExpr or LetCondExpr or ErrorExpr or QuoteExpr or MacroCallExpr or SpliceExpr or AtIdentifierExpr
            or TypePathExpr or FieldByInfoExpr or PayloadByInfoExpr or ComptimeExpr or ComptimeIfExpr or ThrowExpr
            or RangeExpr or SliceRangeExpr or UnaryExpr { Operator: UnaryOp.Place or UnaryOp.FromEnd })
            return Outcome.Refused("this kind of expression is not a value that can be returned from a function");

        if (f.NotAValueSite(expr, path) is { } place) return Outcome.Refused(place);
        return Build(f, path, null, expr, start, end);
    }

    // ------------------------------------------------------------------ the extraction

    private sealed record Free(Symbol Symbol, LyrType Type, bool IsPlace);

    private static Outcome Build(RefactorFacts f, List<Node> path, Stmt[]? statements, Expr? expr, int start, int end)
    {
        IEnumerable<Node> selected = statements is not null ? statements : [expr!];

        // ---- where it stands
        var fnIndex = path.FindLastIndex(n => n is FunctionDecl);
        if (fnIndex < 0) return Outcome.Refused("it is not inside a function: a default value, a global or a field has nothing to call from");
        var function = (FunctionDecl)path[fnIndex];
        if (function.Body is null) return Outcome.Refused("the function has no body");
        if (path.Skip(fnIndex + 1).SkipLast(1).Any(n => n is LambdaExpr or DeferStmt or ComptimeExpr or ComptimeAssertStmt or ComptimeIfExpr or QuoteExpr
                or MacroCallExpr or SpliceExpr or StructInitRound || n is BindingStmt { LocalFunction: true }))
            return Outcome.Refused("it stands inside a function value, a deferred call or code the compiler runs while compiling");
        if (path.Skip(fnIndex + 1).SkipLast(1).Any(n => n is Block { Unsafe: not null }))
            return Outcome.Refused("it stands inside an 'unsafe' block, and the new function would have none: an operation that needs it would stop compiling");

        var owner = fnIndex > 0 && path[fnIndex - 1] is StructDecl or ClassDecl or EnumDecl or ExtendDecl or InterfaceDecl
            ? path[fnIndex - 1] as Decl : null;
        if (owner is InterfaceDecl)
            return Outcome.Refused("it stands in a method of an interface, which has no place for a new member");

        // ---- what it does
        var fx = new Effects();
        foreach (var node in selected) Merge(fx, f.Of(node));
        if (fx.Unknown) return Outcome.Refused("it holds something the refactoring does not understand (a macro, a quote, or a form it has no rule for)");

        var inspected = new Inspection();
        foreach (var node in selected) Inspect(f, node, [], inspected, guarded: false);
        if (inspected.Refusal is { } refusal) return Outcome.Refused(refusal);

        // ---- how it reaches the names around it
        var types = f.Model.Types;
        List<(Node, Symbol)> all = [.. types.AllReferences.Concat(f.Model.Binding.All).Select(p => (p.Key, p.Value))];

        bool Inside(Node n) => n.Span.File == f.File && n.Span.Start >= start && n.Span.End <= end;

        var free = new List<Free>();
        var seen = new HashSet<Symbol>(ReferenceEqualityComparer.Instance);
        foreach (var (use, bound) in all.Where(p => p.Item1 is IdentifierExpr && Inside(p.Item1)).OrderBy(p => p.Item1.Span.Start))
        {
            if (bound is not (LocalSymbol or ParameterSymbol)) continue;
            if (bound.Declaration is null || Inside(bound.Declaration)) continue;
            if (!seen.Add(bound)) continue;

            var (type, isPlace, mutable) = bound switch
            {
                LocalSymbol l => (l.Type, false, l.IsMutable),
                ParameterSymbol p => (p.Type, p.IsPlace, false),
                _ => throw new InvalidOperationException(),
            };

            if (bound is LocalSymbol local && types.IsBoxed(local))
                return Outcome.Refused($"'{bound.Name}' is changed from inside a function value, so a copy of it would not follow");
            if (type.IsError) return Outcome.Refused($"the compiler reports an error about '{bound.Name}'; fix it first");

            var written = bound is LocalSymbol w && fx.WritesLocals.Contains(w);
            free.Add(new Free(bound, type, isPlace || (mutable && written)));
        }

        foreach (var (use, bound) in all.Where(p => p.Item1 is IdentifierExpr && Inside(p.Item1)))
            if (free.FirstOrDefault(x => ReferenceEquals(x.Symbol, bound)) is { } narrowed
                && f.TypeOf((Expr)use) is var seenType && !seenType.IsError && !LyrType.Equal(seenType, narrowed.Type))
                return Outcome.Refused($"'{bound.Name}' has another type here than where it is declared (a test narrowed it), and a parameter would have the declared one");

        // ---- what it gives
        var results = new List<LocalSymbol>();
        var resultSeen = new HashSet<Symbol>(ReferenceEqualityComparer.Instance);
        if (statements is not null)
            foreach (var (use, bound) in all.Where(p => p.Item1.Span.File == f.File && p.Item1.Span.Start >= end).OrderBy(p => p.Item2.Declaration?.Span.Start))
                if (bound is LocalSymbol l && l.Declaration is { } declared && Inside(declared) && resultSeen.Add(l))
                    results.Add(l);

        foreach (var result in results)
        {
            if (result.Declaration is not BindingStmt)
                return Outcome.Refused($"'{result.Name}' is bound by a pattern or a loop and used after the selection; extract the whole statement that declares it");
            if (result.Type.IsError) return Outcome.Refused($"the compiler reports an error about '{result.Name}'; fix it first");
        }

        if (results.Count > 1 && results.Any(r => r.IsMutable))
            return Outcome.Refused("it declares several names that are used after it, and one of them is a 'var': a tuple cannot give both");

        // ---- what it needs from the function around it
        var throwing = inspected.Escapes;
        if (throwing && function.Throws is null)
            return Outcome.Refused("it throws, and the function around it declares no 'throws' to give the new function");
        if (!throwing && inspected.CompleteGuard is false && inspected.Guarded && function.Throws is not null)
            return Outcome.Refused("it catches only some of what it throws, and the new function would have to declare the rest");

        var needsThis = inspected.UsesThis || UsesReceiver(f, all, Inside, owner);
        var typeParams = new List<GenericParamSymbol>();
        foreach (var type in free.Select(x => x.Type).Concat(results.Select(r => r.Type)))
            TypeParamsIn(type, typeParams);
        if (expr is not null) TypeParamsIn(f.TypeOf(expr), typeParams);

        var ownedByType = typeParams.Where(p => p.Declaration is { } d && !function.Generics.Any(g => ReferenceEquals(g, d))).ToList();
        var asMethod = needsThis || ownedByType.Count > 0;
        if (asMethod && owner is null)
            return Outcome.Refused("it needs a type parameter or a receiver that no type around it provides");
        if (asMethod && function.IsStatic)
            return Outcome.Refused("it needs the type's own parameters, and a static method has no receiver to give them to a new method");
        if (ownedByType.Any(p => p.Declaration is null))
            return Outcome.Refused("it uses a type parameter whose declaration cannot be found");

        // ---- how it reads
        string? returnText;
        LyrType? valueType = null;
        if (expr is not null)
        {
            valueType = f.TypeOf(expr);
            if (valueType.IsError || f.Model.Types.IsRefused(expr)) return Outcome.Refused("the compiler reports an error in this expression; fix it first");
            if (valueType is NeverType) return Outcome.Refused("its type is never: it does not produce a value");
            if (valueType is NonValueType or RangeOf) return Outcome.Refused("it names a type, a module or a range, not a value");
            if (fx.Leaves) return Outcome.Refused("it can leave the function or the loop, which a call would not do");
        }

        var resultTypes = results.Select(r => r.Type).ToList();
        LyrType? returned = valueType is not null && !LyrType.Equal(valueType, LyrType.Void) ? valueType
            : resultTypes.Count == 1 ? resultTypes[0]
            : resultTypes.Count > 1 ? new TupleOf([.. resultTypes]) : null;
        returnText = returned is null ? "void" : f.TypeText(returned);
        if (returnText is null) return Outcome.Refused("the type it gives cannot be written where this file stands");

        var parameters = new List<string>();
        var arguments = new List<string>();
        foreach (var x in free)
        {
            var text = f.TypeText(x.Type);
            if (text is null) return Outcome.Refused($"the type of '{x.Symbol.Name}' cannot be written where this file stands");
            parameters.Add($"{(x.IsPlace ? "&" : "")}{x.Symbol.Name}: {text}");
            arguments.Add(x.IsPlace ? $"&{x.Symbol.Name}" : x.Symbol.Name);
        }

        // ---- the name
        var taken = f.NamesAround(f.Root);
        var name = BaseName;
        for (var n = 2; taken.Contains(name) || f.IsTakenOutside(name); n++) name = BaseName + n;

        // ---- the text
        var indent = f.IndentIfFirstOnLine(start);
        var line = f.LineEnding;
        var unit = (indent ?? "").Contains('\t') ? "\t" : "    ";

        string bodyText;
        if (statements is not null)
        {
            if (indent is null) return Outcome.Refused("the first statement does not start its line");
            var raw = f.Text[start..end];
            var lines = raw.Split('\n');
            var rebuilt = new StringBuilder();
            for (var i = 0; i < lines.Length; i++)
            {
                var l = lines[i].TrimEnd('\r');
                if (i > 0)
                {
                    rebuilt.Append(line);
                    if (l.Length == 0) continue;
                    if (!l.StartsWith(indent, StringComparison.Ordinal))
                        return Outcome.Refused("a line of the selection is indented less than its first statement");
                    l = l[indent.Length..];
                }

                rebuilt.Append(l.Length > 0 ? unit + l : l);
            }

            bodyText = rebuilt.ToString();
        }
        else
        {
            bodyText = unit + (LyrType.Equal(valueType!, LyrType.Void) ? f.TextOf(expr!.Span) + ";" : "return " + f.TextOf(expr!.Span) + ";");
        }

        if (results.Count == 1) bodyText += line + unit + $"return {results[0].Name};";
        else if (results.Count > 1) bodyText += line + unit + $"return ({string.Join(", ", results.Select(r => r.Name))});";

        var generics = typeParams.Where(p => p.Declaration is GenericParam d && function.Generics.Any(g => ReferenceEquals(g, d)))
            .Select(p => f.TextOf(p.Declaration!.Span)).ToList();
        var header = new StringBuilder();
        if (asMethod && function.IsMut) header.Append("mut ");
        header.Append("fn ").Append(name);
        if (generics.Count > 0) header.Append('<').Append(string.Join(", ", generics)).Append('>');
        header.Append('(').Append(string.Join(", ", parameters)).Append("): ").Append(returnText);
        if (throwing && function.Throws is { } clause)
            header.Append(clause.Types.Length == 0
                ? " throws"
                : " throws [" + string.Join(", ", clause.Types.Select(t => f.TextOf(t.Span))) + "]");

        var memberIndent = asMethod ? f.IndentIfFirstOnLine(function.Span.Start) ?? "" : "";
        // After the method it was taken from, or after the top-level declaration that holds it.
        Decl anchor = asMethod ? function : path.OfType<Decl>().First();

        var text2 = new StringBuilder();
        text2.Append(line).Append(line);
        var functionText = header + " {" + line + bodyText + line + "}";
        var indentedFunction = string.Join(line, functionText.Split(line).Select(l => l.Length == 0 ? l : memberIndent + l));
        text2.Append(indentedFunction);

        var call = (asMethod ? "this." : "") + name + "(" + string.Join(", ", arguments) + ")";
        if (throwing) call = "try " + call;

        string replacement;
        if (expr is not null) replacement = call;
        else if (results.Count == 0) replacement = call + ";";
        else if (results.Count == 1) replacement = $"{(results[0].IsMutable ? "var" : "let")} {results[0].Name} = {call};";
        else replacement = $"let ({string.Join(", ", results.Select(r => r.Name))}) = {call};";

        var edits = new List<SourceEdit>
        {
            new(start, end, replacement),
            new(anchor.Span.End, anchor.Span.End, text2.ToString()),
        };
        return new Outcome([new Proposal("Extract function", edits)], null, true);
    }

    private static void Merge(Effects into, Effects other)
    {
        into.Acts |= other.Acts;
        into.Unknown |= other.Unknown;
        into.Leaves |= other.Leaves;
        into.ReadsHeap |= other.ReadsHeap;
        into.WritesHeap |= other.WritesHeap;
        foreach (var l in other.WritesLocals) into.WritesLocals.Add(l);
        foreach (var l in other.ReadsLocals) into.ReadsLocals.Add(l);
    }

    /// <summary>Whether a name written bare in the selection means a member of the type around it: a
    /// field, or a method with a receiver.</summary>
    private static bool UsesReceiver(
        RefactorFacts f, List<(Node, Symbol)> all, Func<Node, bool> inside, Decl? owner)
    {
        foreach (var (use, bound) in all)
        {
            if (use is not IdentifierExpr || !inside(use)) continue;
            var target = ReferenceProvider.Target(bound);
            if (target is FieldSymbol) return true;
            if (target is FunctionSymbol { IsStatic: false, Declaration: FunctionDecl declared }
                && !f.Model.Compilation.Modules.Any(m => f.Model.Compilation.AstOf(m).Declarations.Any(d => ReferenceEquals(d, declared))))
                return true;
        }

        return false;
    }

    private static void TypeParamsIn(LyrType type, List<GenericParamSymbol> into)
    {
        switch (type)
        {
            case TypeParamType p: if (!into.Contains(p.Param)) into.Add(p.Param); break;
            case GenericInstance g: foreach (var a in g.Arguments) TypeParamsIn(a, into); break;
            case Optional o: TypeParamsIn(o.Inner, into); break;
            case ArrayOf a: TypeParamsIn(a.Element, into); break;
            case InlineArrayOf a: TypeParamsIn(a.Element, into); break;
            case TupleOf t: foreach (var e in t.Elements) TypeParamsIn(e, into); break;
            case FnType fn:
                foreach (var p in fn.Parameters) TypeParamsIn(p, into);
                TypeParamsIn(fn.Return, into);
                break;
        }
    }

    // ------------------------------------------------------------------ looking for what cannot move

    private sealed class Inspection
    {
        public string? Refusal;
        public bool UsesThis;

        /// <summary>A throw or a marked call that nothing inside the selection catches.</summary>
        public bool Escapes;

        /// <summary>A throw or a marked call under a 'try' that does catch something.</summary>
        public bool Guarded;

        /// <summary>Every guard seen has a clause that takes everything.</summary>
        public bool? CompleteGuard;
    }

    private static void Inspect(RefactorFacts f, Node node, List<(string? Label, bool Loop)> loops, Inspection result, bool guarded)
    {
        if (result.Refusal is not null) return;

        switch (node)
        {
            case ReturnStmt:
                result.Refusal = "it holds a 'return', which would leave the new function and not the one it was taken from";
                return;
            case YieldStmt:
                result.Refusal = "it holds a 'yield', which would give the new function's value, not this one's";
                return;
            case DeferStmt:
                result.Refusal = "it holds a 'defer', which would run at the end of the new function and not later, where it is now";
                return;
            case BindingStmt { Cleanup: not null }:
                result.Refusal = "it holds a binding with a cleanup, which would run when the new function ends and not later";
                return;
            case BindingStmt { LocalFunction: true }:
                result.Refusal = "it declares a local function";
                return;
            case ImportStmt or ErrorStmt or ErrorExpr or QuoteExpr or MacroCallExpr or SpliceExpr or ComptimeExpr or ComptimeAssertStmt or ComptimeIfExpr or AtIdentifierExpr:
                result.Refusal = "it holds code the compiler reads while compiling, or code that does not read";
                return;
            case ThisExpr:
                result.UsesThis = true;
                break;
            case NamedType { Path: ["Self"] }:
                result.UsesThis = true;
                break;
            case StringLiteralExpr literal when f.TextOf(literal.Span).Contains('\n'):
                result.Refusal = "it holds a string that spans lines, which moving would re-indent";
                return;
            case BreakStmt or ContinueStmt:
            {
                var label = node is BreakStmt b ? b.Label : ((ContinueStmt)node).Label;
                var found = label is null
                    ? loops.Any(l => l.Loop)
                    : loops.Any(l => l.Label == label);
                if (!found)
                {
                    result.Refusal = $"it holds a '{(node is BreakStmt ? "break" : "continue")}' that leaves the selection: the loop it belongs to is not in it";
                    return;
                }

                break;
            }
            case ThrowStmt or ThrowExpr:
                if (guarded) result.Guarded = true; else result.Escapes = true;
                break;
            case TryExpr { Catches.Length: 0 }:
                if (guarded) result.Guarded = true; else result.Escapes = true;
                break;
        }

        // The loops the selection itself holds are what its 'break' and 'continue' may name.
        var inner = loops;
        var label2 = node switch
        {
            WhileStmt w => (w.Label, true),
            DoWhileStmt d => (d.Label, true),
            ForInStmt i => (i.Label, true),
            LoopExpr l => (l.Label, true),
            _ => ((string?)null, false),
        };
        if (label2.Item2) inner = [.. loops, (label2.Item1, true)];

        switch (node)
        {
            case TryStmt tryStmt:
            {
                var complete = tryStmt.Catches.Any(c => c.TakesAll);
                if (complete) result.CompleteGuard = (result.CompleteGuard ?? true) && true;
                else result.CompleteGuard = false;
                Inspect(f, tryStmt.Body, inner, result, guarded: guarded || complete);
                foreach (var clause in tryStmt.Catches) Inspect(f, clause, inner, result, guarded);
                return;
            }
            case TryExpr { Catches.Length: > 0 } tryExpr:
            {
                var complete = tryExpr.Catches.Any(c => c.TakesAll);
                result.CompleteGuard = complete && (result.CompleteGuard ?? true);
                Inspect(f, tryExpr.Value, inner, result, guarded: guarded || complete);
                foreach (var clause in tryExpr.Catches) Inspect(f, clause, inner, result, guarded);
                return;
            }
        }

        foreach (var child in RefactorFacts.Walk(node)) Inspect(f, child, inner, result, guarded);
    }
}
