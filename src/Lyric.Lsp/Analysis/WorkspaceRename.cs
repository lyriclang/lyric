using Lyric.Lsp.Documents;
using Lyric.Lsp.Protocol;

namespace Lyric.Lsp.Analysis;

/// <summary>
/// A rename as the editor applies it: the edits of the compilation that was asked, those of every
/// other analysed package that reads the same declaration, grouped by document.
///
/// <para>One place, because the rename request and the quick fix that offers a rename are the same
/// operation — two copies of "which files does this touch" would disagree the first time one of
/// them learned a refusal.</para>
/// </summary>
internal static class WorkspaceRename
{
    /// <param name="path">The file the request is about, and <paramref name="uri"/> the client's
    /// spelling of it.</param>
    /// <param name="compilations">Every compilation the editor has analysed.</param>
    public static (Dictionary<string, List<TextEdit>>? Changes, string? Refusal) Build(
        AnalysisSnapshot snapshot, string path, string uri, int offset, string newName,
        IReadOnlyList<AnalysisSnapshot> compilations)
    {
        var (edits, refusal) = RenameProvider.Rename(snapshot.Model, snapshot.Root, snapshot.File,
            offset, newName, snapshot.ProjectWide);

        if (edits is null)
            return (null, refusal ?? "nothing to rename here");

        // The other packages the editor analysed rename their own uses of the same declaration.
        var all = new List<(Core.SourceManager Sources, ReferenceSite Edit)>(edits.Select(e => (snapshot.Sources, e)));
        // An alias is spelled in one file only; the declaration it points at is not renamed, so no
        // other compilation has anything to do.
        if (!RenameProvider.IsAliasRename(snapshot.Model, snapshot.Root, snapshot.File, offset)
            && Across.DeclarationName(snapshot, offset) is { } name)
            foreach (var (other, file, root, at) in Across.Elsewhere(snapshot, name, compilations))
                if (RenameProvider.Rename(other.Model, root, file, at, newName, other.ProjectWide).Edits is { } more)
                    all.AddRange(more.Select(e => (other.Sources, e)));

        // A package read from git is the cache's, and std is the toolchain's: neither is edited
        // from here, and a rename that would leave their uses behind is no rename.
        if (all.Select(e => e.Sources.GetPath(e.Edit.File)).FirstOrDefault(PackageUnit.IsReadOnly) is { } fixedFile)
            return (null,
                $"the rename would edit '{fixedFile}', which this editor does not change: it is read from git or is the standard library");

        var changes = new Dictionary<string, List<TextEdit>>(StringComparer.Ordinal);
        var seen = new HashSet<(string, int, int)>();
        foreach (var (sources, edit) in all)
        {
            var editPath = sources.GetPath(edit.File);
            if (!seen.Add((Path.GetFullPath(editPath), edit.Span.Start, edit.Span.End))) continue;

            // The client's own spelling for the file it asked about, a built URI for the rest —
            // the rule every answer with URIs in it follows here.
            var editUri = DocumentUri.PathComparer.Equals(editPath, path)
                ? uri
                : DocumentUri.FromFilePath(editPath);

            if (!changes.TryGetValue(editUri, out var list))
                changes[editUri] = list = [];

            list.Add(new TextEdit
            {
                Range = SpanMapper.ToRange(sources, edit.Span),
                NewText = edit.Text ?? newName,
            });
        }

        return (changes, null);
    }
}
