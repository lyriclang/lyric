using Lyric.Resolver;
using Lyric.AST;
using Lyric.Core;

namespace Lyric.Sema;

public sealed partial class TypeChecker
{
    /// <summary>Can a value of this type be a borrowed view or carry one — a view, a closure, or a
    /// struct, enum, tuple or optional holding one? A class, an array and a string are never
    /// borrowed, and what stands in an array or an inline array is managed. A type parameter and an
    /// associated type may be a view: a generic body is checked once, for every instance.</summary>
    /// <summary>A lambda keeps what it writes 'keep' at, and what the type it is written for
    /// says it may.</summary>
    private static bool[] LambdaKeeps(LambdaExpr lambda, FnType? expected)
    {
        var kept = lambda.Parameters
            .Select((p, i) => p.IsKept || expected is not null && i < expected.Kept.Length && expected.Kept[i]).ToArray();
        return kept.Contains(true) ? kept : [];
    }

    /// <summary>Whether a function of <paramref name="from"/> keeps a parameter that
    /// <paramref name="to"/> promises not to.</summary>
    private static bool KeepsMore(LyrType from, LyrType to) => (from, to) switch
    {
        (FnType f, FnType t) => f.Kept.Select((kept, i) => kept && !(i < t.Kept.Length && t.Kept[i])).Any(more => more),
        (Optional f, Optional t) => KeepsMore(f.Inner, t.Inner),
        (_, Optional t) => KeepsMore(from, t.Inner),
        (TupleOf f, TupleOf t) when f.Elements.Length == t.Elements.Length =>
            f.Elements.Zip(t.Elements).Any(pair => KeepsMore(pair.First, pair.Second)),
        _ => false,
    };

    /// <summary>An implementation may promise more than its interface and never ask more: what it
    /// keeps, the interface's signature says too, or a caller through the interface would not
    /// know.</summary>
    private void CheckKeepsNoMore(FunctionDecl promised, FunctionSymbol implementation, string what, Span at)
    {
        if (implementation.Declaration is not FunctionDecl found || _currentModule is null
            || !_comp.HoldsBorrowsIn(found.Span.File)) return;
        string? more = null;
        for (var i = 0; i < found.Parameters.Length && i < promised.Parameters.Length && more is null; i++)
            if (found.Parameters[i].IsKept && !promised.Parameters[i].IsKept)
                more = $"it keeps '{found.Parameters[i].Name}', and the interface's signature does not say 'keep'";
        if (more is null && found.Keeps is { This: true } && promised.Keeps is not { This: true })
            more = "it keeps its receiver, and the interface's signature does not say 'keep this'";
        if (more is null && found.Keeps is { Types.Length: > 0 } && promised.Keeps is not { Types.Length: > 0 })
            more = "it keeps values of a type, and the interface's signature does not say so";
        if (more is not null)
            _de.Report(new Diagnostic("LYR-SEM0246", Severity.Error,
                found.NameSpan.File.IsValid ? found.NameSpan : at, $"'{what}' asks more of its caller than the interface does: {more}",
                SayItInTheInterface(promised, found))
            {
                Labels = promised.NameSpan.File.IsValid ? [new LabeledSpan(promised.NameSpan, "interface method declared here")] : null,
            });
    }

    /// <summary>'keep' before each parameter of the function type a value is handed to, where
    /// the value may keep what it is handed there.</summary>
    private DiagnosticNote[]? SayItInTheFunctionType(LyrType from, LyrType to)
    {
        while (to is Optional optional) to = optional.Inner;
        while (from is Optional held) from = held.Inner;
        if (from is not FnType given || to is not FnType { Written: { } written }) return null;
        var notes = written.Parameters
            .Where((type, i) => i < given.Kept.Length && given.Kept[i] && !(i < written.Kept.Length && written.Kept[i])
                                && !(i < written.Places.Length && written.Places[i]) && type.Span.File.IsValid)
            .Where(type => _comp.HoldsBorrowsIn(type.Span.File))
            .Select(type => DiagnosticNote.Suggest("say 'keep' in the function type",
                new Replacement(new Span(type.Span.File, type.Span.Start, type.Span.Start), "keep ", Applicability.NeedsReview)))
            .ToArray();
        return notes.Length > 0 ? notes : null;
    }

    /// <summary>The change that makes the interface promise what the implementation does: 'keep'
    /// before the parameter in its signature, or 'keep this'.</summary>
    private DiagnosticNote[]? SayItInTheInterface(FunctionDecl promised, FunctionDecl found)
    {
        var notes = promised.Parameters.Zip(found.Parameters)
            .Where(pair => pair.Second.IsKept && !pair.First.IsKept && pair.First.NameSpan.File.IsValid)
            .Where(pair => _comp.HoldsBorrowsIn(pair.First.NameSpan.File))
            .Select(pair => DiagnosticNote.Suggest($"say 'keep {pair.First.Name}' in the interface's signature",
                new Replacement(new Span(pair.First.NameSpan.File, pair.First.NameSpan.Start, pair.First.NameSpan.Start),
                    "keep ", Applicability.NeedsReview)))
            .ToList();
        if (found.Keeps is { This: true } && promised.Keeps is not { This: true } && promised.NameSpan.File.IsValid
            && _comp.HoldsBorrowsIn(promised.NameSpan.File) && BorrowAnalyzer.KeepThis(promised) is { } receiver)
            notes.Add(receiver);
        return notes.Count > 0 ? notes.ToArray() : null;
    }

    /// <summary>An implementation writes through no view its interface only hands it to read, and
    /// answers none that only reads where the interface promises one that writes.</summary>
    private void CheckWritesNoMore(FnType want, FunctionDecl promised, FunctionSymbol implementation, string what, Span at)
    {
        if (implementation.Declaration is not FunctionDecl found || !_comp.HoldsBorrowsIn(found.Span.File)) return;
        var have = FnTypeOf(implementation);
        var name = found.NameSpan.File.IsValid ? found.NameSpan : at;
        for (var i = 0; i < want.Parameters.Length && i < have.Parameters.Length; i++)
            if (Clash(want.Parameters[i], have.Parameters[i]) is { } readOnly)
            {
                Refuse($"parameter {i + 1} is '{TypeFacts.Display(have.Parameters[i])}' with 'mut', and the interface "
                       + "hands it to be read only", readOnly);
                return;
            }
        if (Clash(have.Return, want.Return) is { } answered)
            Refuse("it returns a view that only reads where the interface promises one that writes", answered);

        void Refuse(string why, SliceOf readOnly) =>
            _de.Report(new Diagnostic("LYR-SEM0247", Severity.Error, name,
                $"'{what}' does not keep the interface's word: {why}", readOnly.WriteNote() is { } note ? [note] : null)
            {
                Labels = promised.NameSpan.File.IsValid ? [new LabeledSpan(promised.NameSpan, "interface method declared here")] : null,
            });
    }

    /// <summary>Whether a <c>return</c> answers from a field: <c>return this.bytes[a..b];</c>.</summary>
    private static bool ReturnsFromAMember(Node? node) => node switch
    {
        null or LambdaExpr => false,
        ReturnStmt { Value: { } value } => FromAMember(value),
        _ => AstChildren.Of(node).Any(ReturnsFromAMember),
    };

    private static bool FromAMember(Expr value) => value switch
    {
        IndexExpr ix => FromAMember(ix.Target),
        MemberExpr => true,
        _ => false,
    };

    /// <summary>With <see cref="Compilation.FollowKeeps"/>: every view that only reads and was
    /// handed to an annotation that says the same — whoever makes that one write makes this one
    /// write too.</summary>
    private readonly List<(SliceOf From, SliceOf Into, Span At)> _handedOn = [];

    /// <summary>A <c>mut</c> a finding asks for, followed back along what was handed to it, all in
    /// one run: without this each level of calls takes a run of <c>lyric fix --edition</c> of its
    /// own.</summary>
    internal void FollowWrites()
    {
        static (int, int) At(Span span) => (span.File.Value, span.Start);
        var wanted = _de.Diagnostics.SelectMany(d => d.Notes ?? [])
            .Where(note => note.Fix is { Text: "mut " } fix && fix.Span.File.IsValid)
            .Select(note => At(note.Fix!.Value.Span)).ToHashSet();
        var into = _handedOn.ToLookup(edge => At(edge.Into.Written!.TypeArguments[0].Span));
        var next = new Queue<(int, int)>(wanted);
        while (next.TryDequeue(out var written))
            foreach (var (from, _, at) in into[written])
            {
                if (from.WriteNote() is not { } note || note.Fix is not { } fix || !wanted.Add(At(fix.Span))) continue;
                _de.Report(new Diagnostic("LYR-SEM0247", Severity.Error, at,
                    "this view is only read, and it is handed on to one that is written through: that takes "
                    + "a 'Slice<mut T>', or a copy of the elements", [note]));
                next.Enqueue(At(fix.Span));
            }
    }

    internal bool MayHoldView(LyrType type) => MayHoldView(type, []);

    private bool MayHoldView(LyrType type, HashSet<TypeSymbol> seen) => type switch
    {
        // a C function pointer is an address: it captures nothing
        FnType { IsC: true } => false,
        SliceOf or FnType or TypeParamType or AssocOf => true,
        Optional optional => MayHoldView(optional.Inner, seen),
        TupleOf tuple => tuple.Elements.Any(e => MayHoldView(e, seen)),
        _ when TypeFacts.SymbolOf(type) is { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Enum } symbol && seen.Add(symbol) =>
            PayloadTypes(symbol, type).Any(t => MayHoldView(t, seen)),
        _ => false,
    };
}
