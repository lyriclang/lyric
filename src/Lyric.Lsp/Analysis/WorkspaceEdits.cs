using Lyric.Lsp.Protocol;

namespace Lyric.Lsp.Analysis;

/// <summary>
/// The one place a <see cref="WorkspaceEdit"/> is built, in the shape the client reads.
///
/// <para>With <c>documentChanges</c> every document's edits carry the version of it the edits were
/// computed for, so a client whose buffer moved on refuses them instead of applying them in the
/// wrong place; <c>null</c> says the file is not open. Without it the plain <c>changes</c> map is
/// all there is.</para>
/// </summary>
public static class WorkspaceEdits
{
    /// <summary>Builds the edit. <paramref name="versionOf"/> is <c>null</c> for a client that does
    /// not read <c>documentChanges</c>; otherwise it names the version of the open document at a
    /// URI, or <c>null</c> where the document is not open.</summary>
    public static WorkspaceEdit Build(
        IEnumerable<KeyValuePair<string, List<TextEdit>>> edits, Func<string, int?>? versionOf)
    {
        if (versionOf is null)
        {
            var changes = new Dictionary<string, List<TextEdit>>(StringComparer.Ordinal);
            foreach (var (uri, list) in edits) changes[uri] = list;
            return new WorkspaceEdit { Changes = changes };
        }

        return new WorkspaceEdit
        {
            DocumentChanges =
            [
                .. edits.Select(e => new TextDocumentEdit
                {
                    TextDocument = new OptionalVersionedTextDocumentIdentifier { Uri = e.Key, Version = versionOf(e.Key) },
                    Edits = e.Value,
                }),
            ],
        };
    }

    /// <summary>The edit of a single document.</summary>
    public static WorkspaceEdit Build(string uri, List<TextEdit> edits, Func<string, int?>? versionOf) =>
        Build([new KeyValuePair<string, List<TextEdit>>(uri, edits)], versionOf);

    /// <summary>The same edit in the other shape: what an edit built plainly becomes for a client that
    /// reads <c>documentChanges</c>.</summary>
    public static WorkspaceEdit Reshape(WorkspaceEdit edit, Func<string, int?>? versionOf) =>
        edit.Changes is { } changes ? Build(changes, versionOf) : edit;
}
