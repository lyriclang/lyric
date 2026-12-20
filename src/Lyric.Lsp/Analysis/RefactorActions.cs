using Lyric.Lsp.Documents;
using Lyric.Lsp.Protocol;

namespace Lyric.Lsp.Analysis;

/// <summary>
/// The refactorings of a code action request: extract variable and extract function (a selection) and inline variable
/// (the cursor on a local). Neither is ever part of "fix all" — they change a program's shape, not
/// repair it — and neither is computed for a request that cannot want it: extract needs a selection,
/// inline needs the cursor on a name, and both need the kind to be among those asked for.
///
/// <para>Where a refactoring is not possible the client may be told why, as a disabled action. That
/// is offered when the request asks for the kind by name, or when the cursor or selection is
/// plainly aimed at it, so an ordinary lightbulb does not fill with refusals.</para>
/// </summary>
internal static class RefactorActions
{
    public const string ExtractKind = "refactor.extract";
    public const string ExtractFunctionKind = "refactor.extract.function";
    public const string InlineKind = "refactor.inline";

    public static IReadOnlyList<CodeAction> At(
        AnalysisSnapshot snapshot, string uri, Protocol.Range range, IReadOnlyList<string>? only, bool disabledSupport)
    {
        var start = TextOffsets.ToOffset(snapshot.Text, range.Start);
        var end = Math.Max(start, TextOffsets.ToOffset(snapshot.Text, range.End));

        var wantsExtract = CodeActionProvider.KindAllowed(ExtractKind, only) && end > start;
        var wantsFunction = CodeActionProvider.KindAllowed(ExtractFunctionKind, only) && end > start;
        // Inline stands on a name: a cursor, or a selection of just that name. A longer selection is aimed at extract.
        var wantsInline = CodeActionProvider.KindAllowed(InlineKind, only)
            && (end == start || RenameProvider.IsIdentifier(snapshot.Text[start..end].Trim()));
        if (!wantsExtract && !wantsFunction && !wantsInline) return [];

        var facts = new RefactorFacts(snapshot);
        var actions = new List<CodeAction>();

        if (wantsExtract)
            Emit(actions, facts, uri, ExtractVariable.Offer(facts, start, end), ExtractKind, "Extract variable",
                Asked(ExtractKind, only), disabledSupport);

        if (wantsFunction)
            Emit(actions, facts, uri, ExtractFunction.Offer(facts, start, end), ExtractFunctionKind, "Extract function",
                Asked(ExtractFunctionKind, only), disabledSupport);

        if (wantsInline)
            Emit(actions, facts, uri, InlineVariable.Offer(facts, start), InlineKind, "Inline variable",
                Asked(InlineKind, only), disabledSupport);

        return actions;
    }

    /// <summary>Whether the request names this kind, as opposed to asking for everything.</summary>
    private static bool Asked(string kind, IReadOnlyList<string>? only) =>
        only is { Count: > 0 } && only.Any(o => kind == o || kind.StartsWith(o + ".", StringComparison.Ordinal));

    private static void Emit(
        List<CodeAction> actions, RefactorFacts facts, string uri, Outcome outcome, string kind, string title,
        bool asked, bool disabledSupport)
    {
        foreach (var proposal in outcome.Proposals)
        {
            var edits = proposal.Edits
                .OrderBy(e => e.Start)
                .Select(e => new TextEdit { Range = facts.RangeOf(e.Start, e.End), NewText = e.Text })
                .ToList();
            actions.Add(new CodeAction { Title = proposal.Title, Kind = kind, Edit = WorkspaceEdits.Build(uri, edits, null) });
        }

        if (outcome.Proposals.Count == 0 && outcome.Refusal is { } reason && disabledSupport && (asked || outcome.Candidate))
            actions.Add(new CodeAction
            {
                Title = title,
                Kind = kind,
                Disabled = new CodeActionDisabled { Reason = char.ToUpperInvariant(reason[0]) + reason[1..] },
            });
    }
}
